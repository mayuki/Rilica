using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

public class BasicTests
{
    [Fact]
    public void CompilesAndRunsAFunction()
    {
        using var program = CompiledProgram.Build("int add(int a, int b) { return a + b; }");
        Assert.Equal(5, program.Call<int>("add", 2, 3));
    }

    [Fact]
    public void ReadsAndWritesTheProgramsMemory()
    {
        using var program = CompiledProgram.Build(
            """
            long counter = 40;
            const char message[] = "hello";
            long bump(long by) { counter += by; return counter; }
            char letter(int i) { return message[i]; }
            """);

        Assert.Equal(42L, program.Call<long>("bump", 2L));
        Assert.Equal(42L, program.Memory.ReadInt64(program.AddressOf("counter")));
        Assert.Equal((int)'e', program.Call<int>("letter", 1));
        Assert.Equal("hello", program.Memory.ReadCString(program.AddressOf("message")));
    }

    [Fact]
    public void HoldsTheGlobalsOfInlineAssemblyInTheProgramsState()
    {
        // What arch/wasm has for `current`: a global of the WebAssembly module, read and written in inline assembly.
        // (Without "volatile" the C compiler takes a read for a value that does not change, as the kernel means it.)
        using var program = CompiledProgram.Build(
            """
            __asm__(".globaltype marker, i64\n");
            static inline long get(void) { long v; __asm__ volatile("global.get marker\n\tlocal.set %0" : "=r"(v)); return v; }
            static inline void set(long v) { __asm__ volatile("local.get %0\n\tglobal.set marker" : : "r"(v) : "memory"); }
            long bump(long by) { set(get() + by); return get(); }
            long hidden(long v) { __asm__("" : "=r"(v) : "0"(v)); return v + 1; }
            void barrier(long *p) { *p = 1; __asm__ volatile("" : : : "memory"); *p += 1; }
            """);

        Assert.Equal(5L, program.Call<long>("bump", 5L));
        Assert.Equal(12L, program.Call<long>("bump", 7L));
        Assert.Equal(12L, (long)program.Type("State").GetField("marker")!.GetValue(null)!);
        Assert.Equal(42L, program.Call<long>("hidden", 41L));
    }

    [Fact]
    public void RunsSeveralInstancesOnOneMemory()
    {
        // The CPUs of a kernel for several: each has register globals of its own, and all have the same memory
        using var program = CompiledProgram.Build(
            """
            long shared;
            static inline long get(void) { long v; __asm__ volatile("global.get marker\n\tlocal.set %0" : "=r"(v)); return v; }
            static inline void set(long v) { __asm__ volatile("local.get %0\n\tglobal.set marker" : : "r"(v) : "memory"); }
            static long (*operation)(long) = 0;
            static long add_marker(long v) { return v + get(); }
            long setup(long marker) { set(marker); operation = add_marker; return get(); }
            long bump(long by) { shared += by; return operation(shared); }
            extern long host_scale(long);
            long scaled(long v) { return host_scale(v) + get(); }
            """,
            new CompiledProgram.Options { Compile = options => options.StateMode = StateMode.Instance });

        var first = program.State!;
        var second = program.Attach();
        Assert.NotSame(first, second);
        Assert.Equal(100L, program.CallOn<long>(first, "setup", 100L));
        Assert.Equal(200L, program.CallOn<long>(second, "setup", 200L));

        // What is in memory is one for both; what is in the state is each one's own, also through a pointer
        Assert.Equal(101L, program.CallOn<long>(first, "bump", 1L));
        Assert.Equal(203L, program.CallOn<long>(second, "bump", 2L));
        Assert.Equal(106L, program.CallOn<long>(first, "bump", 3L));

        // A function of the host does not take the state
        program.BindImport("env", "host_scale", typeof(BasicTests).GetMethod(nameof(Scale))!);
        Assert.Equal(150L, program.CallOn<long>(first, "scaled", 5L));
        Assert.Equal(250L, program.CallOn<long>(second, "scaled", 5L));
    }

