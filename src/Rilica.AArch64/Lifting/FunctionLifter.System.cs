using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>What asks something of the processor or of the system, and does not compute.</summary>
internal sealed partial class FunctionLifter
{
    private void AskTheSystem(A64Instruction instruction)
    {
        switch (instruction.Encoding)
        {
            case A64Encoding.SVC_EX_exception:
                CallSystem();
                break;
            case A64Encoding.HVC_EX_exception or A64Encoding.SMC_EX_exception:
                Missing(instruction);
                break;

            // (the others are for a debugger: the code does not go on after them, and Leave traps)
        }
    }

    /// <summary>
    /// A system call of Linux: the number is in <c>w8</c>, and the result comes in <c>x0</c>. (At the upper half of <c>x8</c>
    /// Linux does not look, nor at the number in the instruction.) It goes the way that those of the C library go, by which it
    /// also runs handlers of signals.
    /// </summary>
    private void CallSystem()
    {
        const int number = 8, arguments = 6;
        var function = _context.SystemCall;
        SetStack();
        Write(0, _build.Call(function, function.FunctionType, [], [_build.ZeroExtend(Read(number, is64Bit: false), IRTypes.I64), .. Enumerable.Range(0, arguments).Select(Read64)]));
    }

    /// <summary>
    /// The hints: a processor may do nothing for any of them, and what has no meaning here does nothing (signed addresses,
    /// marks where a branch may lead). The two by which threads wait for each other the compiler knows.
    /// </summary>
    private void Hint(A64Instruction instruction)
    {
        const uint yield = 1, waitForEvent = 2;
        if (((instruction.CRm << 3) | instruction.op2) is (yield or waitForEvent) and var number)
        {
            _build.Call("llvm.aarch64.hint", IRTypes.Void, InstructionBuilder.Constant(IRTypes.I32, number));
        }
    }

    private void Barrier(A64Instruction instruction)
    {
        string? name = instruction.Encoding switch
        {
            A64Encoding.DMB_BO_barriers => "dmb",
            A64Encoding.DSB_BO_barriers => "dsb",
            A64Encoding.ISB_BI_barriers => "isb",
            _ => null,
        };
        if (instruction.Encoding == A64Encoding.CLREX_BN_barriers)
        {
            ClearReservation();
        }
        else if (name is null)
        {
            Missing(instruction);
        }
        else
        {
            _build.Call($"llvm.aarch64.{name}", IRTypes.Void, InstructionBuilder.Constant(IRTypes.I32, instruction.CRm));
        }
    }

    private const string
        Flags = "S3_3_C4_C2_0", PointControl = "S3_3_C4_C4_0", PointStatus = "S3_3_C4_C4_1", ClockFrequency = "S3_3_C14_C0_0", Clock = "S3_3_C14_C0_2",
        CacheType = "S3_3_C0_C0_1", BlockOfZeros = "S3_3_C0_C0_7", Thread = "S3_3_C13_C0_2", ThreadOfSystem = "S3_3_C13_C0_3", CountersInUse = "S3_3_C9_C14_0";

