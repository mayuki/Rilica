using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// AArch64's instructions for ciphers as the intrinsics of <c>arm_neon.h</c> (<c>Programs/AArch64/ciphers.c</c>). What each
/// does by itself is tested with the runtime, whose methods they become.
/// </summary>
public class CipherTests
{
    private static CompiledProgram Build(string level, AddressModel addresses, string? source = null) => CompiledProgram.Build(
        source ?? File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Programs", "AArch64", "ciphers.c")),
        new CompiledProgram.Options
        {
            Triple = Clang.TripleAArch64,
            ClangOptions = [level, "-march=armv8-a+crypto", "-nostdlibinc", "-ffreestanding"],
            Link = options => options.AddressModel = addresses,
        });

    [Theory]
    [InlineData("-O0", AddressModel.Host)]
    [InlineData("-O2", AddressModel.Host)]
    [InlineData("-O2", AddressModel.Isolated)]
    public void CiphersAndHashesOfCAreThoseOfDotNet(string level, AddressModel addresses)
    {
        using var program = Build(level, addresses);
        var random = new Random(4);
        byte[] key = new byte[32], block = new byte[16];
        random.NextBytes(key);
        random.NextBytes(block);
        foreach (int size in (ReadOnlySpan<int>)[16, 32])
        {
            using var aes = Aes.Create();
            aes.Key = key[..size];
            byte[] encrypted = aes.EncryptEcb(block, PaddingMode.None);
            Assert.Equal(encrypted, Change(program, "encrypt", block, key, size));
            Assert.Equal(block, Change(program, "decrypt", encrypted, key, size));
        }

        Assert.Equal(block, Change(program, "mix_back", Change(program, "mix", block)));

        ulong[] left = [0x8000000000000001, 0xFEDCBA9876543210], right = [ulong.MaxValue, 0x0123456789ABCDEF];
        ulong[] products = Numbers<ulong>(Change(program, "products", new byte[112], Bytes(left), Bytes(right)));
        ulong[] upper = Product(left[1], right[1]);
        Assert.Equal(
            [.. Product(left[0], right[0]), .. Product(left[0], right[1]), .. Product(left[1], right[0]), .. upper,
                .. Product(left[0] + 1, right[1]), .. Product(left[1], 0xC200000000000000), .. Product(upper[1], upper[0])],
            products);

        byte[] message = new byte[1000];
        random.NextBytes(message);
        byte[] padded = [.. message, 0x80, .. new byte[(119 - (message.Length % 64)) % 64], .. new byte[8]];
        BinaryPrimitives.WriteInt64BigEndian(padded.AsSpan(padded.Length - 8), 8L * message.Length);

        uint[] first = [0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0];
        Assert.Equal(SHA1.HashData(message), InOrder(Change(program, "sha1", Bytes(first), padded, (long)(padded.Length / 64))));

        // (the first 32 bits behind the point of the roots of the first primes)
        int[] primes = [.. Enumerable.Range(2, 400).Where(static n => !Enumerable.Range(2, n - 2).Any(d => n % d == 0)).Take(64)];
        uint[] start = [.. primes.Take(8).Select(static n => Root(n, 2))], constants = [.. primes.Select(static n => Root(n, 3))];
        Assert.Equal(SHA256.HashData(message), InOrder(Change(program, "sha256", Bytes(start), padded, (long)(padded.Length / 64), Bytes(constants))));
    }

