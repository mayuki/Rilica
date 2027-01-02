using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using Mixing = Rilica.Runtime.SoftCiphers.Mixing;

namespace Rilica.Runtime.Tests;

/// <summary>
/// The instructions of AArch64 for ciphers, put together to whole ones and compared with .NET's: by the processor's own
/// instructions, where it has some, and step by step.
/// </summary>
public class CipherTests
{
    /// <summary>The steps of AES: a last round, any other, both back, and the mixing of the columns back.</summary>
    private sealed record AesSteps(
        Func<Vector128<byte>, Vector128<byte>, Vector128<byte>> EncryptLast,
        Func<Vector128<byte>, Vector128<byte>, Vector128<byte>> Encrypt,
        Func<Vector128<byte>, Vector128<byte>, Vector128<byte>> DecryptLast,
        Func<Vector128<byte>, Vector128<byte>, Vector128<byte>> Decrypt,
        Func<Vector128<byte>, Vector128<byte>> MixBack);

    private static readonly Dictionary<string, AesSteps> s_aes = new()
    {
        ["pairs"] = new(Ops.AesEncryptLast, Ops.AesEncrypt, Ops.AesDecryptLast, Ops.AesDecrypt, Ops.AesMixColumnsBack),
        ["one by one"] = new(
            Ops.AesEncryptLast,
            static (state, key) => Ops.AesMixColumns(Ops.AesEncryptLast(state, key)),
            Ops.AesDecryptLast,
            static (state, key) => Ops.AesMixColumnsBack(Ops.AesDecryptLast(state, key)),
            Ops.AesMixColumnsBack),
        ["soft"] = new(
            static (state, key) => SoftCiphers.SubstituteAndShift(state ^ key),
            static (state, key) => SoftCiphers.MixColumns(SoftCiphers.SubstituteAndShift(state ^ key)),
            static (state, key) => SoftCiphers.SubstituteAndShiftBack(state ^ key),
            static (state, key) => SoftCiphers.MixColumnsBack(SoftCiphers.SubstituteAndShiftBack(state ^ key)),
            SoftCiphers.MixColumnsBack),
        ["soft, whole rounds"] = new(
            static (state, key) => SoftCiphers.SubstituteAndShift(state ^ key),
            static (state, key) => SoftCiphers.Round(state ^ key),
            static (state, key) => SoftCiphers.SubstituteAndShiftBack(state ^ key),
            static (state, key) => SoftCiphers.RoundBack(state ^ key),
            SoftCiphers.MixColumnsBack),
        ["soft, in place"] = new(
            static (state, key) => InPlace(SoftCiphers.SubstituteAndShift, state ^ key),
            static (state, key) => InPlace(SoftCiphers.Round, state ^ key),
            static (state, key) => InPlace(SoftCiphers.SubstituteAndShiftBack, state ^ key),
            static (state, key) => InPlace(SoftCiphers.RoundBack, state ^ key),
            SoftCiphers.MixColumnsBack),
    };

    private delegate void Change(ref Vector128<byte> state);

    private static Vector128<byte> InPlace(Change change, Vector128<byte> state)
    {
        change(ref state);
        return state;
    }

