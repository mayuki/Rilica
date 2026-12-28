using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// The functions by which the runtime of a language throws an exception and looks at a frame that it passes: those of the
/// Itanium C++ ABI, "Level I: Base ABI" (<c>_Unwind_RaiseException</c> and the others), which a system has in libunwind or
/// libgcc. There they walk the frames of the machine's stack. Here an exception is one of .NET, which passes the frames, and
/// each function with a landing pad catches it. So the linker makes them where a program refers to them, as it makes
/// <see cref="Jumps"/>.
/// </summary>
/// <remarks>
/// A personality is asked about one frame at a time, by the function that has the pad: <see cref="Unwinding.Lander"/> asks it
/// first whether the pad takes the exception (the "search phase") and then has it say how the pad is entered (the "cleanup
/// phase"). What it is given to look at (the "context") is that pad's place in the table of the function, and what it says is
/// what it would have the registers be.
/// </remarks>
public static class Unwinder
{
    /// <summary>The module that has what the linker made.</summary>
    public const string ModuleName = "<unwinding>";

    // Answers of the ABI's functions and of personalities
    private const int CaughtByAnother = 1, FatalInCleanup = 2, EndOfStack = 5, HandlerFound = 6, InstallContext = 7, ContinueUnwind = 8;

    // What a personality is called for
    private const int SearchPhase = 1, CleanupPhase = 2, HandlerFrame = 4;

    // An exception: a number that says whose it is, the function that deletes it, and two words for the unwinder's own use
    private const int ExceptionCleanup = 8;

    /// <summary>
    /// What a function takes and gives, as C declares it: p is a pointer, l a number of 64 bits, i one of 32 and v nothing. What
    /// is given comes first.
    /// </summary>
    private static readonly Dictionary<string, string> s_functions = new(StringComparer.Ordinal)
    {
        [Unwinding.Lander] = "ipppi",
        ["_Unwind_RaiseException"] = "ip",
        ["_Unwind_Resume"] = "vp",
        ["_Unwind_Resume_or_Rethrow"] = "ip",
        ["_Unwind_ForcedUnwind"] = "ippp",
        ["_Unwind_DeleteException"] = "vp",
        ["_Unwind_Backtrace"] = "ipp",
        ["_Unwind_GetLanguageSpecificData"] = "lp",
        ["_Unwind_GetRegionStart"] = "lp",
        ["_Unwind_GetIP"] = "lp",
        ["_Unwind_GetIPInfo"] = "lpp",
        ["_Unwind_SetIP"] = "vpl",
        ["_Unwind_GetGR"] = "lpi",
        ["_Unwind_SetGR"] = "vpil",
        ["_Unwind_GetCFA"] = "lp",
        ["_Unwind_GetDataRelBase"] = "lp",
        ["_Unwind_GetTextRelBase"] = "lp",
        ["_Unwind_FindEnclosingFunction"] = "pp",
    };

    /// <summary>The names that are made, each where the program refers to it and does not define it.</summary>
    internal static IEnumerable<string> Names => s_functions.Keys;

    /// <summary>What a function keeps in its frame for its landing pads: the exception, and the number that says what the pad takes it for.</summary>
    internal static StructType KeptForPads(PointerType pointer)
    {
        int size = pointer.Bits / 8;
        return new StructType { Elements = [pointer, BlockWriter.Int], Offsets = [0, size], Size = 2 * size, StoreSize = 2 * size, Align = size };
    }

    /// <summary>Whether a function is one that a language throws by. (<c>_Unwind_Resume</c> has only what was thrown go on.)</summary>
    internal static bool Throws(string name) => name is "_Unwind_RaiseException" or "_Unwind_Resume_or_Rethrow";

    /// <summary>A declaration of one of the functions.</summary>
    internal static Function Declare(string name, PointerType pointer)
    {
        var types = s_functions[name].Select(letter => (IRType)(letter switch
        {
            'p' => pointer,
            'l' => BlockWriter.Long,
            'i' => BlockWriter.Int,
            _ => BlockWriter.Nothing,
        })).ToArray();
        return new Function
        {
            Type = pointer,
            Name = name,
            FunctionType = new FunctionType { Return = types[0], Params = types[1..] },
            Linkage = Linkage.External,

            // (all of it runs when something is thrown)
            IsNoInline = true,
            IsCold = true,
            Arguments = [.. types.Skip(1).Select(static (type, index) => new Argument { Type = type, Index = index })],
        };
    }

