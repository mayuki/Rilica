using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Arm = System.Runtime.Intrinsics.Arm;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;

namespace Rilica.Runtime;

/// <content>
/// AArch64's instructions for AES, for the products of GCM and for SHA-1, SHA-256 and SHA-512, by which C has them
/// (<c>arm_neon.h</c>) and what was machine code. Where the processor has none, <see cref="SoftCiphers"/> does the same.
/// </content>
public static unsafe partial class Ops
{
    // ---- AES. Arm64 adds the key first and x64 last: with zero for that one, an instruction of x64's is a round without its key ----

    /// <summary><c>aese</c>: the key is added, and the last round of a cipher is done without its key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesEncryptLast(Vector128<byte> state, Vector128<byte> key) =>
        X86Aes.IsSupported ? X86Aes.EncryptLast(state ^ key, Vector128<byte>.Zero) : EncryptLastInSteps(state, key);

    /// <summary><c>aese</c> and <c>aesmc</c>: any other round.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesEncrypt(Vector128<byte> state, Vector128<byte> key) =>
        X86Aes.IsSupported ? X86Aes.Encrypt(state ^ key, Vector128<byte>.Zero) : EncryptInSteps(state, key);

    /// <summary><c>aesd</c>: the key is added, and the last round of the way back is done without its key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesDecryptLast(Vector128<byte> state, Vector128<byte> key) =>
        X86Aes.IsSupported ? X86Aes.DecryptLast(state ^ key, Vector128<byte>.Zero) : DecryptLastInSteps(state, key);

    /// <summary><c>aesd</c> and <c>aesimc</c>: any other round of the way back.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesDecrypt(Vector128<byte> state, Vector128<byte> key) =>
        X86Aes.IsSupported ? X86Aes.Decrypt(state ^ key, Vector128<byte>.Zero) : DecryptInSteps(state, key);

    // Without an instruction of x64's. Native AOT asks at each round whether the processor has one, unless it is told what
    // processor the program is for. So this asks for nothing again and is one call, and leaves the state in its register on
    // the way with the instruction. Arm64 returns a vector in a register. x64 returns it in memory, and what is given an
    // address stays there on both ways: that is a variable that nothing else uses, and that is not cleared before.
    // (Both compute the same: with all of x64's instructions turned off it is the other one there.)