    [Theory]
    [InlineData("pairs", 16)]
    [InlineData("pairs", 32)]
    [InlineData("one by one", 16)]
    [InlineData("one by one", 32)]
    [InlineData("soft", 16)]
    [InlineData("soft", 32)]
    [InlineData("soft, whole rounds", 16)]
    [InlineData("soft, whole rounds", 32)]
    [InlineData("soft, in place", 16)]
    [InlineData("soft, in place", 32)]
    public void TheRoundsOfAesAreTheCipher(string name, int sizeOfKey)
    {
        var steps = s_aes[name];
        var random = new Random(1);
        for (int i = 0; i < 50; i++)
        {
            byte[] key = new byte[sizeOfKey], block = new byte[16];
            random.NextBytes(key);
            random.NextBytes(block);
            using var aes = Aes.Create();
            aes.Key = key;
            var keys = Expand(key);

            var state = Vector128.Create(block);
            foreach (var one in keys[..^2])
            {
                state = steps.Encrypt(state, one);
            }

            state = steps.EncryptLast(state, keys[^2]) ^ keys[^1];
            byte[] expected = aes.EncryptEcb(block, PaddingMode.None);
            Assert.Equal(Vector128.Create(expected), state);

            // (back with the keys in the other order, those between the first and the last with their columns mixed back)
            state = steps.Decrypt(state, keys[^1]);
            foreach (var one in keys[2..^1].Reverse())
            {
                state = steps.Decrypt(state, steps.MixBack(one));
            }

            state = steps.DecryptLast(state, steps.MixBack(keys[1])) ^ keys[0];
            Assert.Equal(Vector128.Create(block), state);
        }

        // The key of each round. The table of the cipher is what a round without a key does to four equal columns
        Vector128<byte>[] Expand(byte[] key)
        {
            int count = key.Length / 4, all = 4 * (count + 7);
            uint[] words = [.. MemoryMarshal.Cast<byte, uint>(key), .. new uint[all - count]];
            uint constant = 1;
            for (int i = count; i < all; i++)
            {
                uint word = words[i - 1];
                if (i % count == 0)
                {
                    word = uint.RotateRight(Substitute(word), 8) ^ constant;
                    constant = (constant << 1) ^ (constant >= 0x80 ? 0x11Bu : 0);
                }
                else if (count > 6 && i % count == 4)
                {
                    word = Substitute(word);
                }

                words[i] = words[i - count] ^ word;
            }

            return MemoryMarshal.Cast<uint, Vector128<byte>>(words).ToArray();
        }

        uint Substitute(uint word) => steps.EncryptLast(Vector128.Create(word).AsByte(), Vector128<byte>.Zero).AsUInt32().ToScalar();
    }

    /// <summary>Rounds that hand the state on with the key of the next one, or without: the same as each by itself, whatever comes last.</summary>
    [Fact]
    public void RoundsOneAfterTheOtherAreEachByItself()
    {
        var random = new Random(3);
        for (int i = 0; i < 50; i++)
        {
            var values = new Vector128<byte>[5];
            random.NextBytes(MemoryMarshal.AsBytes(values.AsSpan()));
            var (state, first, second, third, added) = (values[0], values[1], values[2], values[3], values[4]);

            var keyed = Ops.AesEncryptKeyedToNext(Ops.AesEncryptKeyedToNext(Ops.AesKeyed(state, first), first, second), second, third);
            var expected = Ops.AesEncrypt(Ops.AesEncrypt(state, first), second);
            Assert.Equal(Ops.AesEncrypt(expected, third), Ops.AesEncryptKeyed(keyed, third));
            Assert.Equal(Ops.AesEncrypt(expected, third) ^ added, Ops.AesEncryptKeyedAndAdd(keyed, third, added));
            Assert.Equal(Ops.AesEncryptLast(expected, third), Ops.AesEncryptLastKeyed(keyed, third));
            Assert.Equal(Ops.AesEncryptLast(expected, third) ^ added, Ops.AesEncryptLastKeyedAndAdd(keyed, third, added));

            keyed = Ops.AesDecryptKeyedToNext(Ops.AesDecryptKeyedToNext(Ops.AesKeyed(state, first), first, second), second, third);
            expected = Ops.AesDecrypt(Ops.AesDecrypt(state, first), second);
            Assert.Equal(Ops.AesDecrypt(expected, third), Ops.AesDecryptKeyed(keyed, third));
            Assert.Equal(Ops.AesDecrypt(expected, third) ^ added, Ops.AesDecryptKeyedAndAdd(keyed, third, added));
            Assert.Equal(Ops.AesDecryptLast(expected, third), Ops.AesDecryptLastKeyed(keyed, third));
            Assert.Equal(Ops.AesDecryptLast(expected, third) ^ added, Ops.AesDecryptLastKeyedAndAdd(keyed, third, added));
        }
    }

