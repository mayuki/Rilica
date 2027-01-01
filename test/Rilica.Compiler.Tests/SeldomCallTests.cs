using System.Reflection;
using System.Reflection.Emit;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Loops with calls on ways that they seldom take (<c>FunctionCompiler.SeldomCalls.cs</c>): what they read and write often is set aside
/// around the calls, where more is needed after those than calls keep in registers.
/// </summary>
public class SeldomCallTests
{
    private static CompiledProgram Build(string source, string level, string triple, AddressModel model) => CompiledProgram.Build(
        source, new CompiledProgram.Options { ClangOptions = [level, "-fwrapv"], Triple = triple, Link = options => options.AddressModel = model });

    /// <summary>The locals whose addresses the method takes: the places where something is set aside.</summary>
    private static int PlacesIn(CompiledProgram program, string function) =>
        MethodCode.Of(program, function).Count(static code => code == OpCodes.Ldloca_S || code == OpCodes.Ldloca);

    /// <summary>
    /// The loop of a decoder: it goes over numbers and asks for more bits where one is not 0. The variables beside its own make up how
    /// many values there are after the call, and there may be more calls, some of which are made.
    /// </summary>
    private static string Decoder(int variables, string condition, int more = 0) => $$"""
        __attribute__((noinline)) long more(long left) { static long given; return left + (given += 3); }
        long run(const short *at, long n, long x)
        {
            long bits = 1, found = 0;
            {{string.Concat(Enumerable.Range(0, variables).Select(static i => $"long v{i} = x * {i + 3};\n"))}}
            for (long k = 0; k < n; k++)
            {
                if ({{condition}})
                {
                    if (bits < 5) bits = more(bits);
                    {{string.Concat(Enumerable.Range(0, more).Select(static i => $"if (__builtin_expect((bits & 63) == {i + 9}, 0)) bits = more(bits * {i + 3});\n"))}}
                    bits -= at[k];
                    found += k {{string.Concat(Enumerable.Range(0, variables).Select(static i => $"^ (v{i} += k)"))}};
                }
            }
            return found * 31 + bits {{string.Concat(Enumerable.Range(0, variables).Select(static i => $" + v{i} * {i}"))}};
        }
        """;

    [Theory]
    [InlineData(2, "at[k] != 0", 0, false)]
    [InlineData(9, "at[k] != 0", 0, true)]
    [InlineData(9, "1", 0, false)]
    [InlineData(9, "__builtin_expect(at[k] != 0, 0)", 0, true)]
    [InlineData(30, "__builtin_expect(at[k] != 0, 0)", 0, true)]
    [InlineData(9, "at[k] != 0", 20, true)]
    [InlineData(9, "at[k] != 0", 32, false)]
    public unsafe void ValuesAreSetAsideWhereRegistersThatCallsKeepAreShort(int variables, string condition, int moreCalls, bool isSetAside)
    {
        long[] results = new long[2];
        for (int level = 1; level <= 2; level++)
        {
            using var program = Build(Decoder(variables, condition, moreCalls), $"-O{level}", Clang.TripleAArch64, AddressModel.Host);
            Assert.Equal(isSetAside, PlacesIn(program, "run") > 0);
            short[] numbers = [.. Enumerable.Range(0, 300).Select(static i => (short)(i % 7 == 3 ? i % 5 : 0))];
            fixed (short* at = numbers)
            {
                results[level - 1] = program.Call<long>("run", (nint)at, 300L, 5L);
            }

            Assert.Equal(Expected(numbers), results[level - 1]);
        }

        long Expected(short[] at)
        {
            long bits = 1, found = 0, given = 0;
            int moreMade = 0;
            long[] v = [.. Enumerable.Range(0, variables).Select(static i => 5L * (i + 3))];
            for (int k = 0; k < at.Length; k++)
            {
                if (condition == "1" || at[k] != 0)
                {
                    bits = bits < 5 ? bits + (given += 3) : bits;
                    for (int i = 0; i < moreCalls; i++)
                    {
                        if ((bits & 63) == i + 9)
                        {
                            bits = (bits * (i + 3)) + (given += 3);
                            moreMade++;
                        }
                    }

                    bits -= at[k];
                    long all = k;
                    for (int i = 0; i < v.Length; i++)
                    {
                        all ^= v[i] += k;
                    }

                    found += all;
                }
            }

            Assert.Equal(moreCalls > 0, moreMade > 0);
            return (found * 31) + bits + v.Select(static (value, i) => value * i).Sum();
        }
    }

