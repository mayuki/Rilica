using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// The functions of a C library by which a function is gone back to from those it called: <c>setjmp</c> notes a place,
/// and <c>longjmp</c> goes there. No C defines them, and a library has them as code of the machine, which is not
/// compiled here. So the linker makes them where a program refers to them and nothing of it defines them, as it makes
/// the function that calls the constructors, and the compiler knows what a call of them is.
/// </summary>
/// <remarks>
/// What is made of a function that goes to a place is a call of an intrinsic (<see cref="JumpIntrinsic"/>) with the
/// function's arguments: it is a function like another, with an address that can be taken. A function that notes a place
/// cannot be one: what it returns to twice is its caller, so the compiler puts other code in the place of a call of it
/// (<see cref="IsSetter"/>), and what is made here is only reached by a call that the compiler did not see as one, through
/// a pointer.
/// </remarks>
public static class Jumps
{
    /// <summary>What a made function that notes a place is a call of: the program has called it through a pointer.</summary>
    public const string SetIntrinsic = "llvm.rilica.setjmp";

    /// <summary>What a made function that goes to a place is a call of, with the buffer and the value.</summary>
    public const string JumpIntrinsic = "llvm.rilica.longjmp";

    /// <summary>The module that has what the linker made.</summary>
    public const string ModuleName = "<jumps>";

    /// <summary>
    /// The function of the C library that keeps the mask of signals in a buffer for <c>sigsetjmp</c>, whose second
    /// argument asks for that, and sets it again after a jump. Its arguments are the buffer and what <c>setjmp</c> gave.
    /// It is musl's, whose <c>sigsetjmp</c> is that call after one of <c>setjmp</c>.
    /// </summary>
    internal const string MaskKeeper = "__sigsetjmp_tail";

    // (sigsetjmp is a macro of __sigsetjmp in some libraries, and a function in others)
    private static readonly string[] s_maskKeepers = ["sigsetjmp", "__sigsetjmp"];
    private static readonly string[] s_setters = ["setjmp", "_setjmp", .. s_maskKeepers];
    private static readonly string[] s_jumpers = ["longjmp", "_longjmp", "siglongjmp"];

    /// <summary>The names that are made, each where the program refers to it and does not define it.</summary>
    public static IEnumerable<string> Names => s_setters.Concat(s_jumpers);

    /// <summary>Whether a function is one that the linker made to note a place: a call of it is no call.</summary>
    public static bool IsSetter(Function function) =>
        function.Blocks is [{ Instructions: [CallInst { IntrinsicName: SetIntrinsic }, ..] }];

    /// <summary>Whether a function of this name also keeps the mask of signals, where it is asked to.</summary>
    internal static bool KeepsMask(string name) => Array.IndexOf(s_maskKeepers, name) >= 0;

    /// <summary>
    /// The library's function that keeps the mask of signals for a function that was made to note a place; null for one
    /// that keeps none. Nothing gets to the call of it in that function: the compiler puts such calls where the place is.
    /// </summary>
    public static Function? KeeperOf(Function function) =>
        IsSetter(function) && function.Blocks[0].Instructions[1] is CallInst { Callee: Function keeper } ? keeper : null;

    /// <summary>
    /// Makes the function of a name, with the type that the program declares it with; null where that is not a type
    /// such a function has, and the name is then left to whatever the program takes it for.
    /// </summary>
    /// <param name="keepsMasks">Whether the program has the function that keeps the mask of signals.</param>
    internal static Function? Make(string name, FunctionType type, PointerType pointer, bool keepsMasks)
    {
        bool isSetter = Array.IndexOf(s_setters, name) >= 0;
        if (type.IsVarArg || type.Params.Length < 1 || type.Params[0] is not PointerType ||
            (isSetter ? type.Return is not IntType { Bits: 32 } : type.Params.Length != 2 || type.Params[1] is not IntType { Bits: 32 } || !type.Return.IsVoid))
        {
            return null;
        }

        var function = new Function
        {
            Type = pointer,
            Name = name,
            FunctionType = type,
            Linkage = Linkage.External,
            IsNoReturn = !isSetter,
            Arguments = [.. type.Params.Select(static (parameter, index) => new Argument { Type = parameter, Index = index })],
        };

        CallInst Call(string callee, IRType returns, BasicBlock block, params Value[] operands)
        {
            var signature = new FunctionType { Return = returns, Params = [.. operands.Select(static operand => operand.Type)] };
            return new CallInst
            {
                Type = returns,
                Op = Opcode.Call,
                Callee = new Function { Type = pointer, Name = callee, FunctionType = signature, Linkage = Linkage.External },
                FunctionType = signature,
                Operands = operands,
                Parent = block,
            };
        }

        var nothing = new VoidType();
        var block = function.AddBlock(new BasicBlock { Type = new LabelType() });
        block.Instructions.Add(isSetter ? Call(SetIntrinsic, nothing, block) : Call(JumpIntrinsic, nothing, block, function.Arguments));
        if (keepsMasks && KeepsMask(name) && type.Params is [_, IntType { Bits: 32 }])
        {
            block.Instructions.Add(Call(MaskKeeper, type.Return, block, function.Arguments));
        }

        block.Instructions.Add(new Instruction { Type = nothing, Op = Opcode.Unreachable, Parent = block });
        return function;
    }
}