    /// <summary>The instructions for SHA-3, each for all kinds of elements that it has, and SHA-3 of them.</summary>
    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void InstructionsForSha3AreWhatArmSays(string level)
    {
        string EachOf(string kinds, Func<string, string> code) => string.Concat(kinds.Split(' ').Select(code));
        using var program = Build(
            level,
            AddressModel.Host,
            $$"""
            #include <arm_neon.h>
            #define SHA3 __attribute__((target("sha3")))
            SHA3 void logic(void *to, const void *a, const void *b, const void *c) {
              unsigned char *at = to;
              {{EachOf("u8 u16 u32 u64 s8 s16 s32 s64", static k => $"vst1q_{k}((void *)at, veor3q_{k}(vld1q_{k}(a), vld1q_{k}(b), vld1q_{k}(c))); at += 16; vst1q_{k}((void *)at, vbcaxq_{k}(vld1q_{k}(a), vld1q_{k}(b), vld1q_{k}(c))); at += 16;\n")}}
            }
            SHA3 void turned(void *to, const void *a, const void *b) {
              uint64_t *at = to; uint64x2_t x = vld1q_u64(a), y = vld1q_u64(b);
              vst1q_u64(at, vrax1q_u64(x, y));
              {{EachOf("0 1 31 32 63", static n => $"at += 2; vst1q_u64(at, vxarq_u64(x, y, {n}));\n")}}
            }
            // (two states beside each other)
            SHA3 void keccak(uint64_t *state, const uint64_t *constants) {
              uint64x2_t a[25], b[25], c[5], d[5];
              for (int i = 0; i < 25; i++) a[i] = vld1q_u64(state + 2 * i);
              for (int round = 0; round < 24; round++) {
                for (int x = 0; x < 5; x++) c[x] = veor3q_u64(veor3q_u64(a[x], a[x + 5], a[x + 10]), a[x + 15], a[x + 20]);
                for (int x = 0; x < 5; x++) d[x] = vrax1q_u64(c[(x + 4) % 5], c[(x + 1) % 5]);
                b[0] = veorq_u64(a[0], d[0]);
                int x = 1, y = 0;
            #define STEP(n) { int to = (2 * x + 3 * y) % 5; b[y + 5 * to] = vxarq_u64(a[x + 5 * y], d[x], (64 - n) % 64); x = y; y = to; }
                {{string.Concat(Enumerable.Range(0, 24).Select(static t => $"STEP({(t + 1) * (t + 2) / 2 % 64}) "))}}
                for (int row = 0; row < 25; row += 5) for (int i = 0; i < 5; i++) a[row + i] = vbcaxq_u64(b[row + i], b[row + (i + 2) % 5], b[row + (i + 1) % 5]);
                a[0] = veorq_u64(a[0], vdupq_n_u64(constants[round]));
              }
              for (int i = 0; i < 25; i++) vst1q_u64(state + 2 * i, a[i]);
            }
            static unsigned char room[4096] __attribute__((aligned(16)));
            unsigned char *place(int at) { return room + at; }
            void put(int at, int value) { room[at] = value; }
            int get(int at) { return room[at]; }
            """);
        var random = new Random(6);
        ulong[] a = [.. Enumerable.Range(0, 2).Select(_ => (ulong)random.NextInt64())], b = [ulong.MaxValue - (ulong)random.NextInt64(), 1UL << 63], c = [(ulong)random.NextInt64(), ulong.MaxValue];
        ulong[] eor3 = [a[0] ^ b[0] ^ c[0], a[1] ^ b[1] ^ c[1]], bcax = [a[0] ^ (b[0] & ~c[0]), a[1] ^ (b[1] & ~c[1])];
        Assert.Equal(
            Enumerable.Repeat<ulong[]>([.. eor3, .. bcax], 8).SelectMany(static each => each),
            Numbers<ulong>(Change(program, "logic", new byte[256], Bytes(a), Bytes(b), Bytes(c))));
        Assert.Equal(
            [a[0] ^ BitOperations.RotateLeft(b[0], 1), a[1] ^ BitOperations.RotateLeft(b[1], 1),
                .. new[] { 0, 1, 31, 32, 63 }.SelectMany(n => new[] { BitOperations.RotateRight(a[0] ^ b[0], n), BitOperations.RotateRight(a[1] ^ b[1], n) })],
            Numbers<ulong>(Change(program, "turned", new byte[96], Bytes(a), Bytes(b))));

        // The states of two messages that are shorter than a block, with what SHA3-256 appends to them
        byte[][] messages = ["abc"u8.ToArray(), [.. Enumerable.Range(0, 100).Select(static i => (byte)i)]];
        ulong[] state = new ulong[50];
        for (int m = 0; m < 2; m++)
        {
            byte[] block = new byte[200];
            messages[m].CopyTo(block, 0);
            block[messages[m].Length] = 6;
            block[135] ^= 0x80;
            foreach (var (i, word) in Numbers<ulong>(block).Index())
            {
                state[(2 * i) + m] = word;
            }
        }

        ulong[] made = Numbers<ulong>(Change(program, "keccak", Bytes(state), Bytes(RoundConstants())));
        string[] expected = ["3a985da74fe225b2045c172d6bd390bd855f086e3e9d525b46bfe24511431532", "8c46d8901ae6919eb001cd4a9907a22aaa47954630099a473d2d5336ea7689e1"];
        for (int m = 0; m < 2; m++)
        {
            Assert.Equal(expected[m], Convert.ToHexStringLower(Bytes<ulong>([.. Enumerable.Range(0, 4).Select(i => made[(2 * i) + m])])));
        }

        // (a register of eight bits that is shifted once for each bit that a constant may have)
        static ulong[] RoundConstants()
        {
            ulong[] constants = new ulong[24];
            int bits = 1;
            foreach (ref ulong constant in constants.AsSpan())
            {
                for (int j = 0; j < 7; j++)
                {
                    constant |= (ulong)(bits & 1) << ((1 << j) - 1);
                    bits = (bits << 1) ^ ((bits >> 7) * 0x171);
                }
            }

            return constants;
        }
    }

