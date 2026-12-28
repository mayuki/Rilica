using Microsoft.Extensions.Logging;
using Rilica.Linker;
using Rilica.Linker.Script;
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

    /// <summary>Those that a program lists itself, by the section whose pointers a start of machine code calls: Rust has no other way to name one.</summary>
    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.TripleAArch64)]
    public void CallsWhatASectionLists(string triple)
    {
        const string Listed =
            """
            extern int order[8];
            extern volatile int count;
            static void early_too(void) { order[count++] = 2; }
            static void between(void) { order[count++] = 20; }
            static void between_too(void) { order[count++] = 21; }
            static void usual_too(void) { order[count++] = 5; }
            #define LISTED(name) __attribute__((used, section(name))) static void (*const
            LISTED(".init_array.150") second[])(void) = { between, 0, between_too };
            LISTED(".init_array") third)(void) = usual_too;
            LISTED(".init_array.00101") first)(void) = early_too;
            """;
        using var program = CompiledProgram.Build([First, Listed], new CompiledProgram.Options { Triple = triple });
        Assert.Equal(7, program.Call<int>("start"));
        Assert.Equal([1, 2, 20, 21, 3, 4, 5], Enumerable.Range(0, 7).Select(i => program.Call<int>("at", i)));
    }

    [Fact]
    public void AnEntryThatSeveralFilesHaveIsCalledOnce()
    {
        // (a variable of a template is in each file that uses it, and a program has one of them)
        const string Listed =
            """
            extern "C" int start(void);
            extern "C" void __wasm_call_ctors(void);
            template <class T> struct Counter { static int count; static void counts() { count++; } static void (*const listed)(); };
            template <class T> int Counter<T>::count;
            template <class T> __attribute__((used, section(".init_array"))) void (*const Counter<T>::listed)() = counts;
            """;
        using var program = CompiledProgram.Build(
            [
                .. ((string[])["int start(void) { __wasm_call_ctors(); return Counter<int>::count; }", ""])
                    .Select(static (rest, i) => Clang.CompileToModule($"{Listed}\n{rest}\nvoid (*const *use{i}())() {{ return &Counter<int>::listed; }}", "-x", "c++")),
            ]);
        Assert.Equal(1, program.Call<int>("start"));
    }

    [Fact]
    public void AProgramThatIsLaidOutByAScriptCallsWhatASectionListsItself()
    {
        const string Source =
            """
            static volatile int count;
            static void prepare(void) { count++; }
            __attribute__((used, section(".init_array"))) static void (*const listed)(void) = prepare;
            extern void (*const begin[])(void), (*const end[])(void);
            extern void __wasm_call_ctors(void);
            int start(void) { __wasm_call_ctors(); for (void (*const *f)(void) = begin; f < end; f++) (*f)(); return count; }
            """;
        const string Script = "SECTIONS { . = 0x10000; .data : { *(.data*) begin = .; KEEP(*(.init_array)) end = .; } .rodata : { *(.rodata*) } .bss : { *(.bss*) } }";
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options { Link = static options => options.Script = ScriptParser.Parse(Script, "the script of a test") });
        Assert.Equal(1, program.Call<int>("start"));
    }

    [Theory]
    [InlineData(".preinit_array")]
    [InlineData(".init_array.first")]
    [InlineData(".ctors")]
    [InlineData(".ctors.65435")]
    [InlineData(".fini_array")]
    [InlineData(".fini_array.101")]
    [InlineData(".dtors")]
    public void ASectionWhoseFunctionsAreNotCalledIsWarnedOf(string section)
    {
        var logger = new ListLogger();
        var linker = new Linker.Linker(new LinkOptions { ExportAllFunctions = true }, logger);
        linker.Add(Clang.CompileToModule($"static void f(void) {{ }} __attribute__((used, section(\"{section}\"))) static void (*const listed)(void) = f;"));
        linker.Link();
        Assert.Contains(logger.Messages, message => message.Level == LogLevel.Warning && message.Text.Contains($"in the section {section} name are not called", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("LISTED int number = 7;")]
    [InlineData("static void takes(int value) { } LISTED void (*const listed)(int) = takes;")]
    public void AnEntryThatIsNoConstructorIsAnError(string source)
    {
        var linker = new Linker.Linker(new LinkOptions { ExportAllFunctions = true }, new ListLogger());
        linker.Add(Clang.CompileToModule("#define LISTED __attribute__((used, section(\".init_array\")))\n" + source));
        Assert.Throws<LinkException>(linker.Link);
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
        // It is the linker's own and in no library, so there is nothing to leave out. (With a constructor it would be there
        // without a reference too.)
        using var program = CompiledProgram.Build(
            """
            extern void __wasm_call_ctors(void) __attribute__((weak));
            int start(void) { if (!__wasm_call_ctors) return 0; __wasm_call_ctors(); return 7; }
            """,
            new CompiledProgram.Options { Link = static options => { options.ExportAllFunctions = false; options.Exports.Add("start"); } });
        Assert.Equal(7, program.Call<int>("start"));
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