    private static bool ReturnsVectorsInMemory => X86Base.IsSupported;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    private static Vector128<byte> EncryptLastInSteps(Vector128<byte> state, Vector128<byte> key)
    {
        if (Arm.Aes.IsSupported)
        {
            return Arm.Aes.Encrypt(state, key);
        }

        if (!ReturnsVectorsInMemory)
        {
            return SoftCiphers.SubstituteAndShift(state ^ key);
        }

        var changed = state ^ key;
        SoftCiphers.SubstituteAndShift(ref changed);
        return changed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    private static Vector128<byte> EncryptInSteps(Vector128<byte> state, Vector128<byte> key)
    {
        if (Arm.Aes.IsSupported)
        {
            return Arm.Aes.MixColumns(Arm.Aes.Encrypt(state, key));
        }

        if (!ReturnsVectorsInMemory)
        {
            return SoftCiphers.Round(state ^ key);
        }

        var changed = state ^ key;
        SoftCiphers.Round(ref changed);
        return changed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    private static Vector128<byte> DecryptLastInSteps(Vector128<byte> state, Vector128<byte> key)
    {
        if (Arm.Aes.IsSupported)
        {
            return Arm.Aes.Decrypt(state, key);
        }

        if (!ReturnsVectorsInMemory)
        {
            return SoftCiphers.SubstituteAndShiftBack(state ^ key);
        }

        var changed = state ^ key;
        SoftCiphers.SubstituteAndShiftBack(ref changed);
        return changed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    private static Vector128<byte> DecryptInSteps(Vector128<byte> state, Vector128<byte> key)
    {
        if (Arm.Aes.IsSupported)
        {
            return Arm.Aes.InverseMixColumns(Arm.Aes.Decrypt(state, key));
        }

        if (!ReturnsVectorsInMemory)
        {
            return SoftCiphers.RoundBack(state ^ key);
        }

        var changed = state ^ key;
        SoftCiphers.RoundBack(ref changed);
        return changed;
    }

    // ---- Rounds one after the other, by which x64 needs no zero and no more than one instruction for each: the key that one adds
    // is that of the next. What goes from one to the next is the state with that key where x64 does them, and else the state. ----

    /// <summary>What the first round of several takes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesKeyed(Vector128<byte> state, Vector128<byte> key) => X86Aes.IsSupported ? state ^ key : state;

    /// <summary>A round, and the key of the next one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesEncryptKeyedToNext(Vector128<byte> keyed, Vector128<byte> key, Vector128<byte> next) =>
        X86Aes.IsSupported ? X86Aes.Encrypt(keyed, next) : EncryptInSteps(keyed, key);

    /// <summary>A round with nothing behind it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesEncryptKeyed(Vector128<byte> keyed, Vector128<byte> key) =>
        X86Aes.IsSupported ? X86Aes.Encrypt(keyed, Vector128<byte>.Zero) : EncryptInSteps(keyed, key);

    /// <summary>A round whose result something is added to.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesEncryptKeyedAndAdd(Vector128<byte> keyed, Vector128<byte> key, Vector128<byte> added) =>
        X86Aes.IsSupported ? X86Aes.Encrypt(keyed, added) : EncryptInSteps(keyed, key) ^ added;

    /// <summary>The last round without its key, and nothing behind it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesEncryptLastKeyed(Vector128<byte> keyed, Vector128<byte> key) =>
        X86Aes.IsSupported ? X86Aes.EncryptLast(keyed, Vector128<byte>.Zero) : EncryptLastInSteps(keyed, key);

    /// <summary>The last round without its key, and what is added to its result: that key, or anything else.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesEncryptLastKeyedAndAdd(Vector128<byte> keyed, Vector128<byte> key, Vector128<byte> added) =>
        X86Aes.IsSupported ? X86Aes.EncryptLast(keyed, added) : EncryptLastInSteps(keyed, key) ^ added;

    /// <summary>A round of the way back, and the key of the next one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesDecryptKeyedToNext(Vector128<byte> keyed, Vector128<byte> key, Vector128<byte> next) =>
        X86Aes.IsSupported ? X86Aes.Decrypt(keyed, next) : DecryptInSteps(keyed, key);

    /// <summary>A round of the way back with nothing behind it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesDecryptKeyed(Vector128<byte> keyed, Vector128<byte> key) =>
        X86Aes.IsSupported ? X86Aes.Decrypt(keyed, Vector128<byte>.Zero) : DecryptInSteps(keyed, key);

    /// <summary>A round of the way back whose result something is added to.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesDecryptKeyedAndAdd(Vector128<byte> keyed, Vector128<byte> key, Vector128<byte> added) =>
        X86Aes.IsSupported ? X86Aes.Decrypt(keyed, added) : DecryptInSteps(keyed, key) ^ added;

    /// <summary>The last round of the way back without its key, and nothing behind it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesDecryptLastKeyed(Vector128<byte> keyed, Vector128<byte> key) =>
        X86Aes.IsSupported ? X86Aes.DecryptLast(keyed, Vector128<byte>.Zero) : DecryptLastInSteps(keyed, key);

    /// <summary>The last round of the way back without its key, and what is added to its result: that key, or anything else.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesDecryptLastKeyedAndAdd(Vector128<byte> keyed, Vector128<byte> key, Vector128<byte> added) =>
        X86Aes.IsSupported ? X86Aes.DecryptLast(keyed, added) : DecryptLastInSteps(keyed, key) ^ added;

    /// <summary><c>aesmc</c>. (x64 has it only as a part of a round, whose other steps are undone before.)</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesMixColumns(Vector128<byte> state) =>
        X86Aes.IsSupported ? X86Aes.Encrypt(X86Aes.DecryptLast(state, Vector128<byte>.Zero), Vector128<byte>.Zero)
        : Arm.Aes.IsSupported ? Arm.Aes.MixColumns(state)
        : SoftCiphers.MixColumns(state);

    /// <summary><c>aesimc</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AesMixColumnsBack(Vector128<byte> state) =>
        X86Aes.IsSupported ? X86Aes.InverseMixColumns(state)
        : Arm.Aes.IsSupported ? Arm.Aes.InverseMixColumns(state)
        : SoftCiphers.MixColumnsBack(state);

    // ---- Products of polynomials of 64 bits, by which halves of the vectors they are of ----

    /// <summary><c>pmull</c>: of both lower halves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> MultiplyWithoutCarry(Vector128<ulong> left, Vector128<ulong> right) =>
        Pclmulqdq.IsSupported ? Pclmulqdq.CarrylessMultiply(left, right, 0x00)
        : Arm.Aes.IsSupported ? Arm.Aes.PolynomialMultiplyWideningLower(left.GetLower(), right.GetLower())
        : ProductInSteps(left.GetElement(0), right.GetElement(0));

    /// <summary><c>pmull2</c>: of both upper halves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> MultiplyWithoutCarryUpper(Vector128<ulong> left, Vector128<ulong> right) =>
        Pclmulqdq.IsSupported ? Pclmulqdq.CarrylessMultiply(left, right, 0x11)
        : Arm.Aes.IsSupported ? Arm.Aes.PolynomialMultiplyWideningUpper(left, right)
        : ProductInSteps(left.GetElement(1), right.GetElement(1));

    /// <summary>Of a lower half and an upper one, for which x64 needs no other instruction.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> MultiplyWithoutCarryLowerUpper(Vector128<ulong> left, Vector128<ulong> right) =>
        Pclmulqdq.IsSupported ? Pclmulqdq.CarrylessMultiply(left, right, 0x10)
        : Arm.Aes.IsSupported ? Arm.Aes.PolynomialMultiplyWideningLower(left.GetLower(), right.GetUpper())
        : ProductInSteps(left.GetElement(0), right.GetElement(1));

    /// <summary>One without an instruction, as a round of AES is done without one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    private static Vector128<ulong> ProductInSteps(ulong left, ulong right)
    {
        if (!ReturnsVectorsInMemory)
        {
            return SoftCiphers.MultiplyWithoutCarry(left, right);
        }

        SoftCiphers.MultiplyWithoutCarry(left, right, out var product);
        return product;
    }

    // ---- SHA-1 and SHA-256, for which .NET has no method on x64 ----

    /// <summary>
    /// <c>sha1c</c>: four rounds with "choose". The words have the constant of the rounds in them, and e is the first element
    /// of its vector.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha1Choose(Vector128<uint> abcd, Vector128<uint> e, Vector128<uint> words) =>
        Arm.Sha1.IsSupported ? Arm.Sha1.HashUpdateChoose(abcd, e.GetLower(), words)
        : SoftCiphers.Sha1Rounds(abcd, e.ToScalar(), words, SoftCiphers.Mixing.Choose);

    /// <summary><c>sha1p</c>: the same with "parity".</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha1Parity(Vector128<uint> abcd, Vector128<uint> e, Vector128<uint> words) =>
        Arm.Sha1.IsSupported ? Arm.Sha1.HashUpdateParity(abcd, e.GetLower(), words)
        : SoftCiphers.Sha1Rounds(abcd, e.ToScalar(), words, SoftCiphers.Mixing.Parity);

    /// <summary><c>sha1m</c>: the same with "majority".</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha1Majority(Vector128<uint> abcd, Vector128<uint> e, Vector128<uint> words) =>
        Arm.Sha1.IsSupported ? Arm.Sha1.HashUpdateMajority(abcd, e.GetLower(), words)
        : SoftCiphers.Sha1Rounds(abcd, e.ToScalar(), words, SoftCiphers.Mixing.Majority);

    /// <summary><c>sha1h</c>: what the e after the next four rounds is made of the a before them. Only the first element counts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha1Rotate(Vector128<uint> a) =>
        Arm.Sha1.IsSupported ? Arm.Sha1.FixedRotate(a.GetLower()).ToVector128Unsafe() : (a << 30) | (a >>> 2);

    /// <summary><c>sha1su0</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha1Schedule0(Vector128<uint> first, Vector128<uint> second, Vector128<uint> third) =>
        Arm.Sha1.IsSupported ? Arm.Sha1.ScheduleUpdate0(first, second, third) : SoftCiphers.Sha1Schedule0(first, second, third);

    /// <summary><c>sha1su1</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha1Schedule1(Vector128<uint> half, Vector128<uint> fourth) =>
        Arm.Sha1.IsSupported ? Arm.Sha1.ScheduleUpdate1(half, fourth) : SoftCiphers.Sha1Schedule1(half, fourth);

    /// <summary><c>sha256h</c>: a to d after four rounds. The words have the constants of the rounds in them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha256Rounds(Vector128<uint> abcd, Vector128<uint> efgh, Vector128<uint> words) =>
        Arm.Sha256.IsSupported ? Arm.Sha256.HashUpdate1(abcd, efgh, words) : SoftCiphers.Sha256Rounds(abcd, efgh, words).Abcd;

    /// <summary><c>sha256h2</c>: e to h after them, of what all were before.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha256RoundsUpper(Vector128<uint> efgh, Vector128<uint> abcd, Vector128<uint> words) =>
        Arm.Sha256.IsSupported ? Arm.Sha256.HashUpdate2(efgh, abcd, words) : SoftCiphers.Sha256Rounds(abcd, efgh, words).Efgh;

    /// <summary><c>sha256su0</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha256Schedule0(Vector128<uint> first, Vector128<uint> second) =>
        Arm.Sha256.IsSupported ? Arm.Sha256.ScheduleUpdate0(first, second) : SoftCiphers.Sha256Schedule0(first, second);

    /// <summary><c>sha256su1</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Sha256Schedule1(Vector128<uint> half, Vector128<uint> third, Vector128<uint> fourth) =>
        Arm.Sha256.IsSupported ? Arm.Sha256.ScheduleUpdate1(half, third, fourth) : SoftCiphers.Sha256Schedule1(half, third, fourth);

    // ---- SHA-512, for which .NET has no method on any processor. MachineCpu says that there is none, so that programs which ask
    // take their own way, and this is for those that do not ----

    /// <summary>
    /// <c>sha512h</c>: what two rounds add to d and c. The words have the constants of the rounds and h and g in them, and the
    /// first round's is the upper element of both.
    /// </summary>
    public static Vector128<ulong> Sha512Sums(Vector128<ulong> words, Vector128<ulong> fg, Vector128<ulong> de) => SoftCiphers.Sha512Sums(words, fg, de);

    /// <summary><c>sha512h2</c>: a and b after them, of those sums and of what was before.</summary>
    public static Vector128<ulong> Sha512Rounds(Vector128<ulong> sums, Vector128<ulong> cd, Vector128<ulong> ab) => SoftCiphers.Sha512Rounds(sums, cd, ab);

    /// <summary><c>sha512su0</c>.</summary>
    public static Vector128<ulong> Sha512Schedule0(Vector128<ulong> first, Vector128<ulong> second) => SoftCiphers.Sha512Schedule0(first, second);

    /// <summary><c>sha512su1</c>.</summary>
    public static Vector128<ulong> Sha512Schedule1(Vector128<ulong> half, Vector128<ulong> last, Vector128<ulong> between) =>
        SoftCiphers.Sha512Schedule1(half, last, between);
}