    // Shapes that what is made of a round is not: a state that is used once more, another mixing, and a round in another block
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void RoundsThatAreNoWholeOnesStayTwoSteps(AddressModel addresses)
    {
        using var program = Build(
            "-O2",
            addresses,
            """
            #include <arm_neon.h>
            typedef unsigned char byte;
            void twice(byte *block, const byte *key) {
                uint8x16_t last = vaeseq_u8(vld1q_u8(block), vld1q_u8(key));
                vst1q_u8(block, veorq_u8(vaesmcq_u8(last), last));
            }
            void crossed(byte *block, const byte *key) { vst1q_u8(block, vaesimcq_u8(vaeseq_u8(vld1q_u8(block), vld1q_u8(key)))); }
            void perhaps(byte *block, const byte *key, int mixes) {
                uint8x16_t last = vaesdq_u8(vld1q_u8(block), vld1q_u8(key));
                if (mixes) { block[0] = 0; __asm__ volatile("" ::: "memory"); last = vaesimcq_u8(last); }
                vst1q_u8(block, last);
            }
            static byte room[4096] __attribute__((aligned(16)));
            byte *place(int at) { return room + at; }
            void put(int at, int value) { room[at] = value; }
            int get(int at) { return room[at]; }
            """);
        byte[] block = [.. Enumerable.Range(3, 16).Select(static i => (byte)(17 * i))], key = [.. Enumerable.Range(90, 16).Select(static i => (byte)(29 * i))];
        var (state, with) = (Vector128.Create(block), Vector128.Create(key));
        var last = Ops.AesEncryptLast(state, with);
        Assert.Equal(last ^ Ops.AesMixColumns(last), Vector128.Create(Change(program, "twice", block, key)));
        Assert.Equal(Ops.AesMixColumnsBack(last), Vector128.Create(Change(program, "crossed", block, key)));
        Assert.Equal(Ops.AesDecryptLast(state, with), Vector128.Create(Change(program, "perhaps", block, key, 0)));
        Assert.Equal(Ops.AesDecrypt(state, with), Vector128.Create(Change(program, "perhaps", block, key, 1)));
    }

    /// <summary>What a function makes of the first array that it is given, by pointers to copies of all.</summary>
    private static byte[] Change(CompiledProgram program, string function, params object[] arguments)
    {
        int at = 0;
        object[] passed = Array.ConvertAll(arguments, argument =>
        {
            if (argument is not byte[] bytes)
            {
                return argument;
            }

            int start = at;
            foreach (byte value in bytes)
            {
                program.Call("put", at++, (int)value);
            }

            at = (at + 15) & ~15;
            return program.Call("place", start)!;
        });
        program.Call(function, passed);
        return [.. Enumerable.Range(0, ((byte[])arguments[0]).Length).Select(i => (byte)program.Call<int>("get", i))];
    }

    private static byte[] Bytes<T>(T[] numbers) where T : unmanaged => MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray();

    private static T[] Numbers<T>(byte[] bytes) where T : unmanaged => MemoryMarshal.Cast<byte, T>(bytes).ToArray();

    /// <summary>The words of a hash as it is written.</summary>
    private static byte[] InOrder(byte[] state)
    {
        uint[] words = Numbers<uint>(state);
        BinaryPrimitives.ReverseEndianness(words, words);
        return Bytes(words);
    }

    private static ulong[] Product(ulong left, ulong right)
    {
        var sum = UInt128.Zero;
        for (int bit = 0; bit < 64; bit++)
        {
            sum ^= ((right >> bit) & 1) != 0 ? (UInt128)left << bit : 0;
        }

        return [(ulong)sum, (ulong)(sum >> 64)];
    }

    private static uint Root(int of, int degree)
    {
        // (the largest whole number whose power is no more than this one times 2^(32 * degree))
        var whole = new BigInteger(of) << (32 * degree);
        ulong root = 0;
        for (int bit = 40; bit >= 0; bit--)
        {
            ulong more = root | (1UL << bit);
            root = BigInteger.Pow(more, degree) <= whole ? more : root;
        }

        return (uint)root;
    }
}
