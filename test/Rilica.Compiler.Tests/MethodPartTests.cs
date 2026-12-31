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
        string source, string[] clangOptions, string triple, bool shareLocals, int instructions, Linker.AddressModel model, double? inlinedParts = null)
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
                options.MethodLimits.InlinedParts = inlinedParts ?? options.MethodLimits.InlinedParts;

                // (whole functions are so whatever helpers they have)
                options.MethodLimits.Locals = instructions == 20_000 ? 1_000_000 : options.MethodLimits.Locals;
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

    /// <summary>
    /// What a part does not name is neither handed to it nor among its locals, the function's first local no more than the others: many values here
    /// live from the function's start to its end, and the cases read none of them.
    /// </summary>
    [Fact]
    public void APartHasOnlyTheLocalsThatItNames()
    {
        string cases = string.Concat(Enumerable.Range(0, 12).Select(static k => $"case {k}: {Mixing(k * 9, 9)} break;\n"));
        string kept = string.Concat(Enumerable.Range(0, 20).Select(static k => $"unsigned k{k} = *any;\n"));
        string source = $$"""
            __attribute__((noinline)) static unsigned f(int op, unsigned *x, const volatile unsigned *any)
            {
                {{kept}}
                switch (op) { {{cases}} }
                return x[0] ^ x[1] ^ x[2] ^ x[3] ^ x[4] {{string.Concat(Enumerable.Range(0, 20).Select(static k => $" ^ (k{k} >> {k % 9})"))}};
            }
            __attribute__((visibility("default"))) long long run(int op)
            {
                unsigned x[5] = { 1, 20, 300, 4000, 50000 };
                volatile unsigned any = 12345;
                return f(op, x, &any);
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
        int locals = LocalsOf(parted.Type("F0").GetMethod("f")!);
        Assert.True(locals > 20, $"{locals} locals");
        Assert.All(parts, part => Assert.InRange(LocalsOf(part), 1, locals - 20));

        // (the array alone)
        Assert.All(parts, static part => Assert.Single(part.GetParameters()));

        static int LocalsOf(MethodInfo method) => method.GetMethodBody()!.LocalVariables.Count;
    }

    /// <summary>
    /// The JIT is told to put the parts into the function's method again as long as that is no more than some times what it optimizes, those that run
    /// most often before the others, and they are called in that order.
    /// </summary>
    [Fact]
    public void ThePartsThatRunMostOftenAreInlinedAgain()
    {
        // The two ways of a loop, one of them unlikely, and what comes after the loop: each a part of its own, or several
        static string Way(int number) => $"{Mixing(number, 5)} x[0] += {0x5A5A0000 + number};";
        string source = $$"""
            __attribute__((noinline)) static unsigned f(const unsigned char *p, int n, unsigned *x)
            {
                if (n & 1) { {{Way(1)}} }
                for (int i = 0; i < n; i++)
                {
                    if (__builtin_expect(p[i] == 9, 0)) { {{Way(2)}} }
                    else if (p[i] & 1) { {{Way(3)}} }
                    else { {{Way(4)}} }
                }
                return x[0] ^ x[1] ^ x[2] ^ x[3] ^ x[4];
            }
            __attribute__((visibility("default"))) long long run(void)
            {
                unsigned x[5] = { 1, 20, 300, 4000, 50000 };
                return f((const unsigned char *)"\1\2\11\3\4", 5, x);
            }
            """;
        using var whole = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions: 20_000, Linker.AddressModel.Host);
        long expected = (long)whole.Call("run")!;
        int before = 0;
        foreach (double times in new[] { 0, 1.5, 2, 3, 100 })
        {
            using var parted = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions: 400, Linker.AddressModel.Host, times);
            Assert.Equal(expected, parted.Call("run"));
            var called = MethodCode.MethodsOf(parted, "f").Where(static method => method.Name.Contains('$', StringComparison.Ordinal)).ToArray();
            Assert.Equal(Parts(parted), called.Length);

            // (parts without a number are what is before the ways, or between them)
            int[] ways = [.. called.Select(WayOf).Where(static way => way != 0)];
            Assert.Equal([1, 2], ways[^2..]);
            Assert.Equal([3, 4], ways[..^2].Order());

            int[] inlined = [.. called.Where(IsInlined).Select(WayOf)];
            Assert.Equal(times > 1, inlined.Any(static way => way > 2));
            Assert.Equal(times == 100, inlined.Contains(2));
            Assert.InRange(inlined.Length, before, times == 100 ? called.Length : called.Length - 1);
            before = inlined.Length;
        }

        Assert.True(before >= 4, $"{before} parts");

        static bool IsInlined(MethodBase part)
        {
            var how = part.MethodImplementationFlags & (MethodImplAttributes.AggressiveInlining | MethodImplAttributes.NoInlining);
            Assert.True(how is MethodImplAttributes.AggressiveInlining or MethodImplAttributes.NoInlining, $"{part.Name}: {how}");
            return how == MethodImplAttributes.AggressiveInlining;
        }

        static int WayOf(MethodBase part)
        {
            byte[] code = part.GetMethodBody()!.GetILAsByteArray()!;
            return Enumerable.Range(1, 4).FirstOrDefault(way => code.AsSpan().IndexOf(BitConverter.GetBytes(0x5A5A0000 + way)) >= 0);
        }
    }

    /// <summary>
    /// None of a function's parts that calls itself, by way of others or not, which is entered as often as it does something and has a frame for each
    /// time: they are methods of their own, in the order of the source. A function that only calls one that does is as any other.
    /// </summary>
    [Theory]
    [InlineData("return n > 9 ? n : 1;", "f(p, n - 3, x)", false)]
    [InlineData("return f(p, n, x) + 1;", "g(p, n - 3, x)", false)]
    [InlineData("return n & 1 ? f(p, n, x) : g(p, n - 1, x) + 1;", "g(p, n - 3, x)", false)]
    [InlineData("return n > 0 ? g(p, n - 1, x) + 1 : 1;", "g(p, n - 3, x)", true)]
    public void NoPartOfAFunctionThatCallsItselfIsInlined(string other, string call, bool isInlined)
    {
        string source = $$"""
            static unsigned f(const unsigned char *p, int n, unsigned *x);
            __attribute__((noinline)) static unsigned g(const unsigned char *p, int n, unsigned *x) { __asm__ volatile(""); {{other}} }
            __attribute__((noinline)) static unsigned f(const unsigned char *p, int n, unsigned *x)
            {
                if (n > 5) { x[1] ^= {{call}}; {{Mixing(1, 9)}} }
                for (int i = 0; i < n; i++)
                {
                    if (__builtin_expect(p[i] == 9, 0)) { {{Mixing(2, 9)}} }
                    else if (p[i] & 1) { {{Mixing(3, 9)}} }
                    else { {{Mixing(4, 9)}} }
                }
                return x[0] ^ x[1] ^ x[2] ^ x[3] ^ x[4];
            }
            __attribute__((visibility("default"))) long long run(void)
            {
                unsigned x[5] = { 1, 20, 300, 4000, 50000 };
                return f((const unsigned char *)"\1\2\11\3\4\5\6\11\7\10\1\2", 12, x);
            }
            """;
        using var whole = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions: 20_000, Linker.AddressModel.Host);
        using var parted = Build(source, ["-O1"], Clang.TripleAArch64, shareLocals: true, instructions: 700, Linker.AddressModel.Host);
        Assert.Equal(whole.Call("run"), parted.Call("run"));
        string[] called = [.. MethodCode.MethodsOf(parted, "f").Where(static method => method.Name.Contains('$', StringComparison.Ordinal)).Select(static method => method.Name)];
        Assert.InRange(called.Length, 3, 20);
        var inlined = PartsOf(parted).Where(static part => (part.MethodImplementationFlags & MethodImplAttributes.AggressiveInlining) != 0);
        Assert.Equal(isInlined, inlined.Any());
        if (!isInlined)
        {
            Assert.Equal([.. Enumerable.Range(1, called.Length).Select(static number => $"f${number}")], called);
            Assert.All(PartsOf(parted), static part => Assert.Equal(MethodImplAttributes.NoInlining, part.MethodImplementationFlags & MethodImplAttributes.NoInlining));
        }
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
    /// <summary>
    /// The JIT inlines nothing more into a method with too many locals, and it makes some for each helper of the runtime that it inlines. So a function that has
    /// many is several methods, though it is far from the other limits, and no more parts are inlined again than there is room for.
    /// </summary>
    [Theory]
    [InlineData(Linker.AddressModel.Host)]
    [InlineData(Linker.AddressModel.Isolated)]
    public void AFunctionWithMoreHelpersThanTheJitInlinesIsSeveralMethods(Linker.AddressModel model)
    {
        const int Ways = 8, Steps = 50;
        string ways = string.Concat(Enumerable.Range(0, Ways).Select(static way =>
            $"if (*flags & {1 << way}) {{ {string.Concat(Enumerable.Repeat($"a = vcntq_u8(veorq_u8(a, vrbitq_u8(b))); b = veorq_u8(b, a) + {way + 1};\n", Steps))} }}\n"));
        string source = $$"""
            #include <arm_neon.h>
            __attribute__((noinline)) static uint8x16_t f(const volatile int *flags, uint8x16_t a, uint8x16_t b)
            {
                {{ways}}
                return a ^ b;
            }
            __attribute__((visibility("default"))) long long run(int flags)
            {
                volatile int set = flags;
                uint8x16_t from = { 1, 2, 3, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160 };
                uint64x2_t sum = (uint64x2_t)f(&set, from, from + 77);
                return sum[0] ^ sum[1];
            }
            """;
        CompiledProgram Build(int locals) => CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = ["-O2", "-nostdlibinc", "-ffreestanding"],
            Triple = Clang.TripleAArch64,
            Link = options => options.AddressModel = model,
            Compile = options => options.MethodLimits.Locals = locals,
        });

        using var whole = Build(1_000_000);
        Assert.Equal(0, Parts(whole));
        int all = HelpersOf(whole.Type("F0").GetMethod("f")!);
        Assert.InRange(all, Ways * Steps, 2 * Ways * Steps);

        using var parted = Build(new MethodLimits().Locals);
        var parts = PartsOf(parted);
        int[] helpers = [.. parts.Select(HelpersOf)];
        int own = HelpersOf(parted.Type("F0").GetMethod("f")!);
        Assert.Equal(all, own + helpers.Sum());

        // (4 locals for each, of less than 1,000 in the method, and as many again as a quarter of that in a part)
        Assert.All(helpers, static count => Assert.InRange(count, 0, 300));
        int together = own + parts.Where(static part => part.MethodImplementationFlags.HasFlag(MethodImplAttributes.AggressiveInlining)).Sum(HelpersOf);
        Assert.InRange(together, 1, 250);
        for (int flags = 0; flags < 1 << Ways; flags += 5)
        {
            Assert.Equal((flags, whole.Call("run", flags)), (flags, parted.Call("run", flags)));
        }

        static int HelpersOf(MethodInfo method) => MethodCode.MethodsOf(method).Count(static called => called.Name is "VectorPopCount" or "VectorBitReverse");
    }

    /// <summary>
    /// The frame has what the parts hand over in it, and not a place for each local: a function that calls itself has it at each level.
    /// </summary>
    [Theory]
    [InlineData(Linker.AddressModel.Host)]
    [InlineData(Linker.AddressModel.Isolated)]
    public void AFrameIsNotMuchLargerForTheParts(Linker.AddressModel model)
    {
        const int Ways = 8, Steps = 50, Values = 100;
        string ways = string.Concat(Enumerable.Range(0, Ways).Select(static way =>
            $"if (*flags & {1 << way}) {{ {string.Concat(Enumerable.Repeat($"a = vcntq_u8(veorq_u8(a, vrbitq_u8(b))); b = veorq_u8(b, a) + {way + 1};\n", Steps))} }}\n"));
        string source = $$"""
            #include <arm_neon.h>
            static const volatile char *before;
            __attribute__((noinline)) static long distance(void) { volatile char here = 1; return before - &here; }
            __attribute__((noinline)) static long f(const volatile int *flags, uint8x16_t a, uint8x16_t b, long *result)
            {
                {{string.Concat(Enumerable.Range(0, Values).Select(static i => $"long v{i} = flags[{i % 2}] * {i + 3}L;\n"))}}
                {{string.Concat(Enumerable.Range(0, Values).Select(static i => $"*result = *result * 31 + v{Values - 1 - i};\n"))}}
                long far = distance();
                {{ways}}
                uint64x2_t sum = (uint64x2_t)(a ^ b);
                *result ^= sum[0] ^ sum[1];
                return far;
            }
            static long f_of(int flags, long *result)
            {
                volatile int set[2] = { flags, 7 };
                uint8x16_t from = { 1, 2, 3, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160 };
                volatile char here = 1;
                before = &here;
                return f(set, from, from + 77, result);
            }
            __attribute__((visibility("default"))) long long run(int flags) { long result = 0; f_of(flags, &result); return result; }
            __attribute__((visibility("default"))) long long far(int flags) { long result = 0; return f_of(flags, &result); }
            """;
        CompiledProgram Build(int locals) => CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = ["-O2", "-nostdlibinc", "-ffreestanding"],
            Triple = Clang.TripleAArch64,
            Link = options => options.AddressModel = model,
            Compile = options => options.MethodLimits.Locals = locals,
        });

        using var whole = Build(1_000_000);
        using var parted = Build(new MethodLimits().Locals);
        Assert.NotEqual(0, Parts(parted));
        for (int flags = 0; flags < 1 << Ways; flags += 15)
        {
            Assert.Equal((flags, whole.Call("run", flags)), (flags, parted.Call("run", flags)));
        }

        if (model == Linker.AddressModel.Isolated)
        {
            Assert.InRange(parted.Call<long>("far", 0) - whole.Call<long>("far", 0), 0, 160);
        }
    }

    /// <summary>A function without a frame of its own may set the stack pointer for its caller. In parts it would have a frame, and give that back.</summary>
    [Fact]
    public void AFunctionThatSetsTheStackPointerStaysOneMethod()
    {
        string cases = string.Concat(Enumerable.Range(0, 24).Select(static k => $"case {k}: {string.Concat(Enumerable.Range(k, 6).Select(static i => $"x = x * {i + 3} ^ x >> {(i % 7) + 1};"))} break;\n"));
        string Source(string at) => $$"""
            static inline long get(void) { long v; __asm__ volatile("global.get __stack_pointer\n\tlocal.set %0" : "=r"(v)); return v; }
            static inline void set(long v) { __asm__ volatile("local.get %0\n\tglobal.set __stack_pointer" : : "r"(v) : "memory"); }
            __attribute__((noinline)) static unsigned f(int op, unsigned x, long at)
            {
                switch (op) { {{cases}} }
                {{at}}
                return x;
            }
            __attribute__((visibility("default"))) long long run(int op)
            {
                long before = get();
                unsigned x = f(op, op * 77 + 1, before - 64);
                long after = get();
                set(before);
                return x * 1000LL + (before - after);
            }
            """;
        using var whole = Build(Source("set(at);"), ["-O1"], Clang.Triple, shareLocals: true, instructions: 20_000, Linker.AddressModel.Isolated);
        using var limited = Build(Source("set(at);"), ["-O1"], Clang.Triple, shareLocals: true, instructions: 900, Linker.AddressModel.Isolated);
        using var other = Build(Source(""), ["-O1"], Clang.Triple, shareLocals: true, instructions: 900, Linker.AddressModel.Isolated);
        Assert.Equal(0, Parts(limited));
        Assert.NotEqual(0, Parts(other));
        for (int op = 0; op < 25; op++)
        {
            Assert.Equal((op, whole.Call("run", op)), (op, limited.Call("run", op)));
        }

        Assert.Equal(64, whole.Call<long>("run", 30) % 1000);
    }

    /// <summary>A block has no parts, and a function that has so many locals of its own that there is no room for helpers in any case is not taken apart for a few.</summary>
    [Fact]
    public void AFunctionStaysOneMethodWhereNothingIsGainedForItsHelpers()
    {
        string Steps(int count) => string.Concat(Enumerable.Repeat("a = vcntq_u8(veorq_u8(a, vrbitq_u8(b))); b = veorq_u8(b, a) + 1;\n", count));
        string kept = string.Concat(Enumerable.Range(0, 900).Select(static k => $"unsigned k{k} = *any;\n"));
        string source = $$"""
            #include <arm_neon.h>
            uint8x16_t block(uint8x16_t a, uint8x16_t b) { {{Steps(300)}} return a ^ b; }
            uint8x16_t beside(const volatile unsigned *any, uint8x16_t a, uint8x16_t b)
            {
                {{kept}}
                if (*any & 1) { {{Steps(20)}} }
                if (*any & 2) { {{Steps(20)}} }
                return a ^ b ^ vdupq_n_u8({{string.Join(" ^ ", Enumerable.Range(0, 900).Select(static k => $"(k{k} >> {k % 9})"))}});
            }
            """;
        using var program = CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = ["-O2", "-nostdlibinc", "-ffreestanding"],
            Triple = Clang.TripleAArch64,
            Link = static options => options.AddressModel = Linker.AddressModel.Host,
        });
        Assert.Equal(0, Parts(program));
    }
}