    private void MoveSystemRegister(A64Instruction instruction)
    {
        string register = A64Processor.RegisterOf(instruction);
        bool isRead = instruction.L != 0;
        switch (register)
        {
            case Flags:
                MoveFlags(instruction);
                break;
            case Clock when isRead:
                Write(instruction.Rt, _build.Call(MachineCodeFunctions.Clock, IRTypes.I64));
                break;
            case ClockFrequency when isRead:
                Write(instruction.Rt, _build.Call(MachineCodeFunctions.ClockFrequency, IRTypes.I64));
                break;

            // The way in which numbers are rounded is always the usual one, for which all bits are zero. Of what happened to a
            // number (it was rounded, a sum was cut to the range of its integers) nothing is noted
            case PointControl or PointStatus when isRead:
                Write(instruction.Rt, InstructionBuilder.Constant(IRTypes.I64, 0));
                break;
            case PointStatus:
                break;
            case PointControl:
                SetPointControl(Read64(instruction.Rt));
                break;

            case Thread when isRead:
                Write(instruction.Rt, _build.NumberOf(_build.Call("llvm.thread.pointer", IRTypes.Pointer)));
                break;
            case Thread:
                Missing("machine code that sets the thread pointer (msr tpidr_el0)");
                break;

            // (Linux has nothing in the one, and says by the other that programs may not count with the processor's counters)
            case ThreadOfSystem or CountersInUse when isRead:
                Write(instruction.Rt, InstructionBuilder.Constant(IRTypes.I64, 0));
                break;
            case CacheType when isRead:
                Write(instruction.Rt, InstructionBuilder.Constant(IRTypes.I64, A64Processor.CacheType));
                break;
            case BlockOfZeros when isRead:
                Write(instruction.Rt, InstructionBuilder.Constant(IRTypes.I64, A64Processor.BlockOfZeros));
                break;

            // The registers by which a processor says what it is and has. A program may not read them, and Linux answers for
            // the processor
            case var _ when isRead && instruction is { o0: 1, op1: 0, CRn: 0, CRm: <= 7 }:
                Write(instruction.Rt, _build.Call(MachineCodeFunctions.Identity, IRTypes.I64, InstructionBuilder.Constant(IRTypes.I32, (instruction.CRm << 3) | instruction.op2)));
                break;

            default:
                // (which register it is makes more of a difference than the instruction)
                Missing($"machine code that is not translated yet: {instruction.Mnemonic} of the register {register}");
                break;
        }
    }

    /// <summary>
    /// Sets how numbers are rounded. It can only be set to what it is: mostly to what was read there before, which the program
    /// may have kept in memory, so whether it is that shows when it runs.
    /// </summary>
    private void SetPointControl(Value value)
    {
        switch (value)
        {
            case ConstantInt { IsZero: true }:
                break;
            case ConstantInt:
                Missing("machine code that changes how numbers of floating point are rounded (msr fpcr)");
                break;
            default:
                _build.Call(MachineCodeFunctions.SetPointControl, IRTypes.Void, value);
                break;
        }
    }

    /// <summary>Operations on the caches, which are for code that a program writes, and the one that makes a block of memory zero.</summary>
    private void OperateSystem(A64Instruction instruction)
    {
        const string zero = "S1_3_C7_C4_1", cleanToCode = "S1_3_C7_C11_1", clean = "S1_3_C7_C10_1", cleanAndDrop = "S1_3_C7_C14_1", dropCode = "S1_3_C7_C5_1";
        string operation = A64Processor.RegisterOf(instruction);
        switch (operation)
        {
            case zero when instruction.Encoding == A64Encoding.SYS_CR_systeminstrs:
            {
                const long size = 4 << A64Processor.BlockOfZeros;
                var start = _build.And(Read64(instruction.Rt), InstructionBuilder.Constant(IRTypes.I64, -size));
                _build.Call(
                    "llvm.memset.p0.i64", IRTypes.Void, _build.PointerTo(start, 0), InstructionBuilder.Constant(IRTypes.I8, 0), InstructionBuilder.Constant(IRTypes.I64, size),
                    InstructionBuilder.Truth(false));
                break;
            }

            case cleanToCode or clean or cleanAndDrop or dropCode when instruction.Encoding == A64Encoding.SYS_CR_systeminstrs:
                break;
            default:
                Missing($"machine code that is not translated yet: {instruction.Mnemonic} of {operation}");
                break;
        }
    }

    private void MoveFlags(A64Instruction instruction)
    {
        const int firstFlag = 31;
        if (instruction.L != 0)
        {
            Value all = InstructionBuilder.Constant(IRTypes.I64, 0);
            for (int i = 0; i < 4; i++)
            {
                var flag = _build.ZeroExtend(_registers.Read(_build.Block, Registers.Negative + i), IRTypes.I64);
                all = _build.Or(all, _build.Shift(Opcode.Shl, flag, firstFlag - i));
            }

            Write(instruction.Rt, all);
        }
        else
        {
            var all = Read64(instruction.Rt);
            Value Flag(int i) => BitIs(all, firstFlag - i, isSet: true);
            SetFlags(new ComputedFlags(), Flag(0), Flag(1), Flag(2), Flag(3));
        }
    }
}
