using System.Reflection;
using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A function whose method would be more than the JIT optimizes is compiled as several methods: the blocks that one
/// block leads to and no other are a method that the function's method calls. With limits that small functions
/// are past, the programs are made of such methods, and do what they did as one method each: whatever the parts
/// are, with values in locals that are shared or each in its own, and with pointers of either width.
/// </summary>
public class MethodPartTests
{
    public static TheoryData<string, string, string, bool> Programs()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (string program in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Programs"), "*.c").Select(static file => Path.GetFileName(file)!).Order(StringComparer.Ordinal))
        {
            foreach (string triple in new[] { Clang.Triple, Clang.Triple32 })
            {
                data.Add(program, "-O0", triple, true);
                data.Add(program, "-O2", triple, true);
            }

            data.Add(program, "-O1", Clang.Triple32, false);
        }

        // (structures and variable arguments that are rewritten before the function is taken apart)
        foreach (string program in new[] { "structs.c", "varargs.c", "tail_calls.c" })
        {
            data.Add(program, "-O0", Clang.TripleAArch64, true);
            data.Add(program, "-O2", Clang.TripleAArch64, true);
        }

        return data;
    }

    private static CompiledProgram Build(
        string program, string level, string triple, bool shareLocals, int instructions, Linker.AddressModel model = Linker.AddressModel.Isolated)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        return Build(File.ReadAllText(path), ConformanceTests.OptionsFor(program, triple, level), triple, shareLocals, instructions, model);
    }

    private static CompiledProgram Build(
        string source, string[] clangOptions, string triple, bool shareLocals, int instructions, Linker.AddressModel model)
    {
        return CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = clangOptions,
            Triple = triple,
            Link = options => options.AddressModel = model,
            Compile = options =>
            {
                options.ShareLocals = shareLocals;
                options.MethodLimits.Instructions = instructions;
                options.MethodLimits.LocalReferences = instructions / 2;
                options.MethodLimits.Blocks = instructions / 5;
                options.MethodLimits.CodeSize = instructions * 4;
                options.MethodLimits.SmallestPart = 12;
                options.ImportBindings["env"] =
                    new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!);
            },
        });
    }

    private static long[] Run(CompiledProgram program)
    {
        ConformanceHost.Take();
        program.Call("run");
        return [.. ConformanceHost.Take()];
    }

    private static int Parts(CompiledProgram program) => PartsOf(program).Length;

    /// <summary>The methods that are parts of functions: they have the function's name and a number.</summary>
    private static MethodInfo[] PartsOf(CompiledProgram program) =>
        [.. program.Assembly.GetTypes()
            .SelectMany(static type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(static method => method.Name.Contains('$', StringComparison.Ordinal))];

    [Theory]
    [MemberData(nameof(Programs))]
    public void RunsTheSameInParts(string program, string level, string triple, bool shareLocals)
    {
        using var whole = Build(program, level, triple, shareLocals, instructions: 20_000);
        long[] expected = Run(whole);
        Assert.Equal(0, Parts(whole));
        foreach (int instructions in new[] { 1500, 1000, 800, 500 })
        {
            using var parted = Build(program, level, triple, shareLocals, instructions);
            Assert.Equal(expected, Run(parted));
        }
    }

    /// <summary>With addresses of the host: what a part is handed is the place of the program's data, and no mask.</summary>
    [Theory]
    [InlineData("dispatch.c", "-O0", 1000)]
    [InlineData("dispatch.c", "-O2", 800)]
    [InlineData("relocations.c", "-O0", 800)]
    [InlineData("relocations.c", "-O2", 700)]
    [InlineData("variable_frames.c", "-O0", 1400)]
    [InlineData("variable_frames.c", "-O2", 1200)]
    public void RunsTheSameInPartsWithAddressesOfTheHost(string program, string level, int instructions)
    {
        using var whole = Build(program, level, Clang.Triple, shareLocals: true, instructions: 20_000, Linker.AddressModel.Host);
        long[] expected = Run(whole);
        Assert.Equal(0, Parts(whole));
        using var parted = Build(program, level, Clang.Triple, shareLocals: true, instructions, Linker.AddressModel.Host);
        Assert.NotEqual(0, Parts(parted));
        Assert.Equal(expected, Run(parted));
    }

    [Fact]
    public void AFunctionPastTheLimitsIsSeveralMethods()
    {
        // The loop of dispatch.c: of its long cases as many are methods as are needed, and it is called as it was
        foreach (var (level, instructions) in new[] { ("-O0", 1000), ("-O2", 800) })
        {
            using var parted = Build("dispatch.c", level, Clang.Triple32, shareLocals: true, instructions);
            Assert.NotEqual(0, Parts(parted));
        }

        // One whose frame has a size that is known only when it runs is no other in this
        using var variable = Build("variable_frames.c", "-O2", Clang.Triple32, shareLocals: true, instructions: 1000);
        Assert.NotEqual(0, Parts(variable));
    }

    [Fact]
    public void APartIsHandedOnlyTheOffsetsThatItReads()
    {
        // Each case goes through pointers of its own, several times each, and the offset of such a pointer is kept in a local.
        // Handed to the parts and back whatever it holds, those locals are most of the code of a large function's own method
        string cases = string.Concat(Enumerable.Range(0, 24).Select(static k => $$"""
            case {{k}}: {
                struct node *p = n->to[{{k % 5}}], *q = p->to[{{(k + 2) % 5}}], *r = q->to[{{k % 3}}];
                p->a += q->b * {{k + 3}}; q->c ^= p->d + r->a; r->d -= q->a; p->b = r->c + {{k}}; q->d += p->c; r->b ^= p->a;
                if (r->a & {{(k % 7) + 1}}) { r->c += q->c; q->b--; p->d ^= r->d; } else { p->c = q->a + r->b; }
                n = {{(k % 2 == 0 ? "q" : "r")}}; sum += p->a ^ q->c ^ r->d; op = (op * 13 + 7) % 24;
                break;
            }
            """));
        string source = $$"""
            struct node { struct node *to[5]; int a, b, c, d; };
            static struct node nodes[32];
            __attribute__((noinline)) static long long walk(struct node *n, int op, int times)
            {
                long long sum = 0;
                while (times-- > 0) switch (op) { {{cases}} }
                return sum;
            }
            __attribute__((visibility("default"))) long long run(void)
            {
                for (int i = 0; i < 32; i++)
                {
                    nodes[i] = (struct node) { .a = i, .b = i * 3, .c = i * 5, .d = i * 7 };
                    for (int k = 0; k < 5; k++) nodes[i].to[k] = &nodes[(i * (2 * k + 3) + k) % 32];
                }
                return walk(nodes, 3, 5000);
            }
            """;
        foreach (string triple in new[] { Clang.Triple, Clang.TripleAArch64 })
        {
            using var whole = Build(source, ["-O2"], triple, shareLocals: true, instructions: 20_000, Linker.AddressModel.Isolated);
            using var parted = Build(source, ["-O2"], triple, shareLocals: true, instructions: 1200, Linker.AddressModel.Isolated);
            Assert.Equal(whole.Call("run"), parted.Call("run"));
            var parts = PartsOf(parted);
            Assert.NotEmpty(parts);

            // The node, the place and the mask of the memory, and the node's offset: none of the case's own three pointers
            Assert.All(parts, static part => Assert.InRange(part.GetParameters().Length, 1, 5));
        }
    }

    private static string Mixing(int from, int count) => string.Concat(Enumerable.Range(from, count).Select(static k => $$"""
        { unsigned a = x[{{k % 5}}] * {{k + 3}}, b = x[{{(k + 1) % 5}}] ^ a, c = b >> {{(k % 7) + 1}}, d = c * a + b; x[{{k % 5}}] += d; x[{{(k + 2) % 5}}] ^= c;
          if (d & 1) x[{{(k + 3) % 5}}] -= b; else x[{{(k + 4) % 5}}] += a ^ c; }
        """));

    [Fact]
    public void APartIsHandedTheOffsetsThatItReadsByOtherThanLoadsAndStores()
    {
        // The offset of the pointer is kept before the switch, and each part goes through it once: only one of them by a store
        string[] uses =
        [
            "__builtin_memset(p, 7, n);",
            "__builtin_memset(p + 0, op, 16);",
            "__builtin_memcpy(p + 32, p, n);",
            "__builtin_memmove(p, p + 8, n);",
            "__atomic_fetch_add((int *)p, 5, __ATOMIC_SEQ_CST);",
            "x[0] ^= __atomic_exchange_n((int *)p, 9, __ATOMIC_SEQ_CST);",
            "{ int old = 9; x[1] += __atomic_compare_exchange_n((int *)p, &old, 11, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST); }",
            "x[2] += __atomic_load_n((int *)p, __ATOMIC_SEQ_CST);",
            "__atomic_store_n((int *)p, op, __ATOMIC_SEQ_CST);",
            "*p = 3;",
        ];
        string cases = string.Concat(uses.Select(static (use, k) => $"case {k}: {Mixing(k * 9, 9)} {use} break;\n"));
        string source = $$"""
            static char bytes[64] __attribute__((aligned(8)));
            __attribute__((noinline)) static unsigned f(int op, char *volatile *slot, long n, unsigned x0)
            {
                unsigned x[5] = { x0, x0 * 3, x0 + 9, x0 ^ 77, 5 };
                char *p = *slot;
                *(volatile char *)p += 1; *(volatile char *)p += 2;
                switch (op) { {{cases}} }
                return x[0] ^ x[1] ^ x[2] ^ x[3] ^ x[4];
            }
            __attribute__((visibility("default"))) long long run(int op)
            {
                char *volatile place = bytes;
                for (int i = 0; i < 64; i++) bytes[i] = i * 5 + 1;
                unsigned long long hash = f(op, &place, 24, op * 77);
                for (int i = 0; i < 64; i++) hash = hash * 31 + bytes[i];
                return hash;
            }
            """;
        foreach (string triple in new[] { Clang.TripleAArch64, Clang.Triple })
        {
            using var whole = Build(source, ["-O1"], triple, shareLocals: true, instructions: 20_000, Linker.AddressModel.Isolated);
            using var parted = Build(source, ["-O1"], triple, shareLocals: true, instructions: 1400, Linker.AddressModel.Isolated);
            Assert.True(Parts(parted) >= uses.Length / 2, $"{Parts(parted)} parts for {triple}");
            for (int op = 0; op < uses.Length; op++)
            {
                Assert.Equal((op, whole.Call("run", op)), (op, parted.Call("run", op)));
            }
        }
    }

    [Fact]
    public void WhatRunsLeastIsAPart()
    {
        // Three ways of a loop of one size: the one that the program calls unlikely is a method, and so is what follows the loop, but
        // not the other two. Each is known by a number that no other has
        static string Way(int number) => $"{Mixing(number, 9)} x[0] += {0x5A5A0000 + number};";
        string source = $$"""
            __attribute__((noinline)) static unsigned f(const unsigned char *p, int n, unsigned *x)
            {
                for (int i = 0; i < n; i++)
                {
                    if (__builtin_expect(p[i] == 9, 0)) { {{Way(1)}} }
                    else if (p[i] & 1) { {{Way(2)}} }
                    else { {{Way(3)}} }
                }
                if (x[1] & 1) { {{Way(4)}} }
                return x[0] ^ x[1] ^ x[2] ^ x[3] ^ x[4];
            }
            __attribute__((visibility("default"))) long long run(void)
            {
                unsigned x[5] = { 1, 20, 300, 4000, 50000 };
                return f((const unsigned char *)"\1\2\11\3\4", 5, x);
            }
            """;
        foreach (string triple in new[] { Clang.Triple, Clang.TripleAArch64 })
        {
            using var whole = Build(source, ["-O1"], triple, shareLocals: true, instructions: 20_000, Linker.AddressModel.Isolated);
            using var parted = Build(source, ["-O1"], triple, shareLocals: true, instructions: 1650, Linker.AddressModel.Isolated);
            Assert.Equal(whole.Call("run"), parted.Call("run"));
            byte[][] parts = [.. PartsOf(parted).Select(static part => part.GetMethodBody()!.GetILAsByteArray()!)];
            Assert.Equal([1, 4], Enumerable.Range(1, 4).Where(way => parts.Any(part => part.AsSpan().IndexOf(BitConverter.GetBytes(0x5A5A0000 + way)) >= 0)));
        }
    }

    [Fact]
    public void APartIsHandedOnlyTheArgumentsThatItReads()
    {
        // Case k reads the argument of its number alone, besides the array. (With addresses of the host there is no more to hand over)
        string cases = string.Concat(Enumerable.Range(0, 12).Select(static k => $"case {k}: {Mixing(k * 9, 9)} x[{k % 5}] += a{k % 6}; break;\n"));
        string source = $$"""
            __attribute__((noinline)) static unsigned f(int op, unsigned *x, int a0, int a1, int a2, int a3, int a4, int a5)
            {
                switch (op) { {{cases}} }
                return x[0] ^ x[1] ^ x[2] ^ x[3] ^ x[4];
            }
            __attribute__((visibility("default"))) long long run(int op)
            {
                unsigned x[5] = { 1, 20, 300, 4000, 50000 };
                return f(op, x, op, op * 3, op * 5, op * 7, op * 9, op * 11);
            }
            """;
        using var whole = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions: 20_000, Linker.AddressModel.Host);
        using var parted = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions: 1000, Linker.AddressModel.Host);
        for (int op = 0; op < 12; op++)
        {
            Assert.Equal((op, whole.Call("run", op)), (op, parted.Call("run", op)));
        }

        var parts = PartsOf(parted);
        Assert.True(parts.Length >= 6, $"{parts.Length} parts");
        Assert.All(parts, static part => Assert.InRange(part.GetParameters().Length, 1, 3));
    }

    /// <summary>What the parts hand over are many numbers of 32 bits, and vectors of any width between them.</summary>
    [Theory]
    [InlineData(16, 4000)]
    [InlineData(32, 4500)]
    [InlineData(64, 8000)]
    public void TheFrameHasRoomForAllThatIsHandedOver(int bytes, int instructions)
    {
        const int Values = 120;
        string declared = string.Concat(Enumerable.Range(0, Values).Select(static k => $"unsigned a{k} = x[{k % 5}] + {k}; v w{k} = first + {k};"));
        string cases = string.Concat(Enumerable.Range(0, 24).Select(static k => $"case {k}: {Mixing(k * 3, 3)} " +
            string.Concat(Enumerable.Range(k * 5, 5).Select(static i => $"a{i} ^= x[{i % 5}]; w{i} ^= first * a{i};")) + "break;\n"));
        string sums = string.Concat(Enumerable.Range(0, Values).Select(static k => $"sum = sum * 31 + a{k}; all = all * 7 + w{k};"));
        string source = $$"""
            typedef unsigned v __attribute__((vector_size({{bytes}})));
            static v from[2];
            __attribute__((noinline)) static unsigned f(int op, int times, const v *values, unsigned *x)
            {
                v first = *values, all = first;
                unsigned sum = 0;
                {{declared}}
                while (times-- > 0) switch (op) { {{cases}} }
                {{sums}}
                for (int i = 0; i < {{bytes / 4}}; i++) sum = sum * 31 + all[i];
                return sum;
            }
            __attribute__((visibility("default"))) long long run(int op)
            {
                unsigned x[5] = { 1, 20, 300, 4000, 50000 };
                for (int i = 0; i < {{bytes / 4}}; i++) from[1][i] = i * 77 + 5;
                return f(op, 3, &from[1], x);
            }
            """;
        using var whole = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions: 20_000, Linker.AddressModel.Isolated);
        using var parted = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions, Linker.AddressModel.Isolated);
        Assert.NotEqual(0, Parts(parted));
        for (int op = 0; op < 24; op++)
        {
            Assert.Equal((op, whole.Call("run", op)), (op, parted.Call("run", op)));
        }
    }

    /// <summary>
    /// A vector of truths that a part returns: whatever compared the elements, what the function gives has its elements by as many
    /// bytes as the caller takes them for.
    /// </summary>
    [Theory]
    [InlineData(2, "i64", "icmp ne")]
    [InlineData(4, "i32", "icmp ne")]
    [InlineData(8, "i16", "icmp ne")]
    [InlineData(16, "i8", "icmp ne")]
    [InlineData(2, "double", "fcmp une")]
    [InlineData(4, "float", "fcmp une")]
    [InlineData(8, "i32", "icmp ne")]
    public void TheResultsOfAComparisonAreReturnedFromAPart(int count, string element, string compare)
    {
        const int Cases = 12;
        string type = $"<{count} x {element}>", truths = $"<{count} x i1>", numbers = $"<{count} x i32>";
        bool isPoint = element is "double" or "float";
        string All(Func<int, int> number) => $"<{string.Join(", ", Enumerable.Range(0, count).Select(i => $"{element} {number(i)}{(isPoint ? ".0" : "")}"))}>";
        string blocks = string.Concat(Enumerable.Range(0, Cases).Select(k =>
        {
            var steps = Enumerable.Range(0, 40).Select(i => $"""
                  %l{k}.{i} = load volatile i32, ptr %x
                  %m{k}.{i} = mul i32 %l{k}.{i}, {(k * 40) + i + 3}
                  store volatile i32 %m{k}.{i}, ptr %x

                """);
            return $"b{k}:\n{string.Concat(steps)}  %c{k} = {compare} {type} %a, %b\n  ret {truths} %c{k}\n";
        }));
        string source = $$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            @x = internal global i32 1
            define {{truths}} @f(i32 %op, {{type}} %a, {{type}} %b, ptr %x) noinline {
              switch i32 %op, label %b0 [{{string.Concat(Enumerable.Range(1, Cases - 1).Select(static k => $" i32 {k}, label %b{k}"))}} ]
            {{blocks}}
            }
            define i32 @run(i32 %op, i32 %place) {
              %a = load volatile {{type}}, ptr @from
              %c = call {{truths}} @f(i32 %op, {{type}} %a, {{type}} {{All(static i => i % 3 == 1 ? 9 : i)}}, ptr @x)
              %n = sext {{truths}} %c to {{numbers}}
              %e = extractelement {{numbers}} %n, i32 %place
              ret i32 %e
            }
            @from = internal global {{type}} {{All(static i => i)}}
            """;
        using var parted = CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(source), "truths.ll")], new CompiledProgram.Options
        {
            Compile = static options =>
            {
                options.MethodLimits.Instructions = 1000;
                options.MethodLimits.SmallestPart = 12;
            },
        });
        Assert.True(Parts(parted) >= 4, $"{Parts(parted)} parts");
        for (int op = 0; op < Cases; op++)
        {
            for (int place = 0; place < count; place++)
            {
                Assert.Equal((op, place, place % 3 == 1 ? -1 : 0), (op, place, parted.Call<int>("run", op, place)));
            }
        }
    }

    [Fact]
    public void TheAddressOfTheFrameIsGoodAfterThePartThatTookIt()
    {
        // (it is a place that holds zero, as where a chain of frames ends, and in the function's frame, which is above those of what
        // the function calls)
        string cases = string.Concat(Enumerable.Range(0, 8).Select(static k =>
            $"case {k}: {Mixing(k * 9, 9)} {(k == 5 ? "kept = __builtin_frame_address(0);" : "")} break;\n"));
        string source = $$"""
            __attribute__((noinline)) static long scribble(int depth)
            {
                volatile long places[64];
                for (int i = 0; i < 64; i++) places[i] = -1 - i;
                return depth > 0 ? scribble(depth - 1) + places[depth] : places[0];
            }
            __attribute__((noinline)) static long long f(int op, unsigned *x)
            {
                void *volatile kept = 0;
                volatile char own[16];
                own[op] = 1;
                switch (op) { {{cases}} }
                long scribbled = scribble(6);
                void *volatile *frame = kept;
                return frame == 0 ? 1 : *frame != 0 ? 2 : scribbled == 0 ? 3 : (char *)frame < (char *)own ? 4 : 5;
            }
            __attribute__((visibility("default"))) long long run(int op)
            {
                unsigned x[5] = { 1, 20, 300, 4000, 50000 };
                return f(op, x);
            }
            """;
        using var parted = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions: 1400, Linker.AddressModel.Host);
        Assert.True(Parts(parted) >= 4, $"{Parts(parted)} parts");
        Assert.Equal(1L, parted.Call("run", 3));
        Assert.Equal(5L, parted.Call("run", 5));
    }

    /// <summary>
    /// A function of random statements, with branches, loops, switches, jumps to its end and returns among each other, on values
    /// of several types. The parts of it begin and end anywhere, and return in many ways, with other values of the same variables.
    /// </summary>
    private sealed class RandomFunction(int seed)
    {
        private const int Numbers = 7;
        private readonly Random _random = new(seed);
        private int _loops;

        private string Number() => _random.Next(6) switch
        {
            0 => $"{_random.Next(-9, 99)}L",
            1 => $"p{_random.Next(6)}",
            _ => $"n{_random.Next(Numbers)}",
        };

        private string Expression() => _random.Next(9) switch
        {
            0 => Number(),
            1 => $"({Number()} ^ {Number()})",
            2 => $"({Number()} * {_random.Next(3, 77)} + {Number()})",
            3 => $"(long)((unsigned long){Number()} >> {_random.Next(1, 40)})",
            4 => $"m[{Number()} & 15]",
            5 => $"work({Number()})",
            6 => $"(int)({Number()} - {Number()})",
            7 => $"(long)(r{_random.Next(2)} * 8)",
            _ => $"({Number()} < {Number()} ? {Number()} : {Number()})",
        };

        private string Block(int depth, bool isInLoop, int statements)
        {
            var text = new StringBuilder("{ ");
            for (int i = 0; i < statements; i++)
            {
                text.Append(Statement(depth, isInLoop)).Append('\n');
            }

            return text.Append('}').ToString();
        }

        private string Statement(int depth, bool isInLoop)
        {
            int kind = _random.Next(depth > 0 ? 19 : 11);
            return kind switch
            {
                <= 5 => $"n{_random.Next(Numbers)} {(_random.Next(2) == 0 ? "=" : "+=")} {Expression()};",
                6 => $"m[{Number()} & 15] = {Expression()};",
                7 => $"r{_random.Next(2)} = r{_random.Next(2)} * 0.5 + (double)(short){Number()};",
                8 => $"w = w * 3 + (four) {{ (int){Number()}, 1, (int){Number()}, 7 }};",
                9 => $"n{_random.Next(Numbers)} = {_random.Next(100)};",
                10 => _random.Next(8) switch { 0 => $"if ({Condition()}) return {Number()};", 1 => $"if ({Condition()}) goto done;", < 5 when isInLoop => $"if ({Condition()}) {(_random.Next(2) == 0 ? "break" : "continue")};", _ => $"n0 ^= w[{_random.Next(4)}];" },
                <= 14 => $"if ({Condition()}) {Block(depth - 1, isInLoop, _random.Next(1, 6))} else {Block(depth - 1, isInLoop, _random.Next(0, 5))}",
                <= 16 => $"for (int i{++_loops} = 0; i{_loops} < {_random.Next(1, 7)}; i{_loops}++) {Block(depth - 1, true, _random.Next(1, 6))}",
                _ => $"switch ({Number()} & 7) {{ {string.Concat(Enumerable.Range(0, 7).Select(k => $"case {k}: {Block(depth - 1, isInLoop: false, _random.Next(1, 5))} {(_random.Next(4) == 0 ? "" : "break;")}\n"))} }}",
            };
        }

        private string Condition()
        {
            string condition = _random.Next(3) switch { 0 => $"{Number()} & {1 << _random.Next(5)}", 1 => $"{Number()} < {Number()}", _ => $"r{_random.Next(2)} > {_random.Next(50)}" };
            return _random.Next(3) == 0 ? $"__builtin_expect(!!({condition}), {_random.Next(2)})" : condition;
        }

        public string Source() => $$"""
            typedef int four __attribute__((vector_size(16)));
            static long count, m[16];
            __attribute__((noinline)) static long work(long value) { return value * 7 + ++count; }
            __attribute__((noinline)) static long f(long p0, long p1, long p2, long p3, long p4, long p5)
            {
                long {{string.Join(", ", Enumerable.Range(0, Numbers).Select(static i => $"n{i} = p{i % 6} + {i}"))}};
                double r0 = 1, r1 = p2 & 63;
                four w = { 1, 2, 3, 4 };
                {{Block(3, isInLoop: false, 12)}}
                done:
                {{string.Concat(Enumerable.Range(1, Numbers - 1).Select(static i => $"n0 = n0 * 31 + n{i};\n"))}}
                return n0 ^ (long)(r0 + r1) ^ w[0] ^ ((long)w[2] << 20);
            }
            __attribute__((visibility("default"))) long long run(int round)
            {
                unsigned long x = round * 0x9E3779B97F4A7C15ul + 1, hash = 0;
                count = 0;
                for (int i = 0; i < 16; i++) m[i] = (x *= 0xD1342543DE82EF95ul) >> 40;
                for (int i = 0; i < 4; i++) hash = hash * 31 + f(x >> 50, x >> 3, i, x >> 60, round, (int)x);
                for (int i = 0; i < 16; i++) hash = hash * 31 + m[i];
                return hash * 31 + count;
            }
            """;
    }

    public static TheoryData<int, string, string, bool> RandomFunctions()
    {
        var data = new TheoryData<int, string, string, bool>();

        // (the last six had wrong results while a part could assign one variable of an edge before it read another)
        foreach (int seed in (IEnumerable<int>)[.. Enumerable.Range(0, 16), 281, 466, 473, 666, 849, 881])
        {
            data.Add(seed, seed % 4 == 0 ? "-O0" : seed % 4 == 1 ? "-O2" : "-O1", seed % 3 == 0 ? Clang.Triple : Clang.TripleAArch64, seed % 5 != 0);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RandomFunctions))]
    public void RandomFunctionsRunTheSameInParts(int seed, string level, string triple, bool shareLocals)
    {
        string source = new RandomFunction(seed).Source();
        var model = seed % 2 == 0 ? Linker.AddressModel.Host : Linker.AddressModel.Isolated;
        using var whole = Build(source, [level], triple, shareLocals, instructions: 1_000_000, model);
        Assert.Equal(0, Parts(whole));
        long[] expected = [.. Enumerable.Range(0, 20).Select(round => (long)whole.Call("run", round)!)];
        int most = 0;
        int size = whole.Assembly.GetTypes().Max(static type => type.GetMethod("f", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethodBody()!.GetILAsByteArray()!.Length ?? 0);
        foreach (int instructions in new[] { size / 3, size / 4, size / 6, size / 9 })
        {
            using var parted = Build(source, [level], triple, shareLocals, instructions, model);
            most = Math.Max(most, Parts(parted));
            Assert.Equal(expected, Enumerable.Range(0, 20).Select(round => (long)parted.Call("run", round)!));
        }

        // (where each value has a local of its own, that of any may be needed anywhere, and the parts can hand over more than they save)
        Assert.True(most > 0 || !shareLocals);
    }

    /// <summary>
    /// Blocks each of which leads to all the rest: no part of them is the most that fits but the last ones, and what is before
    /// those is still too much. One thing here is reached from everywhere (what counts an error), and so are the starts of loops.
    /// </summary>
    [Theory]
    [InlineData(Linker.AddressModel.Isolated)]
    [InlineData(Linker.AddressModel.Host)]
    public void AChainOfBlocksIsSeveralMethods(Linker.AddressModel model)
    {
        var steps = Enumerable.Range(1, 40).Select(static i => $$"""
                if ((x ^ {{i}}) % 5 == 1) { y += x * {{i}}; table[y & 15] ^= x; } else x -= y >> {{(i % 7) + 1}};
                if (y % 97 == {{i}}) goto odd;
                {{(i % 8 == 0 ? $"for (int i = 0; i < (int)(x & 7); i++) {{ y = y * 31 + table[i]; if (y % 89 == {i}) goto odd; }}" : "")}}
            """);
        string source = $$"""
            static unsigned table[16];
            unsigned run(unsigned x, unsigned y)
            {
                for (int turn = 0; turn < 3; turn++)
                {
            {{string.Join('\n', steps)}}
                    continue;
            odd:
                    y ^= x * 77 + turn;
                    table[turn] += y;
                }
                return x ^ y;
            }
            """;
        CompiledProgram Build(int instructions) => CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Link = options => options.AddressModel = model,
            Compile = options =>
            {
                options.MethodLimits.Instructions = instructions;
                options.MethodLimits.SmallestPart = 12;
            },
        });
        using var whole = Build(20_000);
        Assert.Equal(0, Parts(whole));
        using var parted = Build(1200);
        Assert.InRange(Parts(parted), 2, 8);
        for (int i = 0; i < 300; i++)
        {
            Assert.Equal(whole.Call<int>("run", i * 7919, i), parted.Call<int>("run", i * 7919, i));
        }
    }
}
