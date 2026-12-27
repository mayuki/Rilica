using Microsoft.Extensions.Logging;
using Rilica.Linker;
using Rilica.TestSupport;
using Rilica.Wasm;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The functions a program wants run before anything else (C's <c>constructor</c> attribute, the initializers of
/// C++'s static objects): the linker makes <c>__wasm_call_ctors</c> of them, which a C library's start calls.
/// </summary>
public class ConstructorTests
{
    private const string First =
        """
        // (volatile, or the optimizer runs a constructor itself and leaves the result as the variable's first value)
        int order[8];
        volatile int count;

        __attribute__((constructor(200))) static void late(void) { order[count++] = 3; }
        __attribute__((constructor)) static void usual(void) { order[count++] = 4; }
        __attribute__((constructor(101))) static void early(void) { order[count++] = 1; }

        extern void __wasm_call_ctors(void);
        int start(void) { __wasm_call_ctors(); return count; }
        int at(int index) { return order[index]; }
        """;

    private const string Second =
        """
        extern int order[8];
        extern volatile int count;

        __attribute__((constructor(101))) static void early_too(void) { order[count++] = 2; }
        """;

    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.Triple32)]
    public void CallsTheConstructorsOfAnObjectOfWebAssemblyToo(string triple)
    {
        // An object lists its constructors with their priorities, where bitcode has llvm.global_ctors
        string[] options = ["-O2", "-ffreestanding", "-fno-builtin", "-nostdlib"];
        using var program = CompiledProgram.Build(
            [
                WasmObjectReader.Read(Clang.Run(First, "first.c", options, triple), "first.o"),
                Clang.CompileToModule(Second, triple, []),
            ],
            new CompiledProgram.Options { Triple = triple });

        Assert.Equal(0, program.Call<int>("at", 0));
        Assert.Equal(4, program.Call<int>("start"));
        Assert.Equal([1, 2, 3, 4], Enumerable.Range(0, 4).Select(i => program.Call<int>("at", i)));
    }

    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.Triple32)]
    public void CallsTheConstructorsByPriorityAndThenInTheOrderOfTheLink(string triple)
    {
        using var program = CompiledProgram.Build([First, Second], new CompiledProgram.Options { Triple = triple });

        // Nothing runs before the program asks
        Assert.Equal(0, program.Call<int>("at", 0));

        Assert.Equal(4, program.Call<int>("start"));
        Assert.Equal([1, 2, 3, 4], Enumerable.Range(0, 4).Select(i => program.Call<int>("at", i)));
    }

    [Fact]
    public void AProgramWithoutConstructorsHasAFunctionThatCallsNone()
    {
        using var program = CompiledProgram.Build(
            """
            extern void __wasm_call_ctors(void);
            int start(void) { __wasm_call_ctors(); return 7; }
            """);
        Assert.Equal(7, program.Call<int>("start"));
        Assert.Empty(program.Linked.Imports);
    }

    [Fact]
    public void AWeakReferenceIsEnoughForTheFunctionThatCallsThem()
    {
        // It is the linker's own and in no library, so there is nothing to leave out
        using var program = CompiledProgram.Build(
            """
            static int ready;
            __attribute__((constructor)) static void prepare(void) { ready = 42; }
            extern void __wasm_call_ctors(void) __attribute__((weak));
            int start(void) { if (__wasm_call_ctors) __wasm_call_ctors(); return ready; }
            """,
            new CompiledProgram.Options { Link = static options => { options.ExportAllFunctions = false; options.Exports.Add("start"); } });
        Assert.Equal(42, program.Call<int>("start"));
    }

    [Fact]
    public void TheHostCanCallTheConstructorsOfAProgramThatDoesNot()
    {
        const string Library =
            """
            static volatile int ready;
            __attribute__((constructor)) static void prepare(void) { ready = 42; }
            int answer(void) { return ready; }
            """;
        using var program = CompiledProgram.Build(Library);
        Assert.Equal(0, program.Call<int>("answer"));
        program.Call("__wasm_call_ctors");
        Assert.Equal(42, program.Call<int>("answer"));
    }

    [Fact]
    public void WarnsOfConstructorsThatNothingCanCall()
    {
        const string Library =
            """
            static volatile int ready;
            __attribute__((constructor)) static void prepare(void) { ready = 42; }
            int answer(void) { return ready; }
            """;
        var log = new ListLogger();
        var linker = new Linker.Linker(new LinkOptions { Exports = { "answer" } }, log);
        linker.Add(Clang.CompileToModule(Library));
        linker.Link();
        Assert.Contains(log.Messages, m => m.Level == LogLevel.Warning && m.Text.Contains("__wasm_call_ctors"));
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }
}
