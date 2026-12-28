using System.Diagnostics;
using Rilica.AArch64;
using Rilica.IR;

namespace Rilica.Cli;

/// <summary>
/// Counts what a program's IR is made of: the kinds of instruction, the intrinsics, the inline assembly, the widths
/// of integers, the sections. It is the census that says what a compiler of this IR has to compile. Of objects for
/// AArch64 it counts the instructions of the machine code, by Arm's names of their encodings.
/// </summary>
internal static class InspectCommand
{
    public static int Run(IReadOnlyList<string> paths, TextWriter output)
    {
        var timer = Stopwatch.StartNew();
        var inputs = InputFiles.Load([.. paths.Select(static path => InputSource.Read(path, wholeArchive: true))]);
        var modules = inputs.SelectMany(static i => i.Modules).ToList();

        var opcodes = new Counter();
        var intrinsics = new Counter();
        var inlineAsm = new Counter();
        var moduleAsm = new Counter();
        var integerWidths = new Counter();
        var sections = new Counter();
        var linkages = new Counter();
        var unsupported = new Counter();
        var aggregateValues = new Counter();
        var notes = new Counter();
        var machineInstructions = new Counter();
        var machineFeatures = new Counter();
        long machineObjects = 0, machineFunctions = 0, machineInstructionCount = 0;
        long functions = 0, declarations = 0, instructions = 0, blocks = 0, variables = 0, largest = 0, mostBlocks = 0;
        string largestName = "", mostBlocksName = "";

        foreach (var module in modules)
        {
            foreach (string line in module.ModuleAsm.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // The directive and its first word: enough to tell the kinds apart
                string[] words = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                moduleAsm.Add(words.Length > 1 && words[0] == ".globaltype" ? string.Join(' ', words) : words[0]);
            }

            foreach (var variable in module.Globals)
            {
                if (variable.IsDeclaration)
                {
                    continue;
                }

                variables++;
                linkages.Add("variable " + variable.Linkage);
                if (variable.Section is not null)
                {
                    sections.Add(variable.Section);
                }

                if (variable.IsThreadLocal)
                {
                    notes.Add("thread-local variable");
                }
            }

            foreach (var function in module.Functions)
            {
                if (function.IsDeclaration)
                {
                    declarations++;
                    continue;
                }

                functions++;
                linkages.Add("function " + function.Linkage);
                blocks += function.Blocks.Count;
                if (function.FunctionType.IsVarArg)
                {
                    notes.Add("variadic function");
                }

                if (function.FunctionType.Return.IsAggregate)
                {
                    notes.Add("function returning an aggregate: " + function.FunctionType.Return);
                }

                foreach (var parameter in function.FunctionType.Params)
                {
                    if (parameter.IsAggregate || parameter is VectorType)
                    {
                        notes.Add("parameter of type " + parameter);
                    }
                }

                long count = 0;
                foreach (var block in function.Blocks)
                {
                    count += block.Instructions.Count;
                    foreach (var instruction in block.Instructions)
                    {
                        Count(instruction);
                    }
                }

                instructions += count;
                if (count > largest)
                {
                    (largest, largestName) = (count, function.Name!);
                }

                if (function.Blocks.Count > mostBlocks)
                {
                    (mostBlocks, mostBlocksName) = (function.Blocks.Count, function.Name!);
                }
            }
        }

        void Count(Instruction instruction)
        {
            opcodes.Add(instruction.Op.ToString());
            if (instruction.Type is IntType integer)
            {
                integerWidths.Add("i" + integer.Bits);
            }
            else if (instruction.Type.IsAggregate || instruction.Type is VectorType)
            {
                aggregateValues.Add($"{instruction.Op} of {instruction.Type}");
            }
            else if (instruction.Type is UnsupportedType other)
            {
                unsupported.Add("type " + other.Description);
            }

            switch (instruction)
            {
                case UnsupportedInst unknown:
                    unsupported.Add(unknown.Description);
                    break;

                case { Op: Opcode.LandingPad or Opcode.Resume }:
                    unsupported.Add(instruction.Op.ToString());
                    break;

                case AllocaInst alloca when alloca.Operands[0] is not ConstantInt:
                    notes.Add("alloca of a size that is not constant");
                    break;

                case LoadInst { IsVolatile: true }:
                    notes.Add("volatile load");
                    break;
                case LoadInst { Ordering: not AtomicOrdering.NotAtomic }:
                    notes.Add("atomic load");
                    break;
                case StoreInst { IsVolatile: true }:
                    notes.Add("volatile store");
                    break;
                case StoreInst { Ordering: not AtomicOrdering.NotAtomic }:
                    notes.Add("atomic store");
                    break;
                case AtomicRMWInst rmw:
                    notes.Add("atomicrmw " + rmw.Operation.ToString().ToLowerInvariant() + " " + rmw.Type);
                    break;

                case CallInst call:
                    switch (call.Callee)
                    {
                        case InlineAsm asm:
                            inlineAsm.Add($"\"{Escape(asm.AsmString)}\" [{asm.Constraints}]");
                            break;
                        case Function { IsIntrinsic: true } intrinsic:
                            intrinsics.Add(intrinsic.Name!);
                            break;
                        case Function callee:
                            if (!SameShape(call.FunctionType, callee.FunctionType))
                            {
                                notes.Add("call with a type that is not the callee's own");
                            }

                            break;
                        default:
                            notes.Add("call through a pointer");
                            break;
                    }

                    if (call.FunctionType.IsVarArg && call.Callee is not InlineAsm && call.IntrinsicName is null)
                    {
                        notes.Add("variadic call");
                    }

                    foreach (var attributes in call.ArgumentAttributes)
                    {
                        if (attributes.ByValType is not null)
                        {
                            notes.Add("argument passed by value (byval)");
                        }

                        if (attributes.IsStructReturn)
                        {
                            notes.Add("call returning through a pointer (sret)");
                        }
                    }

                    break;
            }
        }

        output.WriteLine($"{modules.Count} modules, {functions} functions ({declarations} declarations), {blocks} blocks, {instructions} instructions, {variables} variables");
        output.WriteLine($"largest function: {largestName} ({largest} instructions); most blocks: {mostBlocksName} ({mostBlocks})");
        foreach (var input in inputs)
        {
            foreach (var member in input.LeftOut)
            {
                output.WriteLine($"left out: {member.Name} is {member.What}");
                if (member.Code is { } code)
                {
                    CountMachineCode(code);
                }
            }
        }

        if (machineObjects > 0)
        {
            output.WriteLine($"machine code: {machineObjects} objects, {machineFunctions} functions, {machineInstructionCount} instructions");
        }

        void CountMachineCode(MachineCode code)
        {
            machineObjects++;
            machineFunctions += code.Functions.Count;
            foreach (var (_, instruction) in code.Sections.SelectMany(static section => section.Instructions))
            {
                machineInstructionCount++;
                machineInstructions.Add(instruction.Encoding == A64Encoding.None ? "(no instruction)" : instruction.Encoding.ToString());
                if (instruction.Requirement != A64Requirement.None)
                {
                    machineFeatures.Add(instruction.Requirement.ToString());
                }
            }
        }

        Print(output, "Instructions", opcodes);
        Print(output, "Intrinsics", intrinsics);
        Print(output, "Inline assembly", inlineAsm);
        Print(output, "Module-level assembly", moduleAsm);
        Print(output, "Integer results by width", integerWidths);
        Print(output, "Aggregate and vector values", aggregateValues);
        Print(output, "Sections named by variables", sections);
        Print(output, "Definitions by linkage", linkages);
        Print(output, "Notes", notes);
        Print(output, "Not supported", unsupported);
        Print(output, "Instructions of machine code", machineInstructions);
        Print(output, "Features that machine code needs", machineFeatures);
        output.WriteLine($"({timer.ElapsedMilliseconds} ms)");
        return 0;
    }