    /// <summary>
    /// A coder that shifts out bits and writes a byte when it has eight: the count that goes down is seldom 0, which the estimate knows without
    /// being told. Of any other comparison it knows nothing, and the end of a loop is one as well.
    /// </summary>
    [Theory]
    [InlineData("--left == 0", "8", 1, true)]
    [InlineData("!(--left != 0)", "8", 1, true)]
    [InlineData("(--left & 7) == 0", "8", 1, false)]
    [InlineData("(left -= 2) == 0", "8", 1, false)]

    // (how far it goes down may be there to see: a byte of seven bits is the least that is taken for seldom)
    [InlineData("--left == 0", "n", 1, true)]
    [InlineData("--left == 0", "bits == 0xff ? 7 : 8", 1, true)]
    [InlineData("--left == 0", "4", 1, false)]
    [InlineData("--left == 0", "({ long a = 8; if (bits == 0xff) { full = k; a = 2; } a; })", 1, false)]

    // (the calls are many, but few in each loop)
    [InlineData("--left == 0", "8", 20, true)]
    public void ACountThatGoesDownIsSeldomZero(string isFull, string again, int loops, bool isSetAside)
    {
        string source = $$"""
            __attribute__((noinline)) long put(long bits) { static long sum; return sum = sum * 31 + bits; }
            volatile long full;
            long run(long n, long x)
            {
                long left = 1, bits = 1, sum = 0;
                {{string.Concat(Enumerable.Range(0, 12).Select(static i => $"long v{i} = x * {i + 3};\n"))}}
                {{string.Concat(Enumerable.Range(0, loops).Select(loop => $$"""
                    for (long k = {{loop}}; k < n; k++)
                    {
                        bits = bits << 1 | (v{{loop % 12}} >> (k & 31) & 1);
                        if ({{isFull}}) { sum ^= put(bits); left = {{again}}; bits = 0; }
                        {{(loops > 1 ? "if (__builtin_expect(bits == 0x5a, 0)) sum += put(k);" : "")}}
                        sum += k {{string.Concat(Enumerable.Range(0, 12).Select(static i => $"^ (v{i} += k)"))}};
                    }

                    """))}}
                return sum * 31 + bits {{string.Concat(Enumerable.Range(0, 12).Select(static i => $" + v{i} * {i}"))}};
            }
            """;
        using var plain = Build(source, "-O0", Clang.TripleAArch64, AddressModel.Host);
        using var program = Build(source, "-O1", Clang.TripleAArch64, AddressModel.Host);
        Assert.Equal(isSetAside, PlacesIn(program, "run") > 0);
        Assert.Equal(plain.Call<long>("run", 300L, 5L), program.Call<long>("run", 300L, 5L));
    }

    /// <summary>
    /// Where the calls are for a count that goes down, a value that a round of the loop reads once stays where it is: with a call in every eighth
    /// round, to store it and load it again costs as much.
    /// </summary>
    [Theory]
    [InlineData("v{0}", 0)]
    [InlineData("(v{0} += k)", 14)]
    public void AValueIsSetAsideThatARoundUsesTwice(string use, int setAside)
    {
        string source = $$"""
            __attribute__((noinline)) long put(long bits) { static long sum; return sum = sum * 31 + bits; }
            long run(long n, long x)
            {
                long left = n & 15, sum = 0;
                {{string.Concat(Enumerable.Range(0, 14).Select(static i => $"long v{i} = x * {i + 3};\n"))}}
                for (long k = 0; k < n; k++)
                {
                    if (--left == 0) { put(k); left = 8; }
                    {{string.Concat(Enumerable.Range(0, 14).Select(i => $"sum = sum * 5 ^ {string.Format(use, i)};\n"))}}
                }
                return sum {{string.Concat(Enumerable.Range(0, 14).Select(static i => $" + v{i} * {i}"))}} + put(0);
            }
            """;
        using var plain = Build(source, "-O0", Clang.TripleAArch64, AddressModel.Host);
        using var program = Build(source, "-O1", Clang.TripleAArch64, AddressModel.Host);
        Assert.Equal(plain.Call<long>("run", 300L, 5L), program.Call<long>("run", 300L, 5L));

        // (the loop's own numbers are used more often: the sum, and which round it is)
        Assert.InRange(PlacesIn(program, "run"), setAside, setAside + 2);
    }