    /// <summary>Makes the function of a name.</summary>
    internal static Function Make(string name, PointerType pointer)
    {
        var function = Declare(name, pointer);
        var context = new Context(pointer);
        if (name == Unwinding.Lander)
        {
            MakeLander(function, pointer, context);
            return function;
        }

        var code = new BlockWriter(pointer, AddBlock(function));
        Value first = function.Arguments[0];
        switch (name)
        {
            // The exception is thrown, whoever may take it: nobody has been asked before. Where no function of the program does,
            // it gets to where the host entered it (EntryGuards)
            case "_Unwind_RaiseException" or "_Unwind_Resume" or "_Unwind_Resume_or_Rethrow":
                code.Call(Unwinding.Throw, BlockWriter.Nothing, first);
                code.Unreachable();
                break;

            case "_Unwind_DeleteException":
                Delete(function, pointer, code, first).Return();
                break;

            case "_Unwind_GetLanguageSpecificData" or "_Unwind_GetRegionStart":
                code.Return(code.Load(BlockWriter.Long, first, context.Table));
                break;

            case "_Unwind_GetIPInfo":
                // (whether the address is that of an instruction that has not run, as after a signal: it is behind a call)
                code.Store(BlockWriter.Number(BlockWriter.Int, 0), function.Arguments[1]);
                goto case "_Unwind_GetIP";

            case "_Unwind_GetIP":
                code.Return(code.Load(BlockWriter.Long, first, context.Place));
                break;

            case "_Unwind_SetIP":
                code.Store(function.Arguments[1], first, context.Place);
                code.Return();
                break;

            case "_Unwind_GetGR":
                code.Return(code.Load(BlockWriter.Long, RegisterOf(code)));
                break;

            case "_Unwind_SetGR":
                code.Store(function.Arguments[2], RegisterOf(code));
                code.Return();
                break;

            // No frame of the program's can be looked at
            case "_Unwind_Backtrace":
                code.Return(BlockWriter.Number(BlockWriter.Int, EndOfStack));
                break;

            // (what ends a thread from outside, past handlers that may not take it)
            case "_Unwind_ForcedUnwind":
                code.Return(BlockWriter.Number(BlockWriter.Int, FatalInCleanup));
                break;

            case "_Unwind_FindEnclosingFunction":
                code.Return(new ConstantNull { Type = pointer });
                break;

            default:
                code.Return(BlockWriter.Number(BlockWriter.Long, 0));
                break;
        }

        return function;

        // The registers that a pad is entered with are 0 and 1 on AArch64 (what C's __builtin_eh_return_data_regno gives); no
        // other is written or read by a personality, and they would be the same two here
        Value RegisterOf(BlockWriter code) => code.Offset(
            first,
            code.Compute(
                Opcode.Add,
                BlockWriter.Long,
                code.Compute(Opcode.Shl, BlockWriter.Long, code.Compute(Opcode.ZExt, BlockWriter.Long, code.Compute(Opcode.And, BlockWriter.Int, function.Arguments[1], BlockWriter.Number(BlockWriter.Int, 1))), BlockWriter.Number(BlockWriter.Long, 3)),
                BlockWriter.Number(BlockWriter.Long, context.Registers)));
    }

    /// <summary>Has an exception deleted by the runtime that it is of, for one that is not. Returns what writes on behind that.</summary>
    internal static BlockWriter Delete(Function function, PointerType pointer, BlockWriter code, Value exception)
    {
        BasicBlock delete = AddBlock(function), end = AddBlock(function);
        var cleanup = code.Load(pointer, exception, ExceptionCleanup);
        code.Branch(code.AreEqual(cleanup, new ConstantNull { Type = pointer }), end, delete);
        code = new BlockWriter(pointer, delete);
        code.Call(cleanup, BlockWriter.Nothing, BlockWriter.Number(BlockWriter.Int, CaughtByAnother), exception);
        code.Branch(end);
        return new BlockWriter(pointer, end);
    }