    private static bool SameShape(FunctionType a, FunctionType b)
    {
        if (a.IsVarArg != b.IsVarArg || a.Params.Length != b.Params.Length || !SameShape(a.Return, b.Return))
        {
            return false;
        }

        for (int i = 0; i < a.Params.Length; i++)
        {
            if (!SameShape(a.Params[i], b.Params[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameShape(IRType a, IRType b) => a.Kind == b.Kind && a.Size == b.Size;

    private static string Escape(string text) => text.Replace("\n", "\\n").Replace("\t", "\\t");

    private static void Print(TextWriter output, string title, Counter counter)
    {
        if (counter.Count == 0)
        {
            return;
        }

        output.WriteLine();
        output.WriteLine($"{title} ({counter.Count} kinds):");
        foreach (var (name, count) in counter.Sorted())
        {
            output.WriteLine($"  {count,9}  {name}");
        }
    }

    private sealed class Counter
    {
        private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);

        public int Count => _counts.Count;

        public void Add(string key) => _counts[key] = _counts.GetValueOrDefault(key) + 1;

        public IEnumerable<(string Name, long Count)> Sorted() =>
            _counts.OrderByDescending(static p => p.Value).ThenBy(static p => p.Key, StringComparer.Ordinal).Select(static p => (p.Key, p.Value));
    }
}
