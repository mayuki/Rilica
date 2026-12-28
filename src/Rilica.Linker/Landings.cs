using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// Makes the landing pads of a module's functions what the compiler knows (<see cref="Unwinding"/>): a pad is entered with
/// what the function keeps in its frame, and one that takes only some exceptions has a table that the language's personality
/// reads (<see cref="LandingTable"/>).
/// </summary>
/// <remarks>
/// It is the linker that does this since the tables are data, which has its place before anything is compiled, and since they
/// name what the program is linked for: the types that are caught, and the functions that read the table.
/// </remarks>
internal static class Landings
{
    private const string TypeNumber = "llvm.eh.typeid.for";

    /// <summary>Rewrites the functions of a module that have landing pads. Returns whether there are any.</summary>
    public static bool Run(Module module)
    {
        var functions = module.Functions.FindAll(static function => function.Blocks.Exists(static block => block.Instructions.Exists(IsOfALanding)));
        foreach (var function in functions)
        {
            Rewrite(module, function);
        }

        if (functions.Count > 0)
        {
            RemovePersonalities(module, functions);
        }

        return functions.Count > 0;
    }

    private static bool IsOfALanding(Instruction instruction) =>
        instruction.Op is Opcode.LandingPad or Opcode.Resume || TypeAskedFor(instruction) is not null;

    /// <summary>The type whose number in the function's table an instruction gives, or null for any other instruction.</summary>
    private static Constant? TypeAskedFor(Instruction instruction) =>
        instruction is CallInst { IntrinsicName: { } name, Operands: [Constant type] } && name.StartsWith(TypeNumber, StringComparison.Ordinal) ? type : null;

    private static void Rewrite(Module module, Function function)
    {
        var pointer = module.PointerType;
        int size = pointer.Bits / 8;
        var pair = Unwinder.KeptForPads(pointer);
        var start = new List<Instruction>();
        var kept = new BlockWriter(pointer, function.Blocks[0], start).Allocate(pair);

        var table = new LandingTable(pointer);
        var numbers = new Dictionary<BasicBlock, int>();
        var replaced = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
        foreach (var block in function.Blocks)
        {
            var code = new List<Instruction>(block.Instructions.Count);
            foreach (var instruction in block.Instructions)
            {
                var writer = new BlockWriter(pointer, block, code, instruction.Location);
                if (instruction is LandingPadInst pad)
                {
                    if (pad.Operands.Length > 0)
                    {
                        numbers.Add(block, table.Add(pad));
                    }

                    Value exception = writer.Load(pointer, kept), selector = writer.Load(BlockWriter.Int, kept, size);
                    replaced[pad] = writer.Insert(writer.Insert(new ConstantUndef { Type = pair, IsPoison = true }, exception, 0), selector, 1);
                }
                else if (instruction.Op == Opcode.Resume)
                {
                    writer.Call(Unwinding.Throw, BlockWriter.Nothing, writer.Extract(instruction.Operands[0], 0));
                    writer.Unreachable();
                }
                else if (TypeAskedFor(instruction) is { } type)
                {
                    replaced[instruction] = BlockWriter.Number(BlockWriter.Int, table.NumberOf(type));
                }
                else
                {
                    code.Add(instruction);
                }
            }

            block.Instructions.Clear();
            block.Instructions.AddRange(code);
        }

        function.Blocks[0].Instructions.InsertRange(0, start);
        GlobalVariable? built = null;
        Function? lander = null;
        if (table.HasPads)
        {
            module.Add(built = table.Build("rilica.landings." + function.Name));
            lander = LanderOf(module);
        }

        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            for (int i = 0; i < instruction.Operands.Length; i++)
            {
                if (replaced.TryGetValue(instruction.Operands[i], out var by))
                {
                    instruction.Operands[i] = by;
                }
            }

            // Which pad the branch after a call goes to is said to what handles the exception
            if (instruction is CallInst { IntrinsicName: Unwinding.Landed, Parent.Terminator: BranchInst { TrueTarget: var target } } landed)
            {
                landed.Operands = numbers.TryGetValue(target, out int number)
                    ? [kept, lander!, PersonalityOf(function), built!, BlockWriter.Number(BlockWriter.Int, number)]
                    : [kept];
            }
        }
    }

    private static Value PersonalityOf(Function function) =>
        function.Personality ?? throw new LinkException($"{function.Parent.Name}: '{function.Name}' has a landing pad with clauses, and no personality");

    /// <summary>The module's declaration of the function that asks a personality, which the linker makes (<see cref="Unwinder"/>).</summary>
    private static Function LanderOf(Module module)
    {
        if (module.Functions.Find(static function => function.Name == Unwinding.Lander) is { } known)
        {
            return known;
        }

        var declared = Unwinder.Declare(Unwinding.Lander, module.PointerType);
        module.Add(declared);
        return declared;
    }

    /// <summary>
    /// Takes the personalities from functions that have been rewritten. Of one that was asked nothing, since every pad that
    /// names it only cleans up, nothing is left: a library of C with its <c>cleanup</c> attribute does not have it.
    /// </summary>
    private static void RemovePersonalities(Module module, List<Function> rewritten)
    {
        var unused = new HashSet<Function>(ReferenceEqualityComparer.Instance);
        foreach (var function in rewritten)
        {
            if (function.Personality is Function { IsDeclaration: true } personality)
            {
                unused.Add(personality);
            }

            function.Personality = null;
        }

        // (a module with pads that ask has its personality in a table's branch, and is not looked through any further)
        var named = module.Functions
            .SelectMany(static function => function.Blocks)
            .SelectMany(static block => block.Instructions)
            .SelectMany(static instruction => instruction is CallInst call ? [call.Callee, .. call.Operands] : instruction.Operands)
            .Concat(module.Functions.Select(static function => function.Personality).OfType<Value>())
            .Concat(module.Globals.Select(static variable => variable.Initializer).OfType<Value>())
            .Concat(module.Aliases.Select(static alias => alias.Aliasee));
        foreach (var value in named)
        {
            if (unused.Count == 0)
            {
                return;
            }

            RemoveNamed(value);
        }

        module.Functions.RemoveAll(unused.Contains);

        void RemoveNamed(Value value)
        {
            Constant[] parts = [];
            switch (value)
            {
                case Function function:
                    unused.Remove(function);
                    break;
                case ConstantAggregate aggregate:
                    parts = aggregate.Elements;
                    break;
                case ConstantExpr expression:
                    parts = expression.Operands;
                    break;
            }

            foreach (var part in parts)
            {
                RemoveNamed(part);
            }
        }
    }
}
