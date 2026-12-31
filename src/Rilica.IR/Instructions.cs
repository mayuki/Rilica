namespace Rilica.IR;

public enum Opcode
{
    // Terminators
    Ret,
    Br,
    Switch,
    IndirectBr,
    Unreachable,

    /// <summary><c>resume</c>: an exception goes on to the function's caller. Operand 0 is what the landing pad gave that it came to.</summary>
    Resume,

    // Integer arithmetic
    Add,
    Sub,
    Mul,
    UDiv,
    SDiv,
    URem,
    SRem,
    Shl,
    LShr,
    AShr,
    And,
    Or,
    Xor,

    // Floating point arithmetic
    FAdd,
    FSub,
    FMul,
    FDiv,
    FRem,
    FNeg,

    // Memory
    Alloca,
    Load,
    Store,
    GetElementPtr,
    Fence,
    AtomicCmpXchg,
    AtomicRMW,

    // Conversions
    Trunc,
    ZExt,
    SExt,
    FPToUI,
    FPToSI,
    UIToFP,
    SIToFP,
    FPTrunc,
    FPExt,
    PtrToInt,
    IntToPtr,
    BitCast,
    AddrSpaceCast,

    // Other
    ICmp,
    FCmp,
    Phi,
    Call,
    Select,
    VAArg,
    ExtractValue,
    InsertValue,
    ExtractElement,
    InsertElement,
    ShuffleVector,
    Freeze,
    LandingPad,

    /// <summary>An instruction the toolkit does not compile (callbr, catchswitch, ...).</summary>
    Unsupported,
}

public enum IntPredicate
{
    Eq,
    Ne,
    Ugt,
    Uge,
    Ult,
    Ule,
    Sgt,
    Sge,
    Slt,
    Sle,
}

/// <summary>Floating point comparisons; the values are LLVM's (bit 0: equal, 1: greater, 2: less, 3: unordered).</summary>
public enum FloatPredicate
{
    False = 0,
    Oeq = 1,
    Ogt = 2,
    Oge = 3,
    Olt = 4,
    Ole = 5,
    One = 6,
    Ord = 7,
    Uno = 8,
    Ueq = 9,
    Ugt = 10,
    Uge = 11,
    Ult = 12,
    Ule = 13,
    Une = 14,
    True = 15,
}

public enum AtomicOrdering
{
    NotAtomic,
    Unordered,
    Monotonic,
    Acquire,
    Release,
    AcquireRelease,
    SequentiallyConsistent,
}

public enum AtomicRMWOp
{
    Xchg,
    Add,
    Sub,
    And,
    Nand,
    Or,
    Xor,
    Max,
    Min,
    UMax,
    UMin,
    FAdd,
    FSub,
    FMax,
    FMin,
    FMaximum,
    FMinimum,
    Unsupported,
}

/// <summary>An instruction. Instructions with more than operands to say are of a derived class.</summary>
public class Instruction : Value
{
    public required Opcode Op { get; init; }
    public Value[] Operands { get; set; } = [];
    public BasicBlock Parent { get; set; } = null!;

    /// <summary>Where in the source the instruction is from, or null when the IR does not say.</summary>
    public DebugLocation? Location { get; set; }

    /// <summary>The source line the instruction was compiled from, or 0 when there is no debug information.</summary>
    public int Line => Location?.Line ?? 0;

    /// <summary>The position of the instruction in its function, set by <see cref="Function"/> numbering.</summary>
    public int Id { get; set; } = -1;

    public bool IsTerminator => Op is Opcode.Ret or Opcode.Br or Opcode.Switch or Opcode.IndirectBr or Opcode.Unreachable or Opcode.Resume;

    /// <summary>Another instruction that does the same with the same operands, and is in no block yet.</summary>
    public Instruction Copy()
    {
        var copy = (Instruction)MemberwiseClone();
        (copy.Operands, copy.Parent) = ([.. Operands], null!);
        return copy;
    }

    public override string ToString() => Type.IsVoid ? Op.ToString() : $"%{Name ?? Id.ToString()} = {Op}";
}

/// <summary><c>br</c>: one target, or a condition (operand 0) and two.</summary>
public sealed class BranchInst : Instruction
{
    public required BasicBlock TrueTarget { get; init; }
    public BasicBlock? FalseTarget { get; init; }

    public bool IsConditional => FalseTarget is not null;

    /// <summary>
    /// Whether it is no computation that decides, but whether an exception came out of the call before it: the true target is the
    /// landing pad then (<see cref="Unwinding"/>).
    /// </summary>
    public bool IsOfLanding => Operands is [CallInst { IntrinsicName: Unwinding.Landed }];

    /// <summary>The weights of <c>!prof</c> for the true and the false target, or 0 when there are none.</summary>
    public uint TrueWeight { get; init; }
    public uint FalseWeight { get; init; }
}

/// <summary><c>switch</c>: operand 0 is the value switched on.</summary>
public sealed class SwitchInst : Instruction
{
    public required BasicBlock DefaultTarget { get; init; }
    public required (ConstantInt Value, BasicBlock Target)[] Cases { get; init; }

    /// <summary>
    /// Whether the value is always one of the cases, since LLVM's <c>unreachable</c> is where it goes otherwise. WebAssembly's
    /// instruction of that name is a trap, and so are the blocks for wrong values that Rilica makes itself: with those it is not.
    /// </summary>
    public bool IsAlwaysACase { get; init; }
}

/// <summary><c>indirectbr</c>: operand 0 is the address of the block to go to.</summary>
public sealed class IndirectBrInst : Instruction
{
    public required BasicBlock[] Destinations { get; init; }
}

/// <summary><c>alloca</c>: operand 0 is the number of elements.</summary>
public sealed class AllocaInst : Instruction
{
    public required IRType AllocatedType { get; init; }
    public required int Align { get; init; }
}