    private static BasicBlock AddBlock(Function function) => function.AddBlock(new BasicBlock { Type = new LabelType() });

    /// <summary>
    /// What a personality is given to look at a frame by: the table, which is the function's start too, where in the function
    /// the exception came out, and the two registers.
    /// </summary>
    private readonly struct Context(PointerType pointer)
    {
        public long Table => 0;
        public long Place => 8;
        public long Registers => 16;

        public StructType Type { get; } = new()
        {
            Elements = [pointer, pointer, BlockWriter.Long, BlockWriter.Long],
            Offsets = [0, 8, 16, 24],
            Size = 32,
            StoreSize = 32,
            Align = 8,
        };
    }

    /// <summary>
    /// <see cref="Unwinding.Lander"/>, with what the function keeps for its pads (where the exception is already), the
    /// personality, the table and the number of the pad: 1 if the pad takes the exception, and else 0.
    /// </summary>
    private static void MakeLander(Function function, PointerType pointer, Context context)
    {
        BasicBlock start = AddBlock(function), clean = AddBlock(function), entered = AddBlock(function), passed = AddBlock(function),
            enter = AddBlock(function), pass = AddBlock(function), wrong = AddBlock(function);
        var (kept, personality, table, number) = (function.Arguments[0], function.Arguments[1], function.Arguments[2], function.Arguments[3]);

        var code = new BlockWriter(pointer, start);
        var frame = code.Allocate(context.Type);
        var exception = code.Load(pointer, kept);
        var place = code.Offset(table, code.Compute(Opcode.ZExt, BlockWriter.Long, number));
        code.Store(table, frame, context.Table);
        code.Store(place, frame, context.Place);
        code.Store(Number(0), frame, context.Registers);
        code.Store(Number(0), frame, context.Registers + 8);
        var kind = code.Load(BlockWriter.Long, exception);
        var found = Ask(code, Int(SearchPhase));
        Value isFound = code.AreEqual(found, Int(HandlerFound)), isPassed = code.AreEqual(found, Int(ContinueUnwind));
        code.Branch(code.Compute(Opcode.Or, BlockWriter.Bit, isFound, isPassed), clean, wrong);

        // One that takes nothing may clean up all the same
        code = new BlockWriter(pointer, clean);
        var answer = Ask(code, code.Compute(Opcode.Select, BlockWriter.Int, isFound, Int(CleanupPhase | HandlerFrame), Int(CleanupPhase)));
        code.Branch(code.AreEqual(answer, Int(InstallContext)), entered, passed);

        code = new BlockWriter(pointer, entered);
        code.Branch(code.AreEqual(code.Load(pointer, frame, context.Place), place), enter, wrong);

        code = new BlockWriter(pointer, enter);
        code.Store(code.Load(pointer, frame, context.Registers), kept);
        code.Store(code.Compute(Opcode.Trunc, BlockWriter.Int, code.Load(BlockWriter.Long, frame, context.Registers + 8)), kept, pointer.Bits / 8);
        code.Return(Int(1));

        code = new BlockWriter(pointer, passed);
        code.Branch(code.Compute(Opcode.And, BlockWriter.Bit, isPassed, code.AreEqual(answer, Int(ContinueUnwind))), pass, wrong);
        new BlockWriter(pointer, pass).Return(Int(0));

        // The personality found an error in the table or in what was thrown
        code = new BlockWriter(pointer, wrong);
        code.Call("llvm.trap", BlockWriter.Nothing);
        code.Unreachable();

        // (the version of the interface comes first)
        CallInst Ask(BlockWriter code, Value actions) => code.Call(personality, BlockWriter.Int, Int(1), actions, kind, exception, frame);

        static ConstantInt Int(int value) => BlockWriter.Number(BlockWriter.Int, value);
        static ConstantInt Number(long value) => BlockWriter.Number(BlockWriter.Long, value);
    }
}
