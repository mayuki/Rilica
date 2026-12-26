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

    // (sigsetjmp is a macro of __sigsetjmp in some libraries, and a function in others. The mask of signals that it
    // is told to keep is not kept: a program here is sent no signals.)
    private static readonly string[] s_setters = ["setjmp", "_setjmp", "sigsetjmp", "__sigsetjmp"];
    private static readonly string[] s_jumpers = ["longjmp", "_longjmp", "siglongjmp"];

    /// <summary>The names that are made, each where the program refers to it and does not define it.</summary>
    public static IEnumerable<string> Names => s_setters.Concat(s_jumpers);

    /// <summary>Whether a function is one that the linker made to note a place: a call of it is no call.</summary>
    public static bool IsSetter(Function function) =>
        function.Blocks is [{ Instructions: [CallInst { IntrinsicName: SetIntrinsic }, ..] }];

    /// <summary>
    /// Makes the function of a name, with the type that the program declares it with; null where that is not a type
    /// such a function has, and the name is then left to whatever the program takes it for.
    /// </summary>
    internal static Function? Make(string name, FunctionType type, PointerType pointer)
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

        var nothing = new VoidType();
        Value[] operands = isSetter ? [] : function.Arguments;
        var signature = new FunctionType { Return = nothing, Params = [.. operands.Select(static operand => operand.Type)] };
        var block = function.AddBlock(new BasicBlock { Type = new LabelType() });
        block.Instructions.Add(new CallInst
        {
            Type = nothing,
            Op = Opcode.Call,
            Callee = new Function
            {
                Type = pointer,
                Name = isSetter ? SetIntrinsic : JumpIntrinsic,
                FunctionType = signature,
                Linkage = Linkage.External,
            },
            FunctionType = signature,
            Operands = operands,
            Parent = block,
        });
        block.Instructions.Add(new Instruction { Type = nothing, Op = Opcode.Unreachable, Parent = block });
        return function;
    }
}
