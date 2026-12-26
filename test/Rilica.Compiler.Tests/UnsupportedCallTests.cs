using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Calls of functions that a header says cannot be called (clang's attributes <c>warning</c> and <c>error</c>), which
/// a back end of LLVM would tell when it makes machine code of them, and which the compiler tells in its place.
/// </summary>
public class UnsupportedCallTests
{
    private const string Marked =
        """
        __attribute__((warning("there are no processes"))) int fork(void);
        __attribute__((error("the stack cannot be left"))) void leave(void);

        """;

    private static List<string> WarningsOf(string source, UnsupportedCalls calls = UnsupportedCalls.Warn, params string[] options)
    {
        var log = new WarningLog();
        using var program = CompiledProgram.Build(
            source, new CompiledProgram.Options { ClangOptions = options, Log = log, Compile = o => o.UnsupportedCalls = calls });
        return log.Messages;
    }

    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void WarnsOnceOfEachFunctionThatCallsOne(string optimization)
    {
        var warnings = WarningsOf(
            Marked +
            """
            extern int wait_for(int);
            int twice(void) {
                return wait_for(fork()) + fork();
            }
            int once(void) { return fork() + 1; }
            int never(void) { return wait_for(1); }
            """,
            UnsupportedCalls.Warn, "-g", optimization);

        Assert.Equal(2, warnings.Count);
        Assert.Matches(@"^twice \(.*input\.c:5\) calls fork: there are no processes$", warnings[0]);
        Assert.Matches(@"^once \(.*input\.c:7\) calls fork: there are no processes$", warnings[1]);
    }

    [Fact]
    public void NamesTheFileWhereThereAreNoLines() =>
        Assert.Equal("f (input.c) calls fork: there are no processes", Assert.Single(WarningsOf(Marked + "int f(void) { return fork(); }")));

    [Fact]
    public void NamesTheLineOfTheFunctionACallWasInlinedInto()
    {
        var warnings = WarningsOf(
            Marked +
            """
            static inline __attribute__((always_inline)) int start(void) { return fork(); }
            int f(void)
            {
                return start();
            }
            """,
            UnsupportedCalls.Warn, "-g");

        Assert.Matches(@"^f \(.*input\.c:6\) calls fork", Assert.Single(warnings));
    }

    [Fact]
    public void AnAddressThatIsTakenIsNoCall() => Assert.Empty(WarningsOf(Marked + "void *f(void) { return fork; }"));

    [Fact]
    public void FailsWithEveryCallThatIsAnError()
    {
        var log = new WarningLog();
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            Marked + "void a(void) { leave(); }\nvoid b(void) { fork(); leave(); __asm__(\"i64.popcnt\"); }",
            new CompiledProgram.Options { ClangOptions = ["-g"], Log = log }));

        Assert.Equal(["a", "b", "b"], error.Problems.Select(static p => p.Function).Order());
        var problem = Assert.Single(error.Problems, static p => p.Function == "a");
        Assert.Equal("a call of leave: the stack cannot be left", problem.Message);
        Assert.Equal(3, problem.Line);
        Assert.StartsWith("b (", Assert.Single(log.Messages));
    }

    [Fact]
    public void AWarningIsAnErrorWhereItIsAskedToBe()
    {
        var error = Assert.Throws<CompileException>(() => WarningsOf(Marked + "int f(void) { return fork(); }", UnsupportedCalls.Error));

        Assert.Equal("a call of fork: there are no processes", Assert.Single(error.Problems).Message);
    }

    [Fact]
    public void SaysNothingWhereItIsAskedNotTo() =>
        Assert.Empty(WarningsOf(Marked + "int f(void) { leave(); return fork(); }", UnsupportedCalls.Ignore));

    /// <summary>Compiles modules of IR as text, linked, and returns the warnings.</summary>
    private static List<string> WarningsOfModules(params string[] modules)
    {
        var linker = new Linker.Linker(new LinkOptions { ExportAllFunctions = true });
        for (int i = 0; i < modules.Length; i++)
        {
            linker.Add(ModuleLoader.Load(System.Text.Encoding.UTF8.GetBytes("target triple = \"wasm64-unknown-unknown\"\n" + modules[i]), $"module{i}.ll"));
        }

        var log = new WarningLog();
        Compiler.Compile(linker.Link(), new CompilerOptions(), Stream.Null, log);
        return log.Messages;
    }

    private const string Caller =
        """
        declare i32 @fork() #0
        define i32 @user() {
          %r = call i32 @fork()
          ret i32 %r
        }
        attributes #0 = { "dontcall-warn"="no processes" }
        """;

    [Theory]
    [InlineData(AddressModel.Isolated, StateMode.Static, true)]
    [InlineData(AddressModel.Host, StateMode.Instance, true)]
    [InlineData(AddressModel.Host, StateMode.Static, false)]
    public void AMarkCanBeOneForProgramsOfOneThread(AddressModel model, StateMode mode, bool warns)
    {
        var log = new WarningLog();
        using var program = CompiledProgram.Build(
            "__attribute__((warning(\"[one thread] it fails\"))) int start(void);\nint f(void) { return start(); }",
            new CompiledProgram.Options { ClangOptions = [], Log = log, Triple = Clang.TripleAArch64, Link = o => o.AddressModel = model, Compile = o => o.StateMode = mode });

        Assert.Equal(warns ? ["f (input.c) calls start: it fails"] : [], log.Messages);
    }

    [Fact]
    public void TheDeclarationThatACallWasCompiledAgainstHasTheMark()
    {
        // The library has the function, defines it as an alias, and calls it itself: only the program's call was
        // compiled against the header that has the mark
        var warnings = WarningsOfModules(
            Caller,
            """
            @fork = weak alias i32 (), ptr @__fork
            define i32 @__fork() { ret i32 -1 }
            """,
            """
            declare i32 @fork()
            define i32 @library() {
              %r = call i32 @fork()
              ret i32 %r
            }
            """);

        Assert.Equal("user (module0.ll) calls fork: no processes", Assert.Single(warnings));
    }

    [Fact]
    public void ACallThroughAnAliasIsOneOfWhatItNames() => Assert.Equal(
        "user (module0.ll) calls other: no processes",
        Assert.Single(WarningsOfModules(
            """
            @other = alias i32 (), ptr @spawn
            define i32 @spawn() #0 { ret i32 -1 }
            define i32 @user() {
              %r = call i32 @other()
              ret i32 %r
            }
            attributes #0 = { "dontcall-warn"="no processes" }
            """)));
}