    [Fact]
    public void RefusesInlineAssemblyItDoesNotKnow()
    {
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            long odd(long v) { __asm__("i64.popcnt" : "=r"(v) : "0"(v)); return v; }
            """));
        Assert.Contains("i64.popcnt", error.Message);
    }

    [Fact]
    public void ResolvesTheWeakAliasesOfModuleLevelAssembly()
    {
        // The kernel's cond_syscall(): a system call that is not built in is the one that says so
        using var program = CompiledProgram.Build(
        [
            """
            long not_implemented(void) { return -38; }
            __asm__(".weak optional_a\n\t.type optional_a, @function\n\t.set optional_a, not_implemented\n");
            __asm__(".weak optional_b\n\t.type optional_b, @function\n\t.set optional_b, not_implemented\n");
            extern long optional_a(void), optional_b(void);
            long call_a(void) { return optional_a(); }
            long call_b(void) { return optional_b(); }
            """,
            "long optional_b(void) { return 7; }",
        ]);

        Assert.Equal(-38L, program.Call<long>("call_a"));
        Assert.Equal(7L, program.Call<long>("call_b"));
    }

    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.Triple32)]
    [InlineData(Clang.TripleAArch64)]
    public void AProgramSeesThatWhatItAsksForWeaklyIsNotThere(string triple)
    {
        // What a library would have is not taken for the question: nothing else of the program needs it
        var options = new CompiledProgram.Options { Triple = triple };
        options.Archives.Add([Clang.CompileToModule("int hook(int v) { return v + 1; } int setting = 5;", triple, [])]);
        using var program = CompiledProgram.Build(
            """
            extern int hook(int) __attribute__((weak));
            extern int setting __attribute__((weak));
            int hooked(int v) { return hook ? hook(v) : -1; }
            int set(void) { return &setting ? setting : -2; }
            """,
            options);
        Assert.Equal(-1, program.Call<int>("hooked", 3));
        Assert.Equal(-2, program.Call<int>("set"));
    }

    [Fact]
    public void ChecksTheTypeOfACallThroughAPointer()
    {
        using var program = CompiledProgram.Build(
            """
            static long one(long a) { return a + 1; }
            static long two(long a, long b) { return a + b; }
            void *pick(int which) { return which ? (void *)two : (void *)one; }
            long call_as_one(void *function, long a) { return ((long (*)(long))function)(a); }
            """);

        long one = program.Call<long>("pick", 0), two = program.Call<long>("pick", 1);
        Assert.Equal(11L, program.Call<long>("call_as_one", one, 10L));

        // A function of another type, a null pointer and a number that is no function all stop the program
        Assert.Throws<Rilica.Runtime.TrapException>(() => program.Call("call_as_one", two, 10L));
        Assert.Throws<Rilica.Runtime.TrapException>(() => program.Call("call_as_one", 0L, 10L));
        Assert.Throws<Rilica.Runtime.TrapException>(() => program.Call("call_as_one", 1L << 40, 10L));
    }

    [Fact]
    public void CallsImportsThroughPointersTheHostSets()
    {
        using var program = CompiledProgram.Build(
            """
            __attribute__((import_module("host"), import_name("scale"))) extern long host_scale(long);
            long scaled(long v) { return host_scale(v) + 1; }
            """);

        // Not bound yet: the call names the import
        var unbound = Assert.Throws<Rilica.Runtime.TrapException>(() => program.Call("scaled", 2L));
        Assert.Contains("host.scale", unbound.Message);

        program.BindImport("host", "scale", typeof(BasicTests).GetMethod(nameof(Scale))!);
        Assert.Equal(21L, program.Call<long>("scaled", 2L));
    }

    public static long Scale(long value) => value * 10;

    [Fact]
    public void LoopsAndBranches()
    {
        using var program = CompiledProgram.Build(
            """
            long collatz(long n) { long steps = 0; while (n != 1) { n = (n & 1) ? 3 * n + 1 : n / 2; steps++; } return steps; }
            int classify(int c) { switch (c) { case 1: return 10; case 2: return 20; case 3: return 30; case 4: return 40; case 100: return 7; default: return -1; } }
            """);

        Assert.Equal(111L, program.Call<long>("collatz", 27L));
        Assert.Equal(30, program.Call<int>("classify", 3));
        Assert.Equal(7, program.Call<int>("classify", 100));
        Assert.Equal(-1, program.Call<int>("classify", 5));
    }
}
