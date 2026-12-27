using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>What asks something of the processor or of the system, and does not compute.</summary>
internal sealed partial class FunctionLifter
{
    private void AskTheSystem(A64Instruction instruction)
    {
        if (instruction.Encoding is A64Encoding.SVC_EX_exception or A64Encoding.HVC_EX_exception or A64Encoding.SMC_EX_exception)
        {
            Missing(instruction);
        }

        // (the others are for a debugger: the code does not go on after them, and Leave traps)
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
        if (name is null)
        {
            Missing(instruction);
        }
        else
        {
            _build.Call($"llvm.aarch64.{name}", IRTypes.Void, InstructionBuilder.Constant(IRTypes.I32, instruction.CRm));
        }
    }

    private void MoveSystemRegister(A64Instruction instruction)
    {
        const string flags = "S3_3_C4_C2_0";
        const int firstFlag = 31;
        string register = $"S{2 + instruction.o0}_{instruction.op1}_C{instruction.CRn}_C{instruction.CRm}_{instruction.op2}";
        bool isRead = instruction.L != 0;
        if (register != flags)
        {
            // (which register it is makes more of a difference than the instruction)
            Missing($"machine code that is not translated yet: {instruction.Mnemonic} of the register {register}");
            return;
        }

        if (isRead)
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
