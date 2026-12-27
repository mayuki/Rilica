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

    private static CipherInstructions[] FindChecks(CodeGraph graph)
    {
        // (from all that there is to less, until nothing changes)
        const CipherInstructions all = CipherInstructions.Aes | CipherInstructions.Sha2;
        var made = graph.Blocks.Select(static block => block.Instructions.Aggregate(CipherInstructions.None, static (sum, instruction) => sum | CiphersOf(instruction))).ToArray();
        var before = new CipherInstructions[made.Length];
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

    /// <summary>Has the program find out whether there is such an instruction, where it has not come by another before.</summary>
    private void CheckFor(A64Instruction instruction)
    {
        var needed = CiphersOf(instruction) & ~_checked;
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
