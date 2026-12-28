using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// <c>rilica.call.by.registers</c>, which calls a function through a pointer whatever its type is: what a machine does,
/// and what programs rely on that give a thread a function which returns nothing.
/// </summary>
public class CallByRegistersTests
{
    private const string Heading =
        """
        void *call(void *(*function)(void *), void *argument) __asm__("rilica.call.by.registers");
        #define ANY(function) ({ void *volatile any = (void *)(function); any; })

        """;

    private static CompiledProgram Build(string source, AddressModel model, StateMode mode = StateMode.Static, string triple = Clang.TripleAArch64) =>
        CompiledProgram.Build(Heading + source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1", "-w"],
            Triple = triple,
            Link = options => options.AddressModel = model,
            Compile = options => options.StateMode = mode,
        });

    public static TheoryData<AddressModel, StateMode, string> Models => new()
    {
        { AddressModel.Isolated, StateMode.Static, Clang.TripleAArch64 },
        { AddressModel.Isolated, StateMode.Instance, Clang.TripleAArch64 },
        { AddressModel.Host, StateMode.Static, Clang.TripleAArch64 },
        { AddressModel.Host, StateMode.Instance, Clang.TripleAArch64 },
        { AddressModel.Host, StateMode.Static, Clang.Triple },
    };

    [Theory]
    [MemberData(nameof(Models))]
    public void CallsAFunctionOfAnyType(AddressModel model, StateMode mode, string triple)
    {
        using var program = Build(
            """
            static long seen;
            void *same(void *a) { return (char *)a + 1; }
            void nothing(void *a) { seen = (long)a; }
            int number(void *a) { return -(int)(long)a; }
            int narrow(int a) { return a; }
            void *none(void) { return (void *)7; }
            long more(void *a, long b, int c, void *d, double e) { return (long)a + 1000 * (b + c + (long)d + e); }
            float other(double x, void *a, float y) { seen = (long)a; return x + y + 1; }

            long of_same(long n) { return (long)call(ANY(same), (void *)n); }
            long of_nothing(long n) { return call(ANY(nothing), (void *)n) ? -1 : seen; }
            long of_number(long n) { return (long)call(ANY(number), (void *)n); }
            long of_narrow(long n) { return (long)call(ANY(narrow), (void *)n); }
            long of_none(long n) { return (long)call(ANY(none), (void *)n); }
            long of_more(long n) { return (long)call(ANY(more), (void *)n); }
            long of_other(long n) { return call(ANY(other), (void *)n) ? -1 : seen; }
            """,
            model, mode, triple);

        Assert.Equal(6, program.Call<long>("of_same", 5L));
        Assert.Equal(5, program.Call<long>("of_nothing", 5L));

        // (an integer of 32 bits has zeros above it in a register)
        Assert.Equal(uint.MaxValue - 4L, program.Call<long>("of_number", 5L));
        Assert.Equal(5, program.Call<long>("of_narrow", (1L << 40) + 5));
        Assert.Equal(7, program.Call<long>("of_none", 5L));

        // What the call does not pass is zero, and numbers of floating point are counted by themselves
        Assert.Equal(5, program.Call<long>("of_more", 5L));
        Assert.Equal(5, program.Call<long>("of_other", 5L));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void WhatItCannotCallIsATrap(AddressModel model, StateMode mode, string triple)
    {
        using var program = Build(
            """
            int many(int a, int b, int c, int d, int e, int f, int g, int h, int i) { return i; }
            __int128 wide(__int128 a) { return a; }
            void of(long pointer) { call((void *)pointer, 0); }
            void of_many(void) { call(ANY(many), 0); }
            void of_wide(void) { call(ANY(wide), 0); }
            void into(int bytes) { call((void *)((char *)ANY(many) + bytes), 0); }
            """,
            model, mode, triple);

        if (model == AddressModel.Host)
        {
            Assert.All([1, 4, 8, -8], bytes => Assert.Contains("is no function", Assert.Throws<TrapException>(() => program.Call<object?>("into", bytes)).Message));
        }

        Assert.Contains("a null pointer", Assert.Throws<TrapException>(() => program.Call<object?>("of", 0L)).Message);
        Assert.Contains("is no function", Assert.Throws<TrapException>(() => program.Call<object?>("of", 1L << 40)).Message);
        Assert.Contains("is no function", Assert.Throws<TrapException>(() => program.Call<object?>("of", -1L)).Message);
        Assert.Contains("has type #", Assert.Throws<TrapException>(() => program.Call<object?>("of_many")).Message);
        Assert.Contains("has type #", Assert.Throws<TrapException>(() => program.Call<object?>("of_wide")).Message);
    }

    [Fact]
    public void CallsAMethodOfTheCallers()
    {
        using var program = Build("long of(void (*f)(long)) { return (long)call(ANY(f), (void *)40L); }\nvoid own(void (*f)(long)) { f(1); }", AddressModel.Host);
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                static long s_seen;
                static void See(long value) => s_seen += value;
                public static long Run() { void* see = Callbacks.Create(&See); Exports.own(see); return Exports.of(see) + s_seen; }
            }
            """);

        Assert.Equal(41L, user.GetType("User")!.GetMethod("Run")!.Invoke(null, null));
    }
}
