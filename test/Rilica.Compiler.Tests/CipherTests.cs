using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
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
        int[] primes = [.. Enumerable.Range(2, 410).Where(static n => !Enumerable.Range(2, n - 2).Any(d => n % d == 0)).Take(80)];
        uint[] start = [.. primes.Take(8).Select(static n => (uint)Root(n, 2, 32))], constants = [.. primes.Take(64).Select(static n => (uint)Root(n, 3, 32))];
        Assert.Equal(SHA256.HashData(message), InOrder(Change(program, "sha256", Bytes(start), padded, (long)(padded.Length / 64), Bytes(constants))));

        // (the same with 64 bits, and blocks that are twice as long)
        padded = [.. message, 0x80, .. new byte[(239 - (message.Length % 128)) % 128], .. new byte[16]];
        BinaryPrimitives.WriteInt64BigEndian(padded.AsSpan(padded.Length - 8), 8L * message.Length);
        ulong[] longStart = [.. primes.Take(8).Select(static n => Root(n, 2, 64))], longConstants = [.. primes.Select(static n => Root(n, 3, 64))];
        ulong[] hash = Numbers<ulong>(Change(program, "sha512", Bytes(longStart), padded, (long)(padded.Length / 128), Bytes(longConstants)));
        BinaryPrimitives.ReverseEndianness(hash, hash);
        Assert.Equal(SHA512.HashData(message), Bytes(hash));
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

    // Rounds one after the other: E and D are whole ones, L and M the last ones of both ways
    private const string Rounds = """
        #include <arm_neon.h>
        typedef unsigned char byte;
        typedef uint8x16_t V;
        #define E(s, k) vaesmcq_u8(vaeseq_u8(s, k))
        #define L(s, k) vaeseq_u8(s, k)
        #define D(s, k) vaesimcq_u8(vaesdq_u8(s, k))
        #define M(s, k) vaesdq_u8(s, k)
        #define K(i) vld1q_u8(keys + 16 * (i))
        #define FUNCTION(name, ...) void name(byte *to, const byte *keys) { V s = vld1q_u8(to); __VA_ARGS__; vst1q_u8(to, s); }
        static byte room[4096] __attribute__((aligned(16)));
        byte *place(int at) { return room + at; }
        void put(int at, int value) { room[at] = value; }
        int get(int at) { return room[at]; }

        """;

    /// <summary>
    /// Shapes that rounds come in, with the methods that are called for them and what they are by steps of one round each
    /// (E, L, D and M as in C, + for a sum with a key, by the numbers of the keys).
    /// </summary>
    public static TheoryData<string, string, string> ShapesOfRounds => new()
    {
        // The key of the next round is there before a round, or is loaded behind it
        { "V a = K(0), b = K(1), c = K(2), d = K(3); s = veorq_u8(L(E(E(s, a), b), c), d)", "E0 E1 L2 +3", "AesKeyed AesEncryptKeyedToNext AesEncryptKeyedToNext AesEncryptLastKeyedAndAdd" },
        { "s = E(s, K(0)); __asm__ volatile(\"\" ::: \"memory\"); s = E(s, K(1)); __asm__ volatile(\"\" ::: \"memory\"); s = L(s, K(2)); __asm__ volatile(\"\" ::: \"memory\"); s = veorq_u8(s, K(3))", "E0 E1 L2 +3", "AesKeyed AesEncryptKeyedToNext AesEncryptKeyedToNext AesEncryptLastKeyedAndAdd" },
        { "V a = K(0), b = K(1), c = K(2), d = K(3); s = veorq_u8(M(D(D(s, a), b), c), d)", "D0 D1 M2 +3", "AesKeyed AesDecryptKeyedToNext AesDecryptKeyedToNext AesDecryptLastKeyedAndAdd" },

        // Nothing is added in the end, and the state is where the key is written
        { "V a = K(0), b = K(1); s = E(E(s, a), b)", "E0 E1", "AesKeyed AesEncryptKeyedToNext AesEncryptKeyed" },
        { "V a = K(0), b = K(1); s = L(b, E(a, s))", "E0 L1", "AesKeyed AesEncryptKeyedToNext AesEncryptLastKeyed" },
        { "V a = K(0), b = K(1); s = D(D(s, a), b)", "D0 D1", "AesKeyed AesDecryptKeyedToNext AesDecryptKeyed" },
        { "V a = K(0), b = K(1); s = M(b, D(a, s))", "D0 M1", "AesKeyed AesDecryptKeyedToNext AesDecryptLastKeyed" },

        // Rounds as x64 has them, each with its key behind it (of which LLVM makes AArch64's), a whole round at the end, and a sum
        // of elements of another size
        { "V z = vdupq_n_u8(0), a = K(0), b = K(1); s = veorq_u8(E(s, z), a); s = veorq_u8(b, L(s, z))", "E- +0 L- +1", "AesKeyed AesEncryptKeyedToNext AesEncryptLastKeyedAndAdd" },
        { "V a = K(0), b = K(1); s = veorq_u8(E(s, a), b)", "E0 +1", "AesKeyed AesEncryptKeyedAndAdd" },
        { "V a = K(0), b = K(1); s = veorq_u8(b, D(s, a))", "D0 +1", "AesKeyed AesDecryptKeyedAndAdd" },
        { "uint64x2_t a = vreinterpretq_u64_u8(K(1)); s = vreinterpretq_u8_u64(vsubq_u64(veorq_u64(vreinterpretq_u64_u8(L(s, K(0))), a), vdupq_n_u64(0)))", "L0 +1", "AesKeyed AesEncryptLastKeyedAndAdd" },

        // The other way follows, which is no next round, and a round by itself
        { "V a = K(0), b = K(1); s = M(E(s, a), b)", "E0 M1", "AesEncrypt AesDecryptLast" },
        { "V a = K(0), b = K(1); s = E(L(s, a), b)", "L0 E1", "AesEncryptLast AesEncrypt" },
        { "s = E(s, K(0))", "E0", "AesEncrypt" },
    };

    [Theory]
    [MemberData(nameof(ShapesOfRounds))]
    public void RoundsHandTheKeyOfTheNextOneOn(string code, string steps, string calls)
    {
        var (state, keys) = StateAndKeys();
        var expected = state;
        foreach (string step in steps.Split(' '))
        {
            var key = step[1] == '-' ? Vector128<byte>.Zero : keys[step[1] - '0'];
            expected = step[0] switch
            {
                'E' => Ops.AesEncrypt(expected, key),
                'L' => Ops.AesEncryptLast(expected, key),
                'D' => Ops.AesDecrypt(expected, key),
                'M' => Ops.AesDecryptLast(expected, key),
                _ => expected ^ key,
            };
        }

        foreach (var addresses in (ReadOnlySpan<AddressModel>)[AddressModel.Host, AddressModel.Isolated])
        {
            using var program = Build("-O2", addresses, Rounds + $"FUNCTION(run, {code})");
            Assert.Equal(expected, Vector128.Create(Change(program, "run", Bytes([state]), Bytes(keys))));
            Assert.Equal(calls.Split(' '), MethodCode.CallsOf(program, "run").Where(static name => name.StartsWith("Aes", StringComparison.Ordinal)));
        }
    }

    // States that more than the next round takes, blocks that change places with their keys, a key that is made of a round,
    // a sum of two rounds, and rounds on more ways than one
    [Fact]
    public void RoundsThatOthersTakeAsWellStayWhatTheyWere()
    {
        using var program = Build(
            "-O2",
            AddressModel.Host,
            Rounds + """
            FUNCTION(twice, V a = K(0); V b = K(1); V t = E(s, a); s = veorq_u8(E(t, b), vaddq_u8(t, t)))
            FUNCTION(of_itself, V t = E(s, K(0)); s = E(t, t))
            FUNCTION(with_a_key_of_rounds, V k = E(K(0), K(1)); s = L(E(E(s, K(2)), k), K(3)))
            FUNCTION(sum_of_two, s = veorq_u8(E(s, K(0)), L(s, K(1))))
            FUNCTION(sum_with_its_own, V t = E(s, K(0)); s = veorq_u8(L(t, K(1)), t))
            void four(byte *to, const byte *keys) {
              V k0 = K(0), k1 = K(1), k2 = K(2), k3 = K(3), a = vld1q_u8(to), b = vld1q_u8(to + 16), c = vld1q_u8(to + 32), d = vld1q_u8(to + 48);
              a = E(a, k0); b = E(b, k0); c = E(c, k0); d = E(d, k0);
              a = E(a, k1); b = E(b, k1); c = E(c, k1); d = E(d, k1);
              V text = vld1q_u8(to);
              a = L(a, k2); b = L(b, k2); c = L(c, k2); d = L(d, k2);
              vst1q_u8(to, veorq_u8(veorq_u8(a, k3), text)); vst1q_u8(to + 16, veorq_u8(b, veorq_u8(k3, a)));
              vst1q_u8(to + 32, veorq_u8(c, d)); vst1q_u8(to + 48, d);
            }
            void ways(byte *to, const byte *keys, int count) {
              V s = vld1q_u8(to);
              for (int i = 0; i < count; i++) { s = E(s, K(i)); if (to[i] & 1) { to[i]++; s = E(s, K(1)); } s = E(s, K(0)); }
              vst1q_u8(to, veorq_u8(L(s, K(count)), K(0)));
            }
            """);
        var (state, k) = StateAndKeys();
        Assert.Equal(E(E(state, k[0]), k[1]) ^ (E(state, k[0]) + E(state, k[0])), Of("twice"));
        Assert.Equal(E(E(state, k[0]), E(state, k[0])), Of("of_itself"));
        Assert.Equal(L(E(E(state, k[2]), E(k[0], k[1])), k[3]), Of("with_a_key_of_rounds"));
        Assert.Equal(E(state, k[0]) ^ L(state, k[1]), Of("sum_of_two"));
        Assert.Equal(L(E(state, k[0]), k[1]) ^ E(state, k[0]), Of("sum_with_its_own"));

        Vector128<byte>[] blocks = [state, state + state, ~state, k[2]], ends = Array.ConvertAll(blocks, block => L(E(E(block, k[0]), k[1]), k[2]));
        Assert.Equal(
            [ends[0] ^ k[3] ^ state, ends[1] ^ k[3] ^ ends[0], ends[2] ^ ends[3], ends[3]],
            Numbers<Vector128<byte>>(Change(program, "four", Bytes(blocks), Bytes(k))));

        for (int count = 0; count < 4; count++)
        {
            var expected = state;
            for (int i = 0; i < count; i++)
            {
                expected = E(expected, k[i]);
                expected = E((state[i] & 1) != 0 ? E(expected, k[1]) : expected, k[0]);
            }

            Assert.Equal(L(expected, k[count]) ^ k[0], Vector128.Create(Change(program, "ways", Bytes([state]), Bytes(k), count)));
        }

        Vector128<byte> Of(string function) => Vector128.Create(Change(program, function, Bytes([state]), Bytes(k)));
        static Vector128<byte> E(Vector128<byte> state, Vector128<byte> key) => Ops.AesEncrypt(state, key);
        static Vector128<byte> L(Vector128<byte> state, Vector128<byte> key) => Ops.AesEncryptLast(state, key);
    }

    // What C makes of these casts is gone after LLVM's passes. A round goes to where the key of the next one is loaded, behind them
    [Theory]
    [InlineData("i128")]
    [InlineData("<1 x i128>")]
    [InlineData("fp128")]
    [InlineData("<2 x i64>")]
    public unsafe void RoundsAreFoundBehindCastsThroughOtherTypes(string type)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-p270:32:32-p271:32:32-p272:64:64-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
            target triple = "aarch64-unknown-linux-musl"
            declare <16 x i8> @llvm.aarch64.crypto.aese(<16 x i8>, <16 x i8>)
            declare <16 x i8> @llvm.aarch64.crypto.aesmc(<16 x i8>)
            define void @run(ptr %to, ptr %keys) {
              %s = load <16 x i8>, ptr %to
              %k0 = load <16 x i8>, ptr %keys
              %s0 = call <16 x i8> @llvm.aarch64.crypto.aese(<16 x i8> %s, <16 x i8> %k0)
              %m0 = call <16 x i8> @llvm.aarch64.crypto.aesmc(<16 x i8> %s0)
              %c0 = bitcast <16 x i8> %m0 to {{type}}
              %d0 = bitcast {{type}} %c0 to <16 x i8>
              %at1 = getelementptr i8, ptr %keys, i64 16
              %k1 = load <16 x i8>, ptr %at1
              %s1 = call <16 x i8> @llvm.aarch64.crypto.aese(<16 x i8> %d0, <16 x i8> %k1)
              %c1 = bitcast <16 x i8> %s1 to {{type}}
              %d1 = bitcast {{type}} %c1 to <4 x i32>
              %at2 = getelementptr i8, ptr %keys, i64 32
              %k2 = load <4 x i32>, ptr %at2
              %sum = xor <4 x i32> %k2, %d1
              store <4 x i32> %sum, ptr %to
              ret void
            }
            """), "casts.ll")],
            new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host });
        var (state, k) = StateAndKeys();
        var result = state;
        fixed (Vector128<byte>* keys = k)
        {
            program.Call("run", (nint)(&result), (nint)keys);
        }

        Assert.Equal(Ops.AesEncryptLast(Ops.AesEncrypt(state, k[0]), k[1]) ^ k[2], result);
        Assert.Equal(
            ["AesKeyed", "AesEncryptKeyedToNext", "AesEncryptLastKeyedAndAdd"],
            MethodCode.CallsOf(program, "run").Where(static name => name.StartsWith("Aes", StringComparison.Ordinal)));
    }

    private static (Vector128<byte> State, Vector128<byte>[] Keys) StateAndKeys()
    {
        var values = new Vector128<byte>[5];
        new Random(8).NextBytes(MemoryMarshal.AsBytes(values.AsSpan()));
        return (values[0], values[1..]);
    }

    /// <summary>What a function makes of the first array that it is given, by pointers to copies of all.</summary>
    /// <summary>
    /// Numbers that are half a vector, which may have fewer elements than a register has room for: one of three has no fourth, and the
    /// element after the third is the first of the other vector.
    /// </summary>
    [Theory]
    [InlineData("<4 x i32>", "%h = shufflevector <4 x i32> %a, <4 x i32> %b, <2 x i32> <i32 2, i32 3>\n%n = bitcast <2 x i32> %h to i64", new[] { 8, 9, 10, 11, 12, 13, 14, 15 })]
    [InlineData("<3 x i32>", "%h = shufflevector <3 x i32> %a, <3 x i32> %b, <2 x i32> <i32 2, i32 3>\n%n = bitcast <2 x i32> %h to i64", new[] { 8, 9, 10, 11, 16, 17, 18, 19 })]
    [InlineData("<3 x i32>", "%h = shufflevector <3 x i32> %a, <3 x i32> %b, <2 x i32> <i32 0, i32 1>\n%n = bitcast <2 x i32> %h to i64", new[] { 0, 1, 2, 3, 4, 5, 6, 7 })]
    [InlineData("<6 x i16>", "%h = shufflevector <6 x i16> %a, <6 x i16> %b, <4 x i32> <i32 4, i32 5, i32 6, i32 7>\n%n = bitcast <4 x i16> %h to i64", new[] { 8, 9, 10, 11, 16, 17, 18, 19 })]
    [InlineData(
        "<12 x i8>",
        "%h = shufflevector <12 x i8> %a, <12 x i8> %b, <8 x i32> <i32 8, i32 9, i32 10, i32 11, i32 12, i32 13, i32 14, i32 15>\n%n = bitcast <8 x i8> %h to i64",
        new[] { 8, 9, 10, 11, 16, 17, 18, 19 })]
    [InlineData(
        "<8 x i16>",
        """
        %x = shufflevector <8 x i16> %a, <8 x i16> poison, <3 x i32> <i32 0, i32 1, i32 2>
        %y = shufflevector <8 x i16> %b, <8 x i16> poison, <3 x i32> <i32 0, i32 1, i32 2>
        %w = shufflevector <3 x i16> %x, <3 x i16> %y, <8 x i32> <i32 0, i32 1, i32 2, i32 3, i32 4, i32 5, i32 5, i32 5>
        %v = bitcast <8 x i16> %w to <2 x i64>
        %n = extractelement <2 x i64> %v, i64 0
        """,
        new[] { 0, 1, 2, 3, 4, 5, 16, 17 })]
    public unsafe void NumbersOfHalvesAreMultiplied(string type, string number, int[] places)
    {
        using var program = BuildIR(
            $$"""
            define void @product(ptr %to, ptr %from) {
              %next = getelementptr i8, ptr %from, i64 16
              %a = load {{type}}, ptr %from, align 1
              %b = load {{type}}, ptr %next, align 1
              {{number}}
              %p = call <16 x i8> @llvm.aarch64.neon.pmull64(i64 %n, i64 -4467570830351531793)
              store <16 x i8> %p, ptr %to, align 1
              ret void
            }
            """);
        byte[] from = [.. Enumerable.Range(0, 32).Select(static i => (byte)(0x81 + (5 * i)))], product = new byte[16];
        fixed (byte* source = from, to = product)
        {
            program.Call("product", (nint)to, (nint)source);
        }

        Assert.Equal(Product(Numbers<ulong>([.. places.Select(place => from[place])])[0], 0xC200_0000_0000_00EF), Numbers<ulong>(product));
    }

    [Fact]
    public void CodeThatIsNotReachedMayMultiplyWhatIsMadeOfItself()
    {
        using var program = BuildIR(
            """
            define i32 @answer(ptr %to) {
              ret i32 42
            never:
              %x = bitcast <2 x i64> %y to <4 x i32>
              %y = bitcast <4 x i32> %x to <2 x i64>
              %n = extractelement <2 x i64> %y, i64 0
              %p = call <16 x i8> @llvm.aarch64.neon.pmull64(i64 %n, i64 %n)
              store <16 x i8> %p, ptr %to, align 1
              br label %never
            }
            """);
        Assert.Equal(42, program.Call<int>("answer", (nint)0));
    }

    private static CompiledProgram BuildIR(string ir) => CompiledProgram.Build(
        [
            ModuleLoader.Load(
                Encoding.UTF8.GetBytes(
                    $"""
                    target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
                    target triple = "aarch64-unknown-linux-musl"
                    declare <16 x i8> @llvm.aarch64.neon.pmull64(i64, i64)
                    {ir}
                    """),
                "halves.ll"),
        ],
        new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host });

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

    private static ulong Root(int of, int degree, int bits)
    {
        // (the largest whole number whose power is no more than this one times 2^(bits * degree))
        var whole = new BigInteger(of) << (bits * degree);
        var root = UInt128.Zero;
        for (int bit = bits + 8; bit >= 0; bit--)
        {
            var more = root | (UInt128.One << bit);
            root = BigInteger.Pow(more, degree) <= whole ? more : root;
        }

        return (ulong)(root & ((UInt128.One << bits) - 1));
    }
}
