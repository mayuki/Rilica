using System.Reflection.Emit;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Values that a loop has no use for rest in memory while it runs (<c>FunctionCompiler.PlanRests</c>): which do and over which
/// loops, and that the programs do what they did where everything that can rest does.
/// </summary>
public unsafe class RestTests
{
    public static TheoryData<string, string> Programs()
    {
        var data = new TheoryData<string, string>();
        foreach (string program in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Programs"), "*.c").Select(static file => Path.GetFileName(file)!).Order(StringComparer.Ordinal))
        {
            data.Add(program, "-O0");
            data.Add(program, "-O1");
            data.Add(program, "-O2");
        }

        return data;
    }

    private static long[] Run(string program, string level, (int, int) leastValues)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        using var compiled = CompiledProgram.Build(File.ReadAllText(path), new CompiledProgram.Options
        {
            ClangOptions = ConformanceTests.OptionsFor(program, Clang.TripleAArch64, level),
            Triple = Clang.TripleAArch64,
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options =>
            {
                options.LeastValuesForRest = leastValues;
                options.ImportBindings["env"] =
                    new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!);
            },
        });
        ConformanceHost.Take();
        compiled.Call("run");
        return [.. ConformanceHost.Take()];
    }

    [Theory]
    [MemberData(nameof(Programs))]
    public void RunsTheSameWhereAllThatCanRests(string program, string level) =>
        Assert.Equal(Run(program, level, (int.MaxValue, int.MaxValue)), Run(program, level, (0, 0)));

    /// <summary>
    /// A loop over some values of its own, with two loops in it that follow each other. The first has another loop in it and
    /// uses as many values as are asked for, and the second is only itself.
    /// </summary>
    private static string Nested(int outer, int inner) => $$"""
        typedef unsigned long number;

        number nested(number *p, number n) {
          number {{Each(outer, static i => $"a{i} = p[{i}]", ", ")}};
          for (number i = 0; i < n; i++) {
            {{Each(outer, i => $"a{i} = a{i} * {(2 * i) + 3} + a{(i + 1) % outer};", " ")}}
            number {{Each(inner, i => $"x{i} = p[{outer + i}] + i", ", ")}};
            for (number j = 0; j <= (x0 & 7); j++) {
              for (number k = 0; k < 3; k++) {
                {{Each(inner, i => $"x{i} = (x{i} ^ x{(i + 1) % inner}) + k;", " ")}}
              }
              if (x1 == 12345) return x0 - x1;
              x{{inner - 1}} += j;
            }
            {{Each(inner, i => $"p[{outer + i}] = x{i};", " ")}}
            for (number j = 0; j < 5; j++) p[j] ^= a{{outer - 1}} >> j;
          }
          return {{Each(outer, static i => $"a{i}", " ^ ")}};
        }
        """;

    private static string Each(int count, Func<int, string> text, string between) => string.Join(between, Enumerable.Range(0, count).Select(text));

    private static CompiledProgram Build(int outer, int inner, bool isForJit = true, AddressModel model = AddressModel.Host) =>
        CompiledProgram.Build(Nested(outer, inner), new CompiledProgram.Options
        {
            ClangOptions = ["-O2", "-fno-unroll-loops", "-fno-vectorize", "-fno-slp-vectorize"],
            Triple = Clang.TripleAArch64,
            Link = options => options.AddressModel = model,
            Compile = options => options.MethodLimits.Split = isForJit,
        });

    private static int Moves(CompiledProgram program) =>
        MethodCode.Of(program, "nested").CountOf(OpCodes.Ldloca_S) + MethodCode.Of(program, "nested").CountOf(OpCodes.Ldloca);

    [Theory]
    [InlineData(8, 20, true)]
    [InlineData(12, 30, true)]
    [InlineData(8, 6, false)]
    [InlineData(2, 20, false)]
    public void WhatALoopHasNoUseForRestsWhereManyDoAndItUsesMany(int outer, int inner, bool rests)
    {
        using var program = Build(outer, inner);
        using var ahead = Build(outer, inner, isForJit: false);

        // Each is written before the loop and read after it, and not where the function returns out of the loop
        int moves = Moves(program);
        Assert.True(rests ? moves >= 2 * outer && moves <= 2 * (outer + 3) : moves == 0, $"{moves} moves");
        Assert.Equal(0, Moves(ahead));

        foreach (long n in (long[])[0, 1, 2, 50])
        {
            var (result, memory) = Call(program, n);
            var (expected, expectedMemory) = Call(ahead, n);
            Assert.Equal(expected, result);
            Assert.Equal(expectedMemory, memory);
        }

        (long, long[]) Call(CompiledProgram compiled, long n)
        {
            long[] numbers = [.. Enumerable.Range(1, outer + inner).Select(static i => i * 0x1234_5678_9ABCL)];
            fixed (long* p = numbers)
            {
                return (compiled.Call<long>("nested", (nint)p, n), numbers);
            }
        }
    }
}