    /// <summary>
    /// A decoder that copies what an earlier buffer holds, and seldom has to: a copy or a fill of as many bytes as the program computes is a call in the machine's code too. One of
    /// a length that the JIT knows is a few instructions.
    /// </summary>
    [Theory]
    [InlineData("__builtin_memmove(to, at, bits)", true)]
    [InlineData("__builtin_memcpy(to, at, bits)", true)]
    [InlineData("__builtin_memset(to, k, bits)", true)]
    [InlineData("__builtin_memmove(to, at, 16)", false)]
    [InlineData("__builtin_memset(to, k, 16)", false)]
    public unsafe void ACopyOfAnyLengthIsACall(string copy, bool isSetAside)
    {
        string source = $$"""
            long run(const char *at, char *to, long n, long x)
            {
                long bits = 1, sum = 0;
                {{string.Concat(Enumerable.Range(0, 12).Select(static i => $"long v{i} = x * {i + 3};\n"))}}
                for (long k = 0; k < n; k++)
                {
                    bits = bits * 5 + k & 63;
                    if (__builtin_expect(at[k] == 3, 0)) { {{copy}}; to += 3; }
                    sum += k {{string.Concat(Enumerable.Range(0, 12).Select(static i => $"^ (v{i} += k)"))}};
                }
                return sum * 31 + bits {{string.Concat(Enumerable.Range(0, 12).Select(static i => $" + v{i} * {i}"))}};
            }
            """;
        using var plain = Build(source, "-O0", Clang.TripleAArch64, AddressModel.Host);
        using var program = Build(source, "-O1", Clang.TripleAArch64, AddressModel.Host);
        Assert.Equal(isSetAside, PlacesIn(program, "run") > 0);

        byte[] numbers = [.. Enumerable.Range(0, 300).Select(static i => (byte)(i % 7))];
        byte[][] copied = [new byte[300], new byte[300]];
        fixed (byte* at = numbers, first = copied[0], second = copied[1])
        {
            Assert.Equal(plain.Call<long>("run", (nint)at, (nint)first, 300L, 5L), program.Call<long>("run", (nint)at, (nint)second, 300L, 5L));
        }

        Assert.Equal(copied[0], copied[1]);
    }

    /// <summary>
    /// Values that only one way through the loop uses, with a call on one of two ways from there: it is made in every fourth round by the estimate, which is seldom for the loop
    /// and not for that way.
    /// </summary>
    [Theory]
    [InlineData("at[k] & 2", true)]
    [InlineData("1", false)]
    public unsafe void ACallIsSeldomForItsLoop(string condition, bool isSetAside)
    {
        string source = $$"""
            __attribute__((noinline)) long more(long left) { static long given; return left + (given += 3); }
            long run(const short *at, long n, long x)
            {
                long bits = 1, sum = 0;
                {{string.Concat(Enumerable.Range(0, 12).Select(static i => $"long v{i} = x * {i + 3};\n"))}}
                for (long k = 0; k < n; k++)
                {
                    sum = sum * 3 + at[k];
                    if ({{condition}})
                    {
                        if (bits < 5) bits = more(bits);
                        bits -= at[k] & 7;
                        sum += k {{string.Concat(Enumerable.Range(0, 12).Select(static i => $"^ (v{i} = v{i} * 5 ^ v{i} >> {i + 3})"))}};
                    }
                }
                return sum * 31 + bits {{string.Concat(Enumerable.Range(0, 12).Select(static i => $" + v{i} * {i}"))}};
            }
            """;
        using var plain = Build(source, "-O0", Clang.TripleAArch64, AddressModel.Host);
        using var program = Build(source, "-O1", Clang.TripleAArch64, AddressModel.Host);
        
        // (the loop's own numbers may be, and each of the others is)
        Assert.Equal(isSetAside, PlacesIn(program, "run") >= 12);
        short[] numbers = [.. Enumerable.Range(0, 300).Select(static i => (short)(i * 7 % 31))];
        fixed (short* at = numbers)
        {
            Assert.Equal(plain.Call<long>("run", (nint)at, 300L, 5L), program.Call<long>("run", (nint)at, 300L, 5L));
        }
    }

    /// <summary>At <c>-O0</c> each variable is in memory, and nothing is set aside.</summary>
    [Fact]
    public void RandomFunctionsRunTheSameAsWithoutIt()
    {
        int setAside = 0;
        for (int seed = 0; seed < 40; seed++)
        {
            string source = new RandomFunction(seed).Source(), triple = seed % 3 == 0 ? Clang.Triple : Clang.TripleAArch64;
            var model = seed % 2 == 0 ? AddressModel.Host : AddressModel.Isolated;
            using var plain = Build(source, "-O0", triple, model);
            using var program = Build(source, seed % 4 == 0 ? "-O2" : "-O1", triple, model);
            setAside += PlacesIn(program, "f") > 0 ? 1 : 0;
            Assert.Equal(Enumerable.Range(0, 20).Select(round => plain.Call("run", round)), Enumerable.Range(0, 20).Select(round => program.Call("run", round)));
        }

        Assert.True(setAside >= 10, $"{setAside} functions");
    }
}
