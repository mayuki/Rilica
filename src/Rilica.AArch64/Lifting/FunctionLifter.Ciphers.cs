using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>The instructions for ciphers that not every processor has.</summary>
[Flags]
internal enum CipherInstructions
{
    None = 0,

    /// <summary>The rounds of AES, and the products of polynomials of 64 bits.</summary>
    Aes = 1,

    /// <summary>The rounds of SHA-1 and of SHA-256.</summary>
    Sha2 = 2,
}

/// <summary>AES, products of polynomials of 64 bits, SHA-1 and SHA-256.</summary>
/// <remarks>
/// Whether the program's processor has them shows when it runs. A library that has nobody to ask runs one and sees whether a
/// signal comes, so where a processor has none they are illegal: such code checks before the first of them.
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>For each block, which of these have been checked on all ways to it.</summary>
    private readonly CipherInstructions[] _checkedBefore;

    /// <summary>Which have been checked where the next instruction is translated.</summary>
    private CipherInstructions _checked;

    private static CipherInstructions CiphersOf(A64Instruction instruction) => instruction.Group switch
    {
        A64Group.cryptoaes => CipherInstructions.Aes,
        A64Group.cryptosha2 or A64Group.cryptosha3 => CipherInstructions.Sha2,
        A64Group.asimddiff when IsLongProduct(instruction) => CipherInstructions.Aes,
        _ => CipherInstructions.None,
    };

    /// <summary>Whether an instruction multiplies polynomials of 64 bits. (Those of 8 bits every processor has.)</summary>
    private static bool IsLongProduct(A64Instruction instruction) => instruction.size == 3 && instruction.Mnemonic == "pmull";

    /// <summary>
    /// Which are checked at the function's start: those that it comes to on every way, before it has done anything that shows. A
    /// loop's round keys are loaded before it, and with the check after them the JIT has them in memory, not in registers, for the call in it.
    /// </summary>
    private static CipherInstructions FindFirst(CodeGraph graph)
    {
        var block = graph.Blocks[0];
        for (int i = 0; i < graph.Blocks.Count; i++)
        {
            foreach (var instruction in block.Instructions)
            {
                if (CiphersOf(instruction) is not CipherInstructions.None and var first)
                {
                    return first;
                }

                if (!OnlyComputes(instruction))
                {
                    return CipherInstructions.None;
                }
            }

            if (block.Followers.ToArray() is not [var next])
            {
                break;
            }

            block = next;
        }

        return CipherInstructions.None;
    }

    /// <summary>Whether an instruction changes no more than registers. (One that loads may find no memory, but the program ends then as well.)</summary>
    private static bool OnlyComputes(A64Instruction instruction) => A64Processor.Has(instruction) && instruction.Group switch
    {
        A64Group.addsub_imm or A64Group.addsub_shift or A64Group.addsub_ext or A64Group.addsub_carry or A64Group.log_imm or A64Group.log_shift or
            A64Group.movewide or A64Group.bitfield or A64Group.extract or A64Group.condsel or A64Group.condcmp_imm or A64Group.condcmp_reg or
            A64Group.dp_1src or A64Group.dp_2src or A64Group.dp_3src or A64Group.pcreladdr or A64Group.loadlit or A64Group.hints or A64Group.branch_imm or
            A64Group.asimdsame or A64Group.asimdmisc or A64Group.asimddiff or A64Group.asimdshf or A64Group.asisdshf or A64Group.asimdext or
            A64Group.asimdperm or A64Group.asimdins or A64Group.asimdimm or A64Group.asimdtbl => instruction.Mnemonic != "bl",
        A64Group.ldst_pos or A64Group.ldst_unscaled or A64Group.ldst_immpre or A64Group.ldst_immpost or A64Group.ldst_regoff or
            A64Group.ldstpair_off or A64Group.ldstpair_pre or A64Group.ldstpair_post or
            A64Group.asisdlse or A64Group.asisdlsep or A64Group.asisdlso or A64Group.asisdlsop => instruction.Mnemonic.StartsWith("ld", StringComparison.Ordinal),
        _ => false,
    };

    /// <param name="first">Which are checked where the function begins.</param>
    private static CipherInstructions[] FindChecks(CodeGraph graph, CipherInstructions first)
    {
        // (from all that there is to less, until nothing changes)
        const CipherInstructions all = CipherInstructions.Aes | CipherInstructions.Sha2;
        var made = graph.Blocks.Select(static block => block.Instructions.Aggregate(CipherInstructions.None, static (sum, instruction) => sum | CiphersOf(instruction))).ToArray();
        var before = new CipherInstructions[made.Length];
        before[0] = first;
        if (Array.TrueForAll(made, static one => one == CipherInstructions.None))
        {
            return before;
        }

        var numbers = graph.Blocks.Select(static (block, i) => (block, i)).ToDictionary(static pair => pair.block, static pair => pair.i);
        Array.Fill(before, all, 1, before.Length - 1);
        for (bool changes = true; changes;)
        {
            changes = false;
            for (int i = 0; i < made.Length; i++)
            {
                foreach (var next in graph.Blocks[i].Followers)
                {
                    ref var known = ref before[numbers[next]];
                    changes |= known != (known &= before[i] | made[i]);
                }
            }
        }

        return before;
    }

    /// <summary>Has the program find out whether there are such instructions, where it has not come by one of them before.</summary>
    private void CheckFor(CipherInstructions instructions)
    {
        var needed = instructions & ~_checked;
        if (needed == CipherInstructions.None)
        {
            return;
        }

        // What handles the signal may use the stack, from where it is known to be used up to
        _checked |= needed;
        Value stack = InstructionBuilder.Constant(IRTypes.I64, 0);
        if (HasStack && _registers.Read(_build.Block, Registers.StackPointer) is var pointer && !ReferenceEquals(pointer, _registers.Read(_build.Block, Registers.StackPosition)))
        {
            stack = pointer;
        }

        var check = _context.CheckOf(needed);
        _callsWithPosition.Add((CallInst)_build.Call(check, check.FunctionType, [], [stack]));
    }

    /// <summary>The instructions for AES and the hashes: each is an intrinsic of LLVM's by its name.</summary>
    private void Encipher(A64Instruction instruction)
    {
        string name = instruction.Mnemonic;
        var bytes = IRTypes.VectorOf(8, 16);
        var words = IRTypes.VectorOf(32, 16);
        switch (name)
        {
            case "aese" or "aesd":
                WriteVector(instruction.Rd, Crypto(bytes, ReadVector(instruction.Rd, bytes), ReadVector(instruction.Rn, bytes)));
                break;

            case "aesmc" or "aesimc":
                WriteVector(instruction.Rd, Crypto(bytes, ReadVector(instruction.Rn, bytes)));
                break;

            case "sha1h":
                WriteVector(instruction.Rd, Crypto(IRTypes.I32, _build.Extract(ReadVector(instruction.Rn, words), 0)));
                break;

            case "sha1c" or "sha1p" or "sha1m":
                WriteVector(
                    instruction.Rd,
                    Crypto(words, ReadVector(instruction.Rd, words), _build.Extract(ReadVector(instruction.Rn, words), 0), ReadVector(instruction.Rm, words)));
                break;

            case "sha1su1" or "sha256su0":
                WriteVector(instruction.Rd, Crypto(words, ReadVector(instruction.Rd, words), ReadVector(instruction.Rn, words)));
                break;

            case "sha1su0" or "sha256su1" or "sha256h" or "sha256h2":
                WriteVector(instruction.Rd, Crypto(words, ReadVector(instruction.Rd, words), ReadVector(instruction.Rn, words), ReadVector(instruction.Rm, words)));
                break;

            default:
                Missing(instruction);
                break;
        }

        Value Crypto(IRType result, params Value[] arguments) => _build.Call($"llvm.aarch64.crypto.{name}", result, arguments);
    }

    /// <summary>The product of two polynomials of 64 bits: of the lower halves of two registers, or of the upper ones.</summary>
    private void MultiplyLong(A64Instruction instruction)
    {
        int half = instruction.Q != 0 ? 1 : 0;
        Value left = _build.Extract(ReadVector(instruction.Rn, IRTypes.Whole), half), right = _build.Extract(ReadVector(instruction.Rm, IRTypes.Whole), half);
        WriteVector(instruction.Rd, _build.Call("llvm.aarch64.neon.pmull64", IRTypes.VectorOf(8, 16), left, right));
    }
}