    [Fact]
    public void AProductWithoutCarryIsASumOfShiftedNumbers()
    {
        var random = new Random(2);
        ulong[] edges = [0, 1, 2, 3, 1UL << 63, ulong.MaxValue, 0x8000000000000001];
        for (int i = 0; i < 300; i++)
        {
            var left = Vector128.Create(Next(i), Next(i / 7));
            var right = Vector128.Create(Next(i / 7), Next(i));
            Assert.Equal(Product(left[0], right[0]), Ops.MultiplyWithoutCarry(left, right));
            Assert.Equal(Product(left[1], right[1]), Ops.MultiplyWithoutCarryUpper(left, right));
            Assert.Equal(Product(left[0], right[1]), Ops.MultiplyWithoutCarryLowerUpper(left, right));
            Assert.Equal(Product(left[0], right[1]), SoftCiphers.MultiplyWithoutCarry(left[0], right[1]));
            SoftCiphers.MultiplyWithoutCarry(left[1], right[0], out var product);
            Assert.Equal(Product(left[1], right[0]), product);
        }

        ulong Next(int i) => i < 49 ? edges[i % edges.Length] : (ulong)random.NextInt64(long.MinValue, long.MaxValue);

        static Vector128<ulong> Product(ulong left, ulong right)
        {
            var sum = UInt128.Zero;
            for (int bit = 0; bit < 64; bit++)
            {
                sum ^= ((right >> bit) & 1) != 0 ? (UInt128)left << bit : 0;
            }

            return Vector128.Create((ulong)sum, (ulong)(sum >> 64));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheRoundsOfSha1AreTheHash(bool isSoft)
    {
        uint[] constants = [0x5A827999, 0x6ED9EBA1, 0x8F1BBCDC, 0xCA62C1D6];
        Mixing[] mixings = [Mixing.Choose, Mixing.Parity, Mixing.Majority, Mixing.Parity];
        foreach (byte[] message in Messages())
        {
            var abcd = Vector128.Create(0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476);
            uint e = 0xC3D2E1F0;
            foreach (var block in Blocks(message))
            {
                var (before, last) = (abcd, e);
                for (int i = 0; i < 20; i++)
                {
                    if (i >= 4)
                    {
                        var half = isSoft ? SoftCiphers.Sha1Schedule0(block[i - 4], block[i - 3], block[i - 2]) : Ops.Sha1Schedule0(block[i - 4], block[i - 3], block[i - 2]);
                        block.Add(isSoft ? SoftCiphers.Sha1Schedule1(half, block[i - 1]) : Ops.Sha1Schedule1(half, block[i - 1]));
                    }

                    var words = block[i] + Vector128.Create(constants[i / 5]);
                    uint next = isSoft ? uint.RotateLeft(abcd[0], 30) : Ops.Sha1Rotate(abcd)[0];
                    abcd = (isSoft, mixings[i / 5]) switch
                    {
                        (true, var mixing) => SoftCiphers.Sha1Rounds(abcd, e, words, mixing),
                        (_, Mixing.Choose) => Ops.Sha1Choose(abcd, Vector128.CreateScalar(e), words),
                        (_, Mixing.Parity) => Ops.Sha1Parity(abcd, Vector128.CreateScalar(e), words),
                        _ => Ops.Sha1Majority(abcd, Vector128.CreateScalar(e), words),
                    };
                    e = next;
                }

                (abcd, e) = (abcd + before, e + last);
            }

            Assert.Equal(Convert.ToHexString(SHA1.HashData(message)), Text(abcd) + e.ToString("X8"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheRoundsOfSha256AreTheHash(bool isSoft)
    {
        // (the first 32 bits behind the point of the roots of the first primes: the square ones are where the hash begins)
        uint[] constants = [.. Primes(64).Select(static n => (uint)Root(n, 3, 32))], start = [.. Primes(8).Select(static n => (uint)Root(n, 2, 32))];
        foreach (byte[] message in Messages())
        {
            Vector128<uint> abcd = Vector128.Create(start), efgh = Vector128.Create(start, 4);
            foreach (var block in Blocks(message))
            {
                var before = (abcd, efgh);
                for (int i = 0; i < 16; i++)
                {
                    if (i >= 4)
                    {
                        var half = isSoft ? SoftCiphers.Sha256Schedule0(block[i - 4], block[i - 3]) : Ops.Sha256Schedule0(block[i - 4], block[i - 3]);
                        block.Add(isSoft ? SoftCiphers.Sha256Schedule1(half, block[i - 2], block[i - 1]) : Ops.Sha256Schedule1(half, block[i - 2], block[i - 1]));
                    }

                    var words = block[i] + Vector128.Create(constants, 4 * i);
                    (abcd, efgh) = isSoft ? SoftCiphers.Sha256Rounds(abcd, efgh, words) : (Ops.Sha256Rounds(abcd, efgh, words), Ops.Sha256RoundsUpper(efgh, abcd, words));
                }

                (abcd, efgh) = (abcd + before.abcd, efgh + before.efgh);
            }

            Assert.Equal(Convert.ToHexString(SHA256.HashData(message)), Text(abcd) + Text(efgh));
        }
    }

    [Fact]
    public void TheRoundsOfSha512AreTheHash()
    {
        // (as for SHA-256, with 64 bits)
        ulong[] constants = [.. Primes(80).Select(static n => Root(n, 3, 64))], start = [.. Primes(8).Select(static n => Root(n, 2, 64))];
        foreach (byte[] message in Messages())
        {
            Vector128<ulong> ab = Vector128.Create(start), cd = Vector128.Create(start, 2), ef = Vector128.Create(start, 4), gh = Vector128.Create(start, 6);
            foreach (var block in LongBlocks(message))
            {
                var before = (ab, cd, ef, gh);
                for (int i = 0; i < 40; i++)
                {
                    if (i >= 8)
                    {
                        block.Add(Ops.Sha512Schedule1(Ops.Sha512Schedule0(block[i - 8], block[i - 7]), block[i - 1], Across(block[i - 4], block[i - 3])));
                    }

                    var words = block[i] + Vector128.Create(constants, 2 * i);
                    var sums = Ops.Sha512Sums(Across(words, words) + gh, Across(ef, gh), Across(cd, ef));
                    (ab, cd, ef, gh) = (Ops.Sha512Rounds(sums, cd, ab), ab, cd + sums, ef);
                }

                (ab, cd, ef, gh) = (ab + before.ab, cd + before.cd, ef + before.ef, gh + before.gh);
            }

            Assert.Equal(Convert.ToHexString(SHA512.HashData(message)), string.Concat(new[] { ab, cd, ef, gh }.Select(static two => $"{two[0]:X16}{two[1]:X16}")));
        }

        // The upper element of one and the lower one of the next
        static Vector128<ulong> Across(Vector128<ulong> first, Vector128<ulong> second) => Vector128.Create(first.GetUpper(), second.GetLower());
    }

    private static IEnumerable<uint> Primes(int count) =>
        Enumerable.Range(2, 410).Where(static n => !Enumerable.Range(2, n - 2).Any(d => n % d == 0)).Take(count).Select(static n => (uint)n);

    /// <summary>The first bits behind the point of a root.</summary>
    private static ulong Root(uint of, int degree, int bits)
    {
        // (the largest whole number whose power is no more than this one times 2^(bits * degree))
        var whole = new System.Numerics.BigInteger(of) << (bits * degree);
        var root = UInt128.Zero;
        for (int bit = bits + 8; bit >= 0; bit--)
        {
            var more = root | (UInt128.One << bit);
            root = System.Numerics.BigInteger.Pow(more, degree) <= whole ? more : root;
        }

        return (ulong)(root & ((UInt128.One << bits) - 1));
    }

    private static IEnumerable<byte[]> Messages()
    {
        var random = new Random(3);
        return new[] { 0, 1, 55, 56, 64, 111, 112, 119, 128, 1000 }.Select(length =>
        {
            byte[] message = new byte[length];
            random.NextBytes(message);
            return message;
        });
    }

    /// <summary>The words of a message, sixteen to a block, with what both hashes put behind it.</summary>
    private static IEnumerable<List<Vector128<uint>>> Blocks(byte[] message)
    {
        byte[] all = [.. message, 0x80, .. new byte[(119 - (message.Length % 64)) % 64], .. new byte[8]];
        BinaryPrimitives.WriteInt64BigEndian(all.AsSpan(all.Length - 8), 8L * message.Length);
        uint[] words = [.. MemoryMarshal.Cast<byte, uint>(all)];
        BinaryPrimitives.ReverseEndianness(words, words);
        return words.Chunk(16).Select(static block => new List<Vector128<uint>>(Enumerable.Range(0, 4).Select(i => Vector128.Create(block, 4 * i))));
    }

    /// <summary>The same for SHA-512, whose words and whose length are twice as long.</summary>
    private static IEnumerable<List<Vector128<ulong>>> LongBlocks(byte[] message)
    {
        byte[] all = [.. message, 0x80, .. new byte[(239 - (message.Length % 128)) % 128], .. new byte[16]];
        BinaryPrimitives.WriteInt64BigEndian(all.AsSpan(all.Length - 8), 8L * message.Length);
        ulong[] words = [.. MemoryMarshal.Cast<byte, ulong>(all)];
        BinaryPrimitives.ReverseEndianness(words, words);
        return words.Chunk(16).Select(static block => new List<Vector128<ulong>>(Enumerable.Range(0, 8).Select(i => Vector128.Create(block, 2 * i))));
    }

    private static string Text(Vector128<uint> words) => $"{words[0]:X8}{words[1]:X8}{words[2]:X8}{words[3]:X8}";
}
