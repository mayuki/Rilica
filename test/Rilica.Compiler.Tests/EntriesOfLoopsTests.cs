using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A loop that is entered in the middle as well has one entry afterwards (<see cref="EntriesOfLoops"/>), and the function
/// computes what it did before.
/// </summary>
public class EntriesOfLoopsTests
{
    private static Function Load(string source, string name = "run", string level = "-O1") =>
        Clang.CompileToModule(source, Clang.TripleAArch64, [level, "-fwrapv"]).Functions.Single(function => function.Name == name);

    private static int Divide(Function function, MethodLimits? limits = null)
    {
        int divided = EntriesOfLoops.Run(new FunctionControlFlow(function), limits ?? new MethodLimits());
        EndsOfLoopsTests.IsInOrder(function);
        return divided;
    }

    /// <summary>How many ways lead back to a block that not every way leads through: at least one for each loop with several entries.</summary>
    private static int WaysAroundEntries(Function function)
    {
        var dominators = new Dominators(function);
        return dominators.Order.Sum(block => dominators.Successors[block].Count(to => !dominators.IsBefore(block, to) && !dominators.IsDominatedBy(block, to)));
    }

    private static CompiledProgram Build(string source, string level = "-O1") => CompiledProgram.Build(source, new CompiledProgram.Options
    {
        ClangOptions = [level, "-fwrapv"],
        Triple = Clang.TripleAArch64,
        Link = static options => (options.AddressModel, options.ExportAllFunctions) = (AddressModel.Host, true),
    });

    /// <summary>A decoder that returns where its input ends, and goes on there: numbers of 7 bits a byte, so many of them that a first one says.</summary>
    private const string Decoder = """
        struct state { int at, left, shift; unsigned long number, sum; const unsigned char *in; int size; };
        #define BYTE(place) case place: if (s->size == 0) { s->at = place; goto save; } s->size--; byte = *s->in++;
        int run(struct state *s)
        {
            int left = s->left, shift = s->shift, result = 0;
            unsigned long number = s->number, sum = s->sum;
            unsigned char byte;
            switch (s->at)
            {
                case 0:
                BYTE(1)
                left = byte;
                while (left > 0)
                {
                    number = shift = 0;
                    do
                    {
                        BYTE(2)
                        number |= (unsigned long)(byte & 127) << shift;
                        shift += 7;
                    }
                    while (byte & 128);
                    if (number == 99)
                    {
                        BYTE(3)
                        number += byte;
                    }
                    sum = sum * 31 + number;
                    left--;
                }
                result = 1;
            }
        save:
            s->left = left; s->shift = shift; s->number = number; s->sum = sum;
            return result;
        }
        static struct state it;
        unsigned long decode(long in, int size, int step)
        {
            it = (struct state) { 0 };
            it.in = (const unsigned char *)in;
            for (int at = 0; ; at += step)
            {
                it.size = at + step > size ? size - at : step;
                if (run(&it)) return it.sum;
            }
        }
        """;

    [Fact]
    public void ADecoderThatGoesOnWhereItStoppedHasLoops()
    {
        var function = Load(Decoder);
        Assert.NotEqual(0, WaysAroundEntries(function));
        int loops = new Dominators(function).Loops().Count;
        Assert.InRange(Divide(function), 1, 2);
        Assert.InRange(new Dominators(function).Loops().Count, loops + 2, int.MaxValue);

        // And it decodes the same, however little it is given at a time
        byte[] input = [40, .. Enumerable.Range(0, 40).SelectMany(static i => i % 5 == 0 ? (byte[])[99, (byte)i] : i % 3 == 0 ? [(byte)(128 + i), (byte)(200 + i), (byte)i] : [(byte)i])];
        ulong expected = 0;
        for (int at = 1, left = input[0]; left > 0; left--)
        {
            ulong number = 0;
            for (int shift = 0; ; shift += 7)
            {
                number |= (ulong)(input[at] & 127) << shift;
                if (input[at++] < 128)
                {
                    break;
                }
            }

            expected = unchecked((expected * 31) + (number == 99 ? number + input[at++] : number));
        }

        using var program = Build(Decoder);
        unsafe
        {
            fixed (byte* bytes = input)
            {
                foreach (int step in (ReadOnlySpan<int>)[1, 2, 3, 7, 1000])
                {
                    Assert.Equal(expected, (ulong)program.Call<long>("decode", (long)bytes, input.Length, step));
                }
            }
        }
    }

