using System.Reflection;
using System.Runtime.Loader;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// <c>setjmp</c> and <c>longjmp</c>. (What a program computes with them is checked by the conformance program
/// <c>jumps.c</c>; here is what a program must not do, what its host sees, and what the methods look like.)
/// </summary>
public sealed class JumpTests
{
    private const string Declarations =
        """
        typedef struct { long long words[8]; } jump_buffer;
        __attribute__((returns_twice)) int setjmp(jump_buffer *buffer);
        __attribute__((noreturn)) void longjmp(jump_buffer *buffer, int value);

        """;

    private static CompiledProgram Build(string source, string triple, AddressModel model, Action<CompilerOptions>? compile = null) =>
        CompiledProgram.Build(Declarations + source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Triple = triple,
            Link = options => options.AddressModel = model,
            Compile = compile,
        });

    public static TheoryData<string, AddressModel> Targets() => new()
    {
        { Clang.Triple, AddressModel.Isolated },
        { Clang.Triple32, AddressModel.Isolated },
        { Clang.TripleAArch64, AddressModel.Isolated },
        { Clang.Triple, AddressModel.Host },
        { Clang.TripleAArch64, AddressModel.Host },
    };

    [Theory]
    [MemberData(nameof(Targets))]
    public void AJumpToAFunctionThatHasReturnedIsAnExceptionThatNothingTakes(string triple, AddressModel model)
    {
        using var program = Build(
            """
            static jump_buffer buffer;
            __attribute__((noinline)) int note(void) { return setjmp(&buffer); }
            __attribute__((noinline)) void go(int value) { longjmp(&buffer, value); }
            int again(void) { int result = setjmp(&buffer); if (result == 0) go(4); return result; }
            """,
            triple, model);

        Assert.Equal(0, program.Call<int>("note"));
        var jump = Assert.Throws<LongJumpException>(() => program.Call("go", 3));
        Assert.Equal(3, jump.Value);
        Assert.Contains("has returned", jump.Message);

        // (and the program goes on: nothing of it was left half done)
        Assert.Equal(4, program.Call<int>("again"));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void AJumpByABufferThatNothingFilledTraps(string triple, AddressModel model)
    {
        using var program = Build(
            """
            static jump_buffer buffer;
            void go(void) { longjmp(&buffer, 1); }
            """,
            triple, model);

        Assert.Contains("no setjmp has filled", Assert.Throws<TrapException>(() => program.Call("go")).Message);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void ACallOfSetjmpThroughAPointerTraps(string triple, AddressModel model)
    {
        using var program = Build(
            """
            static jump_buffer buffer;
            static int (*volatile note)(jump_buffer *) = setjmp;
            static void (*volatile go)(jump_buffer *, int) = longjmp;
            int through_pointer(void) { return note(&buffer); }
            int jump_through_pointer(void) { int result = setjmp(&buffer); if (result == 0) go(&buffer, 9); return result; }
            """,
            triple, model);

        Assert.Contains("through a pointer", Assert.Throws<TrapException>(() => program.Call("through_pointer")).Message);

        // (the function that jumps is a function like another)
        Assert.Equal(9, program.Call<int>("jump_through_pointer"));
    }

    [Fact]
    public void AProgramsOwnFunctionsOfTheseNamesAreItsOwn()
    {
        using var program = CompiledProgram.Build(
            """
            typedef struct { long long words[8]; } jump_buffer;
            static int jumps;
            __attribute__((noinline)) int setjmp(jump_buffer *buffer) { buffer->words[0] = 77; return 5; }
            __attribute__((noinline)) void longjmp(jump_buffer *buffer, int value) { jumps += value + (int)buffer->words[0]; }
            int own(void) { jump_buffer buffer; int result = setjmp(&buffer); longjmp(&buffer, 2); return result * 1000 + jumps; }
            """,
            new CompiledProgram.Options { ClangOptions = ["-O1", "-fno-builtin"] });

        Assert.Equal(5079, program.Call<int>("own"));
        Assert.DoesNotContain(program.Linked.Modules, static module => module.Name == Jumps.ModuleName);
        Assert.Empty(program.Type("F0").GetMethod("own")!.GetMethodBody()!.ExceptionHandlingClauses);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void AFunctionThatIsGoneBackToIsOneTryWithAFilterAndInlinedNowhere(string triple, AddressModel model)
    {
        using var program = Build(
            """
            __attribute__((noinline)) static void go(jump_buffer *buffer, int value) { longjmp(buffer, value); }
            int back(int value) { jump_buffer buffer; int result = setjmp(&buffer); if (result == 0) go(&buffer, value); return result + 1; }
            int plain(int value) { return value + 1; }
            """,
            triple, model);

        Assert.Equal(8, program.Call<int>("back", 7));
        var back = program.Type("F0").GetMethod("back")!;
        var body = back.GetMethodBody()!;
        var clause = Assert.Single(body.ExceptionHandlingClauses);
        Assert.Equal(ExceptionHandlingClauseOptions.Filter, clause.Flags);

        // The try is everything from the first block on, the filter follows it, and the handler the filter
        Assert.Equal(clause.TryOffset + clause.TryLength, clause.FilterOffset);
        Assert.True(clause.FilterOffset < clause.HandlerOffset);
        Assert.Equal(MethodImplAttributes.NoInlining, back.MethodImplementationFlags & (MethodImplAttributes.NoInlining | MethodImplAttributes.AggressiveInlining));

        // One return, after the handler; and no function without a call of setjmp has any of this
        var code = MethodCode.Of(back);
        Assert.Single(code, static op => op == System.Reflection.Emit.OpCodes.Ret);
        Assert.Equal(System.Reflection.Emit.OpCodes.Ret, code[^1]);
        Assert.Empty(program.Type("F0").GetMethod("plain")!.GetMethodBody()!.ExceptionHandlingClauses);
        Assert.Empty(program.Type("F0").GetMethod("go")!.GetMethodBody()!.ExceptionHandlingClauses);
    }

    [Fact]
    public void ACallThatMustBeATailCallIsRefusedInAFunctionThatIsGoneBackTo()
    {
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            Declarations +
            """
            __attribute__((noinline)) int next(jump_buffer *buffer) { longjmp(buffer, 1); }
            int back(jump_buffer *buffer) { if (setjmp(buffer)) return 1; __attribute__((musttail)) return next(buffer); }
            """,
            new CompiledProgram.Options { ClangOptions = ["-O1"], Triple = Clang.TripleAArch64 }));

        var problem = Assert.Single(error.Problems);
        Assert.Equal("back", problem.Function);
        Assert.Contains("musttail", problem.Message);
        Assert.Contains("setjmp", problem.Message);
    }

    [Fact]
    public void AJumpPassesTheMethodsOfTheHostBetweenAsAnExceptionDoes()
    {
        using var program = CompiledProgram.Build(
            Declarations +
            """
            static jump_buffer buffer;
            void go(int value) { longjmp(&buffer, value); }
            int back(void (*between)(int), int value)
            {
                volatile int calls = 0;
                int result = setjmp(&buffer);
                if (result < 3) {
                    calls = calls + 1;
                    between(value + result);
                }
                return result * 100 + calls;
            }
            """,
            new CompiledProgram.Options
            {
                ClangOptions = ["-O1"],
                Triple = Clang.TripleAArch64,
                Link = static options => options.AddressModel = AddressModel.Host,
            });
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                public static string Log = "";

                static void Between(int value)
                {
                    try
                    {
                        Exports.go(value);
                    }
                    finally
                    {
                        Log += $"left {value};";
                    }
                }

                public static int Run() => Exports.back(Callbacks.Create(&Between), 1);
            }
            """);

        var type = user.GetType("User", throwOnError: true)!;
        Assert.Equal(303, (int)type.GetMethod("Run")!.Invoke(null, [])!);
        Assert.Equal("left 1;left 2;left 3;", (string)type.GetField("Log")!.GetValue(null)!);
    }

    // ---- Programs beside each other ----

    private static nint s_backOfSecond, s_goOfFirst;
    private static string s_log = "";

    private static unsafe void BetweenOfFirst(int value)
    {
        s_log += $"second {((delegate*<int, int>)s_backOfSecond)(value)}; ";
        ((delegate*<int, void>)s_goOfFirst)(7);
    }

    private static unsafe void BetweenOfSecond(int value)
    {
        if (value != 0)
        {
            ((delegate*<int, void>)s_goOfFirst)(9);
        }
    }

    [Fact]
    public unsafe void AJumpPassesAFunctionOfAnotherProgramWhoseFrameIsAtTheSamePlaceOfItsOwnMemory()
    {
        // The same code in two memories: the two calls of `back` have their variables at the same addresses, as the
        // programs see them. What tells one from the other is where they are in the host.
        static CompiledProgram Build() => CompiledProgram.Build(
            Declarations +
            """
            extern void between(int);
            static jump_buffer buffer;
            void go(int value) { longjmp(&buffer, value); }
            int back(int value)
            {
                volatile int calls = 0;
                int result = setjmp(&buffer);
                if (result == 0) {
                    calls = calls + 1;
                    between(value);
                }
                return result * 100 + calls;
            }
            """,
            new CompiledProgram.Options { ClangOptions = ["-O1"] });

        static nint Export(CompiledProgram program, string name) => program.Type("Exports").GetMethod(name)!.MethodHandle.GetFunctionPointer();

        using CompiledProgram first = Build(), second = Build();
        first.BindImport("env", "between", typeof(JumpTests).GetMethod(nameof(BetweenOfFirst), BindingFlags.NonPublic | BindingFlags.Static)!);
        second.BindImport("env", "between", typeof(JumpTests).GetMethod(nameof(BetweenOfSecond), BindingFlags.NonPublic | BindingFlags.Static)!);
        (s_backOfSecond, s_goOfFirst) = (Export(second, "back"), Export(first, "go"));
        var back = (delegate*<int, int>)Export(first, "back");

        s_log = "";
        Assert.Equal(701, back(0));
        Assert.Equal("second 1; ", s_log);

        s_log = "";
        Assert.Equal(901, back(1));
        Assert.Equal("", s_log);
    }

    // ---- Libraries: one with its runtime in itself, and several in one process ----

    private static CompiledProgram BuildLibrary(string name, bool staticLink, Action<CompilerOptions>? compile = null) => CompiledProgram.Build(
        Declarations +
        $$"""
        static jump_buffer buffer;
        void {{name}}_go(int value) { longjmp(&buffer, value); }
        int {{name}}_back(void (*between)(int), int value)
        {
            volatile int calls = 0;
            int result = setjmp(&buffer);
            if (result == 0) {
                calls = calls + 1;
                between(value);
            }
            return result * 100 + calls;
        }
        """,
        new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Triple = Clang.TripleAArch64,
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options =>
            {
                options.AssemblyName = name;
                if (staticLink)
                {
                    options.StaticLink = true;
                    options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(typeof(LinearMemory).Assembly.Location), "Rilica.Runtime.dll"));
                }

                compile?.Invoke(options);
            },
            Initialize = false,
        });

    [Fact]
    public void ALibraryWithItsRuntimeInItselfGoesBack()
    {
        using var program = BuildLibrary("Alone", staticLink: true);

        // The exception of a jump is the library's own, and nobody else's to see
        Assert.DoesNotContain(program.Assembly.GetReferencedAssemblies(), static reference => reference.Name == "Rilica.Runtime");
        Assert.True(program.Assembly.GetType("Rilica.Runtime.LongJumpException", throwOnError: true)!.IsNotPublic);
        var user = program.LoadUser(
            """
            using Alone;
            public static unsafe class User
            {
                static void Between(int value) => Exports.Alone_go(value + 2);
                public static int Run() => Exports.Alone_back(Callbacks.Create(&Between), 4);
            }
            """);
        Assert.Equal(601, user.GetType("User", throwOnError: true)!.GetMethod("Run")!.Invoke(null, []));
    }

    [Fact]
    public void ALibraryWithItsRuntimeInItselfShowsTheTypeOfAJumpWhereItIsAsked()
    {
        // For a method of the caller's between the two that catches whatever is thrown, and has to let a jump pass
        using var program = BuildLibrary("Shown", staticLink: true, static options => options.PublicTypes.Add("Rilica.Runtime.LongJumpException"));

        var user = program.LoadUser(
            """
            using System;
            using Shown;
            public static unsafe class User
            {
                public static string Log = "";

                static void Between(int value)
                {
                    try
                    {
                        Exports.Shown_go(value);
                    }
                    catch (Exception e) when (e is not Rilica.Runtime.LongJumpException)
                    {
                        Log += "caught";
                    }
                }

                public static int Run() => Exports.Shown_back(Callbacks.Create(&Between), 3);
            }
            """);
        var type = user.GetType("User", throwOnError: true)!;
        Assert.Equal(301, type.GetMethod("Run")!.Invoke(null, []));
        Assert.Equal("", type.GetField("Log")!.GetValue(null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AJumpOfOneLibraryPassesTheFunctionsOfAnother(bool staticLink)
    {
        // Each with a runtime of its own, or both with the one that is shared: a jump goes to the function of its own
        // library that noted the place, past a function of the other that has noted one too
        byte[] Image(string name)
        {
            using var program = BuildLibrary(name, staticLink);
            return program.Image;
        }

        var context = new AssemblyLoadContext("both", isCollectible: true);
        byte[] first = Image("First"), second = Image("Second");
        context.LoadFromStream(new MemoryStream(first));
        context.LoadFromStream(new MemoryStream(second));
        var user = context.LoadFromStream(new MemoryStream(CSharp.CompileLibrary(
            "User",
            """
            public static unsafe class User
            {
                static string s_log = "";
                static bool s_past;

                static void InFirst(int value)
                {
                    int result = Second.Exports.Second_back(Second.Callbacks.Create(&InSecond), value + 1);
                    s_log += $"second {result}; ";
                    First.Exports.First_go(7);
                }

                static void InSecond(int value)
                {
                    if (s_past)
                    {
                        First.Exports.First_go(9);
                    }

                    Second.Exports.Second_go(value + 3);
                }

                public static string Run(bool past)
                {
                    (s_log, s_past) = ("", past);
                    int result = First.Exports.First_back(First.Callbacks.Create(&InFirst), 1);
                    return s_log + result;
                }
            }
            """,
            first, second)));
        var run = user.GetType("User", throwOnError: true)!.GetMethod("Run")!;

        Assert.Equal("second 501; 701", run.Invoke(null, [false]));
        Assert.Equal("901", run.Invoke(null, [true]));
        Assert.Equal("second 501; 701", run.Invoke(null, [false]));
        context.Unload();
    }
}
