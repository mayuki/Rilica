using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using LLVMSharp.Interop;
using Rilica.IR;

namespace Rilica.Llvm;

/// <summary>What became of the assembly in a module.</summary>
/// <param name="Code">The machine code, or null where there is none.</param>
/// <param name="Refused">The inline assembly that is still in the module since LLVM makes no code of it, with why.</param>
internal sealed record OutlinedAssembly(AssembledCode? Code, IReadOnlyDictionary<IntPtr, string> Refused);

/// <summary>
/// Takes the assembly out of a module for AArch64: each piece of inline assembly becomes a function that is nothing but it,
/// which LLVM compiles to machine code, and the module calls that function in its place.
/// </summary>
/// <remarks>
/// <para>
/// What a piece of inline assembly means is more than its text: the operands get registers by their constraints, and what
/// the text says of them (<c>${0:w}</c>) depends on these. LLVM decides that as it would in the function that the assembly
/// is from. As arguments and results are where AAPCS64 has them, the function is one like any that C calls.
/// </para>
/// <para>
/// An operand that has to be a number or an address which is known (<c>"i"</c>) cannot be an argument. It stays in the
/// function, so pieces of the same text with other such operands are other functions, and the call does not pass it.
/// </para>
/// </remarks>
internal sealed unsafe partial class AssemblyOutliner
{
    private readonly LLVMModuleRef _module;
    private readonly ModuleConverter _converter;
    private readonly AssemblyOptions _options;
    private readonly Diagnostics _diagnostics;

    /// <summary>The pieces by what makes one the same as another, in the order in which the module has them.</summary>
    private readonly OrderedDictionary<string, Piece> _pieces = [];

    private readonly Dictionary<IntPtr, string> _refused = [];
    private readonly List<string> _problems = [];

    private AssemblyOutliner(LLVMModuleRef module, ModuleConverter converter, AssemblyOptions options, Diagnostics diagnostics) =>
        (_module, _converter, _options, _diagnostics) = (module, converter, options, diagnostics);

    /// <summary>Something that becomes a function in machine code.</summary>
    /// <param name="Site">The first call of the assembly, or the function that has nothing else in it.</param>
    /// <param name="Text">The inline assembly; of a function, nothing.</param>
    private sealed record Piece(string Name, LLVMValueRef Site, bool IsFunction, string Text = "")
    {
        /// <summary>The calls that are the same, the first included.</summary>
        public List<LLVMValueRef> Calls { get; } = [];
    }

    /// <summary>Gives what takes the assembly out of a module, or null where there is none to be taken out.</summary>
    public static AssemblyOutliner? For(LLVMModuleRef module, ModuleConverter converter, AssemblyOptions? options, Diagnostics diagnostics)
    {
        if (options is null || !module.Target.StartsWith("aarch64", StringComparison.Ordinal))
        {
            return null;
        }

        var outliner = new AssemblyOutliner(module, converter, options, diagnostics);
        outliner.FindModuleAssembly();
        outliner.FindPieces();
        return outliner._pieces.Count > 0 || outliner._moduleAssembly is not null ? outliner : null;
    }

    /// <summary>Makes the machine code and changes the module to one that calls it.</summary>
    /// <param name="suffix">What makes a name of the module's own one that no other has.</param>
    public OutlinedAssembly Run(string suffix)
    {
        ModuleLoader.InitializeTargets();
        List<Piece> pieces = [.. _pieces.Values.Select(piece => piece.IsFunction ? piece : piece with { Name = $"{piece.Name}.{suffix}" })];
        byte[]? code = Assemble(pieces, _moduleAssembly, out string[] errors);
        if (code is null)
        {
            // One that LLVM refuses is no reason to do without the others
            pieces = WithoutRefused(pieces);
            code = Assemble(pieces, _moduleAssembly, out errors) ?? throw new ModuleLoadException(string.Join("; ", errors));
        }

        foreach (var piece in pieces)
        {
            if (piece.IsFunction)
            {
                TakeContentOut(piece.Site);
            }
            else
            {
                ReplaceCalls(piece);
            }
        }

        if (_moduleAssembly is not null)
        {
            SetModuleAssembly(_module, _keptAssembly);
        }

        if (pieces.Count == 0 && _moduleAssembly is null && _problems.Count == 0)
        {
            return new OutlinedAssembly(null, _refused);
        }

        var texts = pieces.Where(static piece => !piece.IsFunction).ToDictionary(static piece => piece.Name, static piece => piece.Text, StringComparer.Ordinal);
        return new OutlinedAssembly(new AssembledCode(code, suffix, texts, _problems), _refused);
    }

    private List<Piece> WithoutRefused(List<Piece> pieces)
    {
        if (_moduleAssembly is not null && Assemble([], _moduleAssembly, out string[] problems) is null)
        {
            _problems.AddRange(problems.Select(static problem => $"the assembly between the functions: {problem}"));
            _moduleAssembly = null;
        }

        var accepted = new List<Piece>();
        foreach (var piece in pieces)
        {
            if (Assemble([piece], _moduleAssembly, out string[] errors) is not null)
            {
                accepted.Add(piece);
                continue;
            }

            foreach (var assembly in piece.IsFunction ? AssemblyOf(piece.Site) : [CalledValue(piece.Site)])
            {
                _refused.TryAdd(assembly.Handle, string.Join("; ", errors));
            }
        }

        return accepted;
    }

    // ---- What there is ----

    private static LLVMValueRef CalledValue(LLVMValueRef call) => LLVM.GetCalledValue(call);

    private static bool IsAssembly(LLVMValueRef call) => LLVM.IsAInlineAsm(CalledValue(call)) is not null;