/// <summary><c>load</c>: operand 0 is the address.</summary>
public sealed class LoadInst : Instruction
{
    public required int Align { get; init; }
    public bool IsVolatile { get; set; }
    public AtomicOrdering Ordering { get; init; }
}

/// <summary><c>store</c>: operand 0 is the value, operand 1 the address.</summary>
public sealed class StoreInst : Instruction
{
    public required int Align { get; init; }
    public bool IsVolatile { get; init; }
    public AtomicOrdering Ordering { get; init; }
}

/// <summary><c>getelementptr</c>: operand 0 is the base address, the others are the indices.</summary>
public sealed class GetElementPtrInst : Instruction
{
    public required IRType SourceElementType { get; init; }
    public bool IsInBounds { get; init; }
}

public sealed class ICmpInst : Instruction
{
    public required IntPredicate Predicate { get; init; }
}

public sealed class FCmpInst : Instruction
{
    public required FloatPredicate Predicate { get; init; }
}

public sealed class PhiInst : Instruction
{
    /// <summary>
    /// The block each operand comes from, in the order of the operands. (Set with the operands where the ways to a
    /// block are known after the phi is made, as those back to the start of a loop are.)
    /// </summary>
    public required BasicBlock[] IncomingBlocks { get; set; }
}

/// <summary><c>call</c>: the operands are the arguments.</summary>
public sealed class CallInst : Instruction
{
    /// <summary>A <see cref="Function"/>, an <see cref="InlineAsm"/>, or any value that is a function's address.</summary>
    public Value Callee { get; set; } = null!;

    /// <summary>The type the call is made with, which need not be the callee's own.</summary>
    public required FunctionType FunctionType { get; set; }

    /// <summary>The attributes of each argument at this call.</summary>
    public ParameterAttributes[] ArgumentAttributes { get; init; } = [];

    public bool IsTailCall { get; init; }

    /// <summary>
    /// The program depends on it that the caller's frame is given up before the callee runs (<c>musttail</c>). A
    /// <c>ret</c> of the result follows.
    /// </summary>
    public bool IsMustTail { get; init; }

    /// <summary>
    /// The one argument that is not in the type is no variable argument, but what the function gets for all of them
    /// (<see cref="MachineCodeFunctions.List"/>).
    /// </summary>
    public bool HasList { get; init; }

    /// <summary>
    /// What a call through a pointer calls if the pointer is of a function that takes the registers of a machine
    /// (<see cref="Function.TakesRegisters"/>), and that no type fits therefore: a function with the arguments of this call, and
    /// the pointer as a number after them. Null in a program that has no pointer to such a function.
    /// </summary>
    public Function? ForMachineCode { get; set; }

    /// <summary>The name of the intrinsic called (<c>llvm.memcpy.p0.p0.i64</c>), or null.</summary>
    public string? IntrinsicName => Callee is Function { IsIntrinsic: true } f ? f.Name : null;
}

/// <summary><c>extractvalue</c>: operand 0 is the aggregate.</summary>
public sealed class ExtractValueInst : Instruction
{
    public required int[] Indices { get; init; }
}

/// <summary><c>insertvalue</c>: operand 0 is the aggregate, operand 1 the element.</summary>
public sealed class InsertValueInst : Instruction
{
    public required int[] Indices { get; init; }
}

/// <summary>
/// <c>shufflevector</c>: operands 0 and 1 are two vectors of the same type. Each element of the result is the element
/// of the two put one after the other that the mask names, or any value where the mask has -1.
/// </summary>
public sealed class ShuffleVectorInst : Instruction
{
    public required int[] Mask { get; init; }
}

/// <summary><c>atomicrmw</c>: operand 0 is the address, operand 1 the value.</summary>
public sealed class AtomicRMWInst : Instruction
{
    public required AtomicRMWOp Operation { get; init; }
    public AtomicOrdering Ordering { get; init; }
    public bool IsVolatile { get; init; }
}

/// <summary><c>cmpxchg</c>: operands are the address, the expected value and the new value.</summary>
public sealed class AtomicCmpXchgInst : Instruction
{
    public AtomicOrdering SuccessOrdering { get; init; }
    public AtomicOrdering FailureOrdering { get; init; }
    public bool IsWeak { get; init; }
    public bool IsVolatile { get; init; }
}

public sealed class FenceInst : Instruction
{
    public AtomicOrdering Ordering { get; init; }
}

/// <summary>
/// <c>landingpad</c>: what an exception comes to that came out of a call of the function (<see cref="Unwinding"/>). It is the
/// first instruction of its block, after the phis. Its value is the exception and a number that says which clause took it.
/// The operands are the clauses, in the order they are asked in: the type of the exceptions that one takes (a null pointer
/// for all, <c>catch</c>), or an array of the types whose exceptions it lets pass (<c>filter</c>).
/// </summary>
public sealed class LandingPadInst : Instruction
{
    /// <summary>An exception that no clause takes comes here as well, and goes on afterwards (<see cref="Opcode.Resume"/>).</summary>
    public required bool IsCleanup { get; init; }
}

/// <summary>An instruction that is not compiled.</summary>
public sealed class UnsupportedInst : Instruction
{
    /// <summary>
    /// LLVM's name for it. Where <see cref="Place"/> says where it is, what it is in words: the same for all of a kind,
    /// since they are told together.
    /// </summary>
    public required string Description { get; init; }

    /// <summary>Where it is in an object of machine code, which has no lines (<c>memcpy+0x48</c>); null for another.</summary>
    public string? Place { get; init; }

    /// <summary>What there is to say of this one alone, or null.</summary>
    public string? Note { get; init; }
}
