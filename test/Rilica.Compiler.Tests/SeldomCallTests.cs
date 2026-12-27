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
    [InlineData(30, "__builtin_expect(at[k] != 0, 0)", 0, false)]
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