    private static IEnumerable<LLVMValueRef> InstructionsOf(LLVMValueRef function)
    {
        for (var block = function.FirstBasicBlock; block.Handle != 0; block = block.Next)
        {
            for (var instruction = block.FirstInstruction; instruction.Handle != 0; instruction = instruction.NextInstruction)
            {
                yield return instruction;
            }
        }
    }

    private static IEnumerable<LLVMValueRef> AssemblyOf(LLVMValueRef function) =>
        InstructionsOf(function).Where(static instruction => instruction.InstructionOpcode == LLVMOpcode.LLVMCall && IsAssembly(instruction)).Select(CalledValue);

    private void FindPieces()
    {
        uint naked = LLVMContextRef.GetEnumAttributeKindForName("naked");
        for (var function = _module.FirstFunction; function.Handle != 0; function = function.NextFunction)
        {
            if (function.IsDeclaration)
            {
                continue;
            }

            if (LLVM.GetEnumAttributeAtIndex(function, LLVMAttributeIndex.LLVMAttributeFunctionIndex, naked) is not null)
            {
                _pieces.Add(function.Name, new Piece(function.Name, function, IsFunction: true));
                continue;
            }

            foreach (var instruction in InstructionsOf(function))
            {
                var opcode = instruction.InstructionOpcode;
                if (opcode is not (LLVMOpcode.LLVMCall or LLVMOpcode.LLVMCallBr) || !IsAssembly(instruction) ||
                    (opcode == LLVMOpcode.LLVMCall && _options.IsCompiled(_converter.ConvertInlineAssembly(CalledValue(instruction)))))
                {
                    continue;
                }

                string key = KeyOf(function, instruction);
                if (!_pieces.TryGetValue(key, out var piece))
                {
                    // (a point is in no name of C, so that nobody else has one like it)
                    _pieces.Add(key, piece = new Piece($"{function.Name}.asm{_pieces.Count}", instruction, IsFunction: false, CalledValue(instruction).InlineAsmString));
                }

                piece.Calls.Add(instruction);
            }
        }
    }

    /// <summary>
    /// What makes two pieces the same: the text with its constraints (which count the labels too) and types, the operands that
    /// stay in it, and the features that the assembler is to know. LLVM has each value once in a context, so that its address says which it is:
    /// not the name of a variable, but the variable and the place in it. One that has something in another section is the same
    /// as none: it is a variable of each place that has the assembly.
    /// </summary>
    private string KeyOf(LLVMValueRef function, LLVMValueRef call)
    {
        var key = new StringBuilder();
        if (MayDefineData(CalledValue(call).InlineAsmString))
        {
            key.Append(_pieces.Count).Append(". ");
        }

        key.Append(CalledValue(call).Handle);
        foreach (string name in s_processorAttributes)
        {
            key.Append(' ').Append(ProcessorAttribute(function, name));
        }

        bool[] stays = StayingOperands(call);
        for (uint i = 0; i < stays.Length; i++)
        {
            key.Append(' ').Append(stays[i] ? call.GetOperand(i).Handle : 0);
            foreach (nint attribute in AttributesOf(call, i))
            {
                key.Append(':').Append(attribute);
            }
        }

        return key.ToString();
    }

    /// <summary>
    /// Whether a piece may put something in another section. (Where the module's assembly defines macros, any may: what they
    /// do is not looked at.)
    /// </summary>
    private bool MayDefineData(string text) =>
        SectionDirective.IsMatch(text) || _moduleAssembly?.Contains(".macro", StringComparison.OrdinalIgnoreCase) is true;

    [GeneratedRegex(@"\.(pushsection|section|subsection|data|bss)\b")]
    private static partial Regex SectionDirective { get; }

    private static readonly string[] s_processorAttributes = ["target-cpu", "target-features"];

    private static nint ProcessorAttribute(LLVMValueRef function, string name)
    {
        using var kind = new MarshaledString(name);
        return (nint)LLVM.GetStringAttributeAtIndex(function, LLVMAttributeIndex.LLVMAttributeFunctionIndex, kind, (uint)kind.Length);
    }

    /// <summary>What the IR says of an operand: the type of what one in memory points to.</summary>
    private static nint[] AttributesOf(LLVMValueRef call, uint operand)
    {
        var index = (LLVMAttributeIndex)(operand + 1);
        nint[] attributes = new nint[LLVM.GetCallSiteAttributeCount(call, index)];
        fixed (nint* first = attributes)
        {
            LLVM.GetCallSiteAttributes(call, index, (LLVMOpaqueAttributeRef**)first);
        }

        return attributes;
    }

    /// <summary>
    /// Says of each operand whether it stays in the function that is made of the assembly: one that is a constant, where the
    /// constraint takes one that is no register.
    /// </summary>
    private static bool[] StayingOperands(LLVMValueRef call)
    {
        // Letters of LLVM's own ("i", "n", "s", "E", "F", "X") and of AArch64's (the numbers that an instruction has room for,
        // and "S" for the address of a symbol)
        const string constants = "insEFXSIJKLMNYZ";

        // The operands of the call are, in the order of the constraints, the outputs in memory and all inputs
        string[] constraints =
        [
            .. CalledValue(call).InlineAsmConstraintString.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Where(static constraint => constraint[0] is not ('~' or '!') && (constraint[0] != '=' || constraint.Contains('*'))),
        ];
        bool[] stays = new bool[LLVM.GetNumArgOperands(call)];
        for (int i = 0; i < stays.Length && i < constraints.Length; i++)
        {
            stays[i] = constraints[i][0] != '=' && !constraints[i].Contains('{') && constraints[i].AsSpan().ContainsAny(constants) &&
                LLVM.IsConstant(call.GetOperand((uint)i)) != 0;
        }

        return stays;
    }
}
