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