    [Theory]
    [InlineData("-O1")]
    [InlineData("-O2")]
    public void WhatDuffsDeviceBeginsWithIsNoLongerInTheLoop(string level)
    {
        const string Source = """
            long run(long numbers, int count)
            {
                const long *p = (const long *)numbers;
                long sum = 0;
                int n = (count + 3) / 4;
                switch (count % 4)
                {
                    case 0: do { sum = sum * 3 + *p++;
                    case 3: sum = sum * 5 + *p++;
                    case 2: sum = sum * 7 + *p++;
                    case 1: sum = sum * 9 + *p++;
                    } while (--n > 0);
                }
                return sum;
            }
            """;
        var function = Load(Source, level: level);
        Assert.NotEqual(0, WaysAroundEntries(function));
        Assert.Equal(1, Divide(function));
        Assert.Equal(0, WaysAroundEntries(function));

        using var program = Build(Source, level);
        long[] numbers = [.. Enumerable.Range(1, 40).Select(static i => (long)i * i)];
        unsafe
        {
            fixed (long* p = numbers)
            {
                for (int count = 1; count <= numbers.Length; count++)
                {
                    long expected = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int left = (count - i) % 4;
                        expected = unchecked((expected * (left == 0 ? 3 : 11 - (2 * left))) + numbers[i]);
                    }

                    Assert.Equal(expected, program.Call<long>("run", (long)p, count));
                }
            }
        }
    }

    [Fact]
    public void AJumpGoesBackToTheCallThatSavedThePlace()
    {
        const string Source = """
            typedef __INTPTR_TYPE__ word;
            int setjmp(word *) __attribute__((returns_twice));
            void longjmp(word *, int) __attribute__((noreturn));
            static word buffer[32];
            __attribute__((noinline)) static void leave(long n) { if (n % 3 == 0) longjmp(buffer, 1); }
            long run(long n)
            {
                long sum = 0;
                switch (n & 3) { case 1: goto first; case 2: goto second; case 3: goto third; }
                do
                {
                    sum = sum * 3 + n;
                    first:
                    if (setjmp(buffer) == 0) { leave(n); sum += 1; } else { sum += 100; }
                    second:
                    sum = sum * 5 + 1;
                    third:
                    sum ^= n;
                }
                while (--n > 0);
                return sum;
            }
            """;
        Assert.Equal(1, Divide(Load(Source)));
        using var program = Build(Source);
        for (long n = 1; n < 20; n++)
        {
            long expected = 0;
            for (long left = n, skipped = n & 3; left > 0; left--, skipped = 0)
            {
                expected = skipped > 0 ? expected : (expected * 3) + left;
                expected = skipped > 1 ? expected : expected + (left % 3 == 0 ? 100 : 1);
                expected = (skipped > 2 ? expected : (expected * 5) + 1) ^ left;
            }

            Assert.Equal(expected, program.Call<long>("run", n));
        }
    }

    [Fact]
    public void ATestMayStandBetweenTheSwitchAndTheLoop()
    {
        const string Source = """
            long run(int at, long n)
            {
                long s = at;
                switch (at)
                {
                    case 1: s += 40; if (n > 7) goto middle; return s;
                    case 2: s *= 3; break;
                    case 3: return n;
                }
                do
                {
                    s = s * 3 + n;
                    middle:
                    s ^= n * n;
                }
                while (--n > 0);
                return s;
            }
            """;
        var function = Load(Source);
        Assert.NotEqual(0, WaysAroundEntries(function));
        Assert.Equal(1, Divide(function));
        Assert.Equal(0, WaysAroundEntries(function));

        using var program = Build(Source);
        for (int at = 0; at < 5; at++)
        {
            for (long n = 1; n < 12; n++)
            {
                long expected = at == 1 ? 41 : at == 2 ? 6 : at == 3 ? n : at;
                bool isInMiddle = at == 1;
                for (long left = at == 3 || (at == 1 && n <= 7) ? 0 : n; left > 0; left--, isInMiddle = false)
                {
                    expected = (isInMiddle ? expected : (expected * 3) + left) ^ (left * left);
                }

                Assert.Equal((at, n, expected), (at, n, program.Call<long>("run", at, n)));
            }
        }
    }

    [Fact]
    public void ResultsOfTwoValuesAreTakenApartWhereTheyAreMade()
    {
        // LLVM moves the `extractvalue` that gives the old word, or the product, out of the loop
        const string Source = """
            static unsigned word = 5;
            __attribute__((noinline)) int more(int x) { return x * 3 + 1; }
            __attribute__((noinline)) unsigned run(int state, unsigned n)
            {
                unsigned i = 0, seen;
                switch (state) { case 0: break; case 1: goto body; default: return 0; }
                for (;;)
                {
                    if (i >= n) return 1;
                    more(i);
                    body:
                    seen = i;
                    if (!__atomic_compare_exchange_n(&word, &seen, i + 9, 0, 5, 5) && i > 3) return seen * 3;
                    i++;
                }
            }
            __attribute__((noinline)) long multiply(int state, long n)
            {
                long i = n, sum = 1, product;
                switch (state) { case 0: break; case 1: goto body; default: return 0; }
                for (;;)
                {
                    if (i <= 0) return sum;
                    more(i);
                    body:
                    sum = sum * 1001 + i;
                    if (__builtin_mul_overflow(sum, i + 1000, &product) && i != 2) return product;
                    i--;
                }
            }
            void set(unsigned value) { word = value; }
            """;
        foreach (string name in (string[])["run", "multiply"])
        {
            var function = Load(Source, name);
            Assert.True(Array.Exists([.. function.Blocks.SelectMany(static block => block.Instructions)],
                static instruction => instruction is ExtractValueInst && ((Instruction)instruction.Operands[0]).Parent != instruction.Parent));
            Assert.Equal(1, Divide(function));
        }

        using var program = Build(Source);
        for (int state = 0; state < 3; state++)
        {
            for (int n = 0; n < 12; n++)
            {
                foreach (uint start in (ReadOnlySpan<uint>)[0, 3, 5, 9, 100])
                {
                    program.Call<object?>("set", (int)start);
                    Assert.Equal((state, n, start, Exchange(state, (uint)n, start)), (state, n, start, (uint)program.Call<int>("run", state, n)));
                }

                Assert.Equal((state, n, Multiply(state, n)), (state, n, program.Call<long>("multiply", state, (long)n)));
            }
        }

        static uint Exchange(int state, uint n, uint word)
        {
            for (uint i = 0; state < 2; i++, state = 0)
            {
                if (state == 0 && i >= n)
                {
                    return 1;
                }

                if (word == i)
                {
                    word = i + 9;
                }
                else if (i > 3)
                {
                    return word * 3;
                }
            }

            return 0;
        }

        static long Multiply(int state, long n)
        {
            long sum = 1;
            for (long i = n; state < 2; i--, state = 0)
            {
                if (state == 0 && i <= 0)
                {
                    return sum;
                }

                sum = unchecked((sum * 1001) + i);
                var product = (Int128)sum * (i + 1000);
                if (product != (long)product && i != 2)
                {
                    return (long)product;
                }
            }

            return 0;
        }
    }

    [Theory]
    // A loop with one entry
    [InlineData("long run(long n) { long s = 0; for (long i = 0; i < n; i++) { switch (i & 3) { case 0: s += work(i); break; case 1: s ^= i; } } return s; }")]
    // A condition that leads into the loop
    [InlineData("long run(long n) { long s = 0; if (n & 1) goto a; do { s += work(n); a: s = work(s) ^ n; } while (--n > 0); switch (n) { case 5: s++; case 6: s = work(s); case 7: s ^= 9; } return s; }")]
    // A way into the loop by the address of a block
    [InlineData("long run(long n) { static void *const to[] = { &&a, &&b }; long s = 0; if (n > 9) goto *to[n & 1]; do { a: s = work(s) + 1; b: s = work(s) ^ n; } while (--n > 0); return s; }")]
    public void OtherLoopsStayAsTheyAre(string source)
    {
        var function = Load($"long work(long);\n{source}");
        int blocks = function.Blocks.Count;
        Assert.Equal(0, Divide(function));
        Assert.Equal(blocks, function.Blocks.Count);
    }

    [Theory]
    [InlineData("indirectbr ptr %p, [label %start, label %middle]", 0)]
    [InlineData("br i1 %c, label %start, label %middle", 1)]
    public void AJumpToAnAddressIsNotLedElsewhere(string end, int divided)
    {
        // (no address of `middle` is taken, so the jump does not go there: optimizations leave such lists behind)
        var function = ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target triple = "aarch64-unknown-linux-musl"
            define i64 @run(i32 %at, ptr %p, i1 %c, i64 %n) {
            entry:
              switch i32 %at, label %other [ i32 1, label %start
                                             i32 2, label %middle ]
            other:
              {{end}}
            start:
              %i = phi i64 [ %n, %entry ], [ %n, %other ], [ %less, %middle ]
              %twice = mul i64 %i, 3
              br label %middle
            middle:
              %x = phi i64 [ 7, %entry ], [ 9, %other ], [ %twice, %start ]
              %less = sub i64 %x, 5
              %more = icmp sgt i64 %less, 0
              br i1 %more, label %start, label %end
            end:
              ret i64 %x
            }
            """), "jump.ll").Functions.Single();
        Assert.Equal(divided, Divide(function));
    }

    [Fact]
    public void ManyValuesThatManyWaysOutTakeCount()
    {
        // 40 values that each of 40 ways out of the loop takes may need 1,600 phis
        string source = $$"""
            long work(long);
            long run(long n)
            {
                {{string.Concat(Enumerable.Range(0, 40).Select(static i => $"long v{i} = {i}; "))}}
                switch (n & 3) { case 1: goto first; case 2: goto second; }
                do
                {
                    n = work(n);
                    first:
                    {{string.Concat(Enumerable.Range(0, 40).Select(static i => $"v{i} = work(n + {i}); if (v{i} == {i * 3}) goto end{i}; "))}}
                    second:
                    n = work(n);
                }
                while (n > 0);
                return n;
                {{string.Concat(Enumerable.Range(0, 40).Select(static i => $"end{i}: return work({i}) + {string.Join(" * 3 + ", Enumerable.Range(0, 40).Select(static k => $"v{k}"))};\n"))}}
            }
            """;
        var function = Load(source);
        int size = function.Blocks.Sum(static block => block.Instructions.Count);
        Assert.Equal(0, Divide(function, new MethodLimits { LocalReferences = (size * 2) + 600 }));
        Assert.Equal(1, Divide(function, new MethodLimits { LocalReferences = (size * 2) + 6_000 }));
    }

    [Fact]
    public void AFunctionDoesNotGrowPastWhatTheJitOptimizes()
    {
        string source = $$"""
            long work(long);
            long run(long n)
            {
                long s = 0;
                switch (n & 3) { case 1: goto first; case 2: goto second; case 3: goto third; }
                do
                {
                    s += work(n);
                    first:
                    s = work(s);
                    second:
                    s += 5;
                    third:
                    {{string.Concat(Enumerable.Repeat("s = work(s) ^ n;", 60))}}
                }
                while (--n > 0);
                return s;
            }
            """;
        var function = Load(source);
        int size = function.Blocks.Sum(static block => block.Instructions.Count);
        Assert.Equal(0, Divide(function, new MethodLimits { LocalReferences = size * 2 }));
        Assert.Equal(0, Divide(function, new MethodLimits { Blocks = function.Blocks.Count * 2 }));
        Assert.Equal(1, Divide(function, new MethodLimits { LocalReferences = size * 4 }));

        // (and no loop is copied that is so large itself)
        Assert.Equal(0, Divide(Load(source.Replace("(s) ^ n;", "(s) ^ n; s = work(s + 1) * 3; s = work(s + 2) - n; s = work(s + 3) + 7; s = work(s + 4) * n; s = work(s * 5) + 1; s = work(s * 6) - 2;"))));
    }

    /// <summary>Blocks with statements on a few variables, each of which goes to any others: most have loops with several entries, within each other.</summary>
    private sealed class RandomGraph
    {
        private const int Variables = 6;
        private readonly (int To, int A, int B, int Kind, int Number)[][] _statements;
        private readonly (int Kind, int A, int B, int[] Targets)[] _ends;

        public RandomGraph(int seed)
        {
            var random = new Random(seed);
            int count = random.Next(4, 14);
            _statements = [.. Enumerable.Range(0, count).Select(_ => Enumerable.Range(0, random.Next(0, 4))
                .Select(_ => (random.Next(Variables), random.Next(Variables), random.Next(Variables), random.Next(6), random.Next(1, 99))).ToArray())];

            // (the first goes to several, as a `switch` does that goes on where a function has stopped)
            _ends = [.. Enumerable.Range(0, count).Select(i => (i == 0 ? 2 : random.Next(4), random.Next(Variables), random.Next(Variables),
                Enumerable.Range(0, 4).Select(_ => random.Next(2) == 0 ? Math.Min(i + 1, count - 1) : random.Next(count)).ToArray()))];
        }

        public string Source()
        {
            var text = new StringBuilder("__attribute__((noinline)) long work(long v) { return v * 7 ^ v >> 9; }\nlong run(long v0, long v1, int left)\n{\nlong v2 = 2, v3 = 3, v4 = 4, v5 = 5, product;\n");
            for (int i = 0; i < _statements.Length; i++)
            {
                text.Append($"b{i}: if (--left < 0) goto end;\n");
                foreach (var (to, a, b, kind, number) in _statements[i])
                {
                    text.Append($"v{to} = ").Append(kind switch
                    {
                        0 => $"v{a} + v{b}",
                        1 => $"v{a} * {number} ^ v{b}",
                        2 => $"work(v{a})",
                        3 => $"v{a} - {number}",
                        4 => $"__builtin_mul_overflow(v{a}, v{b}, &product) ? {number} : product",
                        _ => $"v{a} < v{b} ? v{a} : {number}",
                    }).Append(";\n");
                }

                var (end, first, second, targets) = _ends[i];
                text.Append(end switch
                {
                    0 => $"goto b{targets[0]};\n",
                    1 => $"if (v{first} < v{second}) goto b{targets[0]}; goto b{targets[1]};\n",
                    2 => $"switch (v{first} & 3) {{ {string.Concat(targets.Select(static (target, k) => $"case {k}: goto b{target}; "))}}}\n",
                    _ => $"if (v{first} & 1) goto b{targets[0]}; goto b{targets[1]};\n",
                });
            }

            return text.Append("end: return v0 + v1 * 3 + v2 * 5 + v3 * 7 + v4 * 11 + v5 * 13;\n}\n").ToString();
        }

        public long Run(long first, long second, int left)
        {
            long[] v = [first, second, 2, 3, 4, 5];
            for (int at = 0; --left >= 0;)
            {
                foreach (var (to, a, b, kind, number) in _statements[at])
                {
                    v[to] = kind switch
                    {
                        0 => v[a] + v[b],
                        1 => (v[a] * number) ^ v[b],
                        2 => (v[a] * 7) ^ (v[a] >> 9),
                        3 => v[a] - number,
                        4 => (Int128)v[a] * v[b] is var product && product == (long)product ? (long)product : number,
                        _ => v[a] < v[b] ? v[a] : number,
                    };
                }

                var (end, x, y, targets) = _ends[at];
                at = targets[end switch { 0 => 0, 1 => v[x] < v[y] ? 0 : 1, 2 => (int)(v[x] & 3), _ => (v[x] & 1) != 0 ? 0 : 1 }];
            }

            return v[0] + (v[1] * 3) + (v[2] * 5) + (v[3] * 7) + (v[4] * 11) + (v[5] * 13);
        }
    }

    [Fact]
    public void RandomGraphsComputeTheSame()
    {
        int divided = 0;
        for (int seed = 0; seed < 120; seed++)
        {
            var function = Load(new RandomGraph(seed).Source(), level: seed % 2 == 0 ? "-O1" : "-O2");
            divided += Divide(function);
        }

        Assert.InRange(divided, 20, int.MaxValue);
        for (int seed = 0; seed < 50; seed++)
        {
            var graph = new RandomGraph(seed);
            using var program = Build(graph.Source(), seed % 2 == 0 ? "-O1" : "-O2");
            for (int round = 0; round < 40; round++)
            {
                Assert.Equal((seed, round, graph.Run(round * 77, round - 9, round * 5)), (seed, round, program.Call<long>("run", (long)round * 77, (long)round - 9, round * 5)));
            }
        }
    }
}
