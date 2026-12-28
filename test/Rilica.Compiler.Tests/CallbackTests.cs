using System.Reflection;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Functions of C# that a program calls through a pointer: <c>Callbacks.Create</c> gives a method a number of the
/// function table. The C# of these tests is compiled against the program's assembly, as that of whoever uses it is: which
/// overload a method fits is a question for its compiler.
/// </summary>
public sealed unsafe class CallbackTests
{
    private static CompiledProgram Build(string source, string triple = Clang.TripleAArch64, Action<CompilerOptions>? compile = null) =>
        CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Triple = triple,
            Link = static options =>
            {
                options.AddressModel = AddressModel.Host;
                options.ExportsIfDefined.Add("doubled");
            },
            Compile = compile,
        });

    private static T Run<T>(Assembly user, string method, params object?[] arguments)
    {
        try
        {
            return (T)user.GetType("User", throwOnError: true)!.GetMethod(method)!.Invoke(null, arguments)!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private const string Apply =
        """
        int apply(int (*f)(void *user, int value), void *user, int value) { return f(user, value) + 1; }
        """;

    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.TripleAArch64)]
    public void AProgramCallsAMethodOfItsCaller(string triple)
    {
        using var program = Build(
            Apply +
            """

            // The numbers of C's own functions and those of its caller's are of one kind
            static int twice(void *user, int value) { return value * 2; }
            void *own(void) { return twice; }
            double fold(double (*f)(double, float, long, const char *), const char *text) { double r = 0; for (; *text; text++) r = f(r, 0.5f, *text, text); return r; }
            void *walk(void *(*next)(void *), void *from, int steps) { while (steps--) from = next(from); return from; }
            void each(void (*f)(long long *), long long *values, int count) { for (int i = 0; i < count; i++) f(values + i); }
            unsigned char narrow(unsigned char (*f)(signed char, unsigned short, _Bool), int value) { return f(value, value, value); }
            """,
            triple);
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                static int Add(void* user, int value) => *(int*)user += value;
                static double Weigh(double sum, float half, long character, void* at) => character == *(byte*)at ? sum + half * character : -1;
                static void* Step(void* p) => (byte*)p + 3;
                static void Negate(void* p) => *(long*)p = -*(long*)p;

                // (what is narrower than an int comes as one, and only its own bits are the value)
                static int Narrow(int a, int b, int c) => (sbyte)a == -2 && (ushort)b == 65534 && (c & 1) == 1 ? 0x1234 : 0;

                public static string Everything()
                {
                    int state = 40;
                    void* add = Callbacks.Create(&Add);
                    int first = Exports.apply(add, &state, 2), second = Exports.apply(add, &state, -10), own = Exports.apply(Exports.own(), null, 4);
                    double folded;
                    fixed (byte* text = "abc"u8) folded = Exports.fold(Callbacks.Create(&Weigh), text);
                    byte* bytes = stackalloc byte[32];
                    long steps = (byte*)Exports.walk(Callbacks.Create(&Step), bytes, 5) - bytes;
                    long* values = stackalloc long[] { 1, -2, long.MaxValue };
                    Exports.each(Callbacks.Create(&Negate), values, 3);
                    int narrow = Exports.narrow(Callbacks.Create(&Narrow), -2);
                    return $"{first} {second} {own} {folded} {steps} {values[0]} {values[1]} {values[2] == -long.MaxValue} {(byte)narrow}";
                }
            }
            """);
        Assert.Equal("43 33 9 147 15 -1 2 True 52", Run<string>(user, "Everything"));
    }

    [Fact]
    public void ThereIsACreateForEachTypeThatIsCalled()
    {
        using var program = Build(
            """
            struct pair { long a, b; }; struct large { long a[5]; };
            int compare(int (*f)(const void *, const void *)) { return f(0, 0) + f(&f, 0); }
            int compared(int (*f)(const int *, const char *)) { return f(0, 0); }
            void *allocate(void *(*f)(void *, unsigned, unsigned)) { return f(0, 1, 2); }
            long number(long (*f)(long)) { return f(1); }
            long address(long (*f)(void *)) { return f(0); }
            long pair(struct pair (*f)(struct pair)) { struct pair p = { 1, 2 }; return f(p).b; }
            long large(struct large (*f)(void)) { return f().a[4]; }
            long double wide(long double (*f)(long double)) { return f(1); }
            int variadic(int (*f)(const char *, ...)) { return f("", 1); }

            // Not called: not a type that something could be created for with any use
            void atexit(void (*f)(void)) { f(); }
            void (*kept)(float);
            void keep(void (*f)(float)) { kept = f; }
            """);
        var callbacks = program.Type("Callbacks");
        Assert.True(callbacks is { IsPublic: true, IsAbstract: true, IsSealed: true });
        Assert.All(callbacks.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly), static m => Assert.Contains(m.Name, (string[])["Create", "Free"]));
        Assert.All(callbacks.GetMethods().Where(static m => m.Name == "Create"), static m => Assert.Equal(typeof(void*), m.ReturnType));

        // A pointer is one and a number is one, whatever C has it point to. A structure is passed as the target has it
        var types = callbacks.GetMethods().Where(static m => m.Name == "Create").Select(static m => m.GetParameters().Single().ParameterType).ToList();
        Assert.All(types, static type => Assert.True(type is { IsFunctionPointer: true, IsUnmanagedFunctionPointer: false }));
        Assert.Equal(
            new[]
            {
                "Int32(Void*, Void*)", "Void*(Void*, Int32, Int32)", "Int64(Int64)", "Int64(Void*)", "Void(Void*, Int64, Int64)", "Void(Void*)", "Void()",
                "UInt128(UInt128)",
            }.Order(),
            types.Select(static type => $"{type.GetFunctionPointerReturnType().Name}({string.Join(", ", type.GetFunctionPointerParameterTypes().Select(static p => p.Name))})").Order());
        Assert.Equal([typeof(void*)], callbacks.GetMethod("Free")!.GetParameters().Select(static p => p.ParameterType));
    }

    private const string Library =
        """
        using Rilica.Runtime;
        using Rilica.Test.Program;
        public static unsafe class User
        {
            static int Add(void* user, int value) => (int)(nint)user + value;
            static int Subtract(void* user, int value) => (int)(nint)user - value;
            static long Other(long value) => value;
            static int Fail(void* user, int value) => throw new System.InvalidOperationException("no " + value);

            public static long CreateAdd() => (long)Callbacks.Create(&Add);
            public static long CreateSubtract() => (long)Callbacks.Create(&Subtract);
            public static long CreateOther() => (long)Callbacks.Create(&Other);
            public static long CreateFail() => (long)Callbacks.Create(&Fail);
            public static long AddItself() => (long)(delegate*<void*, int, int>)&Add;
            public static void CreateNull() => Callbacks.Create((delegate*<void*, int, int>)null);
            public static int Apply(long f, int user, int value) => Exports.apply((void*)f, (void*)user, value);
            public static void Free(long f) => Callbacks.Free((void*)f);
        }
        """;

    private const string Calls = Apply + "\nlong other(long (*f)(long)) { return f(3); }\nint own(void *user, int value) { return 0; }\nvoid *address_of_own(void) { return own; }";

    [Fact]
    public void AFunctionOfAnotherTypeIsNotCalled()
    {
        using var program = Build(Calls);
        var user = program.LoadUser(Library, File.ReadAllBytes(typeof(TrapException).Assembly.Location));

        // Before the first call of an export: the table is there all the same
        long other = Run<long>(user, "CreateOther"), add = Run<long>(user, "CreateAdd");
        Assert.Equal(8, Run<int>(user, "Apply", add, 5, 2));
        Assert.Contains("type", Assert.Throws<TrapException>(() => Run<int>(user, "Apply", other, 5, 2)).Message);

        // Nor what is no function at all: some data, code of .NET's (C#'s own pointer to a method), and null as in every access
        byte* data = stackalloc byte[64];
        new Span<byte>(data, 64).Clear();
        Assert.Contains("no function", Assert.Throws<TrapException>(() => Run<int>(user, "Apply", (long)data, 5, 2)).Message);
        Assert.Contains("no function", Assert.Throws<TrapException>(() => Run<int>(user, "Apply", Run<long>(user, "AddItself"), 5, 2)).Message);
        Assert.Throws<NullReferenceException>(() => Run<int>(user, "Apply", 0L, 5, 2));
        Assert.Throws<ArgumentNullException>(() => Run<object?>(user, "CreateNull"));

        // What a method throws is its caller's, past the functions of C between the two
        Assert.Equal("no 2", Assert.Throws<InvalidOperationException>(() => Run<int>(user, "Apply", Run<long>(user, "CreateFail"), 5, 2)).Message);
        Assert.Equal(8, Run<int>(user, "Apply", add, 5, 2));
    }

    [Fact]
    public void ANumberIsUsedAgainAfterItWasFreed()
    {
        using var program = Build(Calls, compile: static options => options.CallbackSlots = 2);
        var user = program.LoadUser(Library, File.ReadAllBytes(typeof(TrapException).Assembly.Location));
        long first = Run<long>(user, "CreateAdd"), second = Run<long>(user, "CreateSubtract");
        Assert.NotEqual(first, second);
        var full = Assert.Throws<InvalidOperationException>(() => Run<long>(user, "CreateAdd"));
        Assert.Contains("--callback-slots", full.Message);
        Assert.Contains("2", full.Message);

        Run<object?>(user, "Free", first);
        Assert.Throws<TrapException>(() => Run<int>(user, "Apply", first, 5, 2));
        Assert.Throws<ArgumentException>(() => Run<object?>(user, "Free", first));
        Assert.Equal(first, Run<long>(user, "CreateSubtract"));
        Assert.Equal((4, 4), (Run<int>(user, "Apply", first, 5, 2), Run<int>(user, "Apply", second, 5, 2)));

        // Nothing but what Create gave is freed; null is nothing, as for the free of C
        Run<object?>(user, "Free", 0L);
        Assert.Throws<ArgumentException>(() => Run<object?>(user, "Free", (long)program.Call<nint>("address_of_own")));
        Assert.Throws<ArgumentException>(() => Run<object?>(user, "Free", 1_000_000L));
        Assert.Throws<ArgumentException>(() => Run<object?>(user, "Free", -1L));
    }

    [Fact]
    public void SeveralThreadsCreateAndCall()
    {
        const int Threads = 8;
        using var program = Build(Calls, compile: static options => options.CallbackSlots = Threads * 2);
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                static int Add(void* user, int value) => (int)(nint)user + value;
                static int Subtract(void* user, int value) => (int)(nint)user - value;
                static long Other(long value) => value * 2;
                public static int Turns(int mine)
                {
                    for (int i = 0; i < 20_000; i++)
                    {
                        void* a = i % 2 == 0 ? Callbacks.Create(&Add) : Callbacks.Create(&Subtract), b = Callbacks.Create(&Other);
                        if (Exports.apply(a, (void*)mine, i) != (i % 2 == 0 ? mine + i : mine - i) + 1 || Exports.other(b) != 6) return i + 1;
                        Callbacks.Free(a);
                        Callbacks.Free(b);
                    }

                    return 0;
                }
            }
            """);
        var turns = user.GetType("User")!.GetMethod("Turns")!.CreateDelegate<Func<int, int>>();
        int[] results = new int[Threads];
        var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() => results[i] = turns(i + 1))).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());
        Assert.All(results, static result => Assert.Equal(0, result));
    }

    [Fact]
    public void ACallThroughAPointerIsAsLongAsBefore()
    {
        using var with = Build(Calls);
        using var without = Build(Calls, compile: static options => options.CallbackSlots = 0);

        // (the number of the table's entries is a larger one, which has a longer instruction)
        static string[] CodeOf(CompiledProgram program) =>
            [.. MethodCode.Of(program, "apply").Select(static op => op.Name!.StartsWith("ldc.i4", StringComparison.Ordinal) ? "ldc.i4" : op.Name)];
        Assert.Equal(CodeOf(without), CodeOf(with));
        Assert.Null(without.Assembly.GetType("Rilica.Test.Program.Callbacks"));

        // A program that calls nothing through a pointer has no use for one
        using var direct = Build("int twice(int value) { return value * 2; }");
        Assert.Null(direct.Assembly.GetType("Rilica.Test.Program.Callbacks"));
        Assert.Throws<CompileException>(() => Build(Calls, compile: static options => options.CallbackSlots = -1));
    }

    [Fact]
    public void AnInstanceHasCallbacksOfItsOwn()
    {
        using var program = Build(Apply, compile: static options =>
        {
            options.StateMode = StateMode.Instance;
            options.CallbackSlots = 1;
        });
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                static State? s_last;
                static int Add(void* user, int value, State state) { s_last = state; return (int)(nint)user + value; }
                static int Subtract(void* user, int value, State state) { s_last = state; return (int)(nint)user - value; }
                public static bool Run(object first, object second)
                {
                    State a = (State)first, b = (State)second;
                    void* add = Callbacks.Create(&Add, a), subtract = Callbacks.Create(&Subtract, b);
                    bool right = add != subtract && Exports.apply(add, (void*)5, 2, a) == 8 && s_last == a && Exports.apply(subtract, (void*)5, 2, b) == 4 && s_last == b;
                    Callbacks.Free(add, a);
                    return right && Callbacks.Create(&Subtract, a) == add && Exports.apply(add, (void*)5, 2, a) == 4;
                }
            }
            """);
        Assert.True(Run<bool>(user, "Run", program.State, program.Type("Module").GetMethod("Initialize")!.Invoke(null, [])));
    }

    [Theory]
    [InlineData(Clang.Triple, "long")]
    [InlineData(Clang.Triple32, "int")]
    public void AProgramWithAMemoryOfItsOwnHasThemWhereTheyAreAskedFor(string triple, string pointer)
    {
        const string Source = "int state = 40;\nint *address(void) { return &state; }\nint set(void *at, int value) { return *(int *)at = value; }\n" + Apply;
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Triple = triple,
            Compile = static options => options.CallbackSlots = 3,
        });

        // A pointer is an address in the program's memory there, and a number to C#
        var user = program.LoadUser(
            $$"""
            using Rilica.Runtime;
            using Rilica.Test.Program;
            public static unsafe class User
            {
                static LinearMemory s_memory = null!;
                static int Add({{pointer}} user, int value) => *(int*)(s_memory.Pointer + (nint)user) += value;
                public static int Run(LinearMemory memory)
                {
                    s_memory = memory;
                    {{pointer}} add = Callbacks.Create(&Add);
                    int result = Exports.apply(add, Exports.address(), 2);
                    if (Exports.apply(FunctionPointers.set(), Exports.address(), result) != result + 1) return -1;
                    Callbacks.Free(add);
                    return result;
                }
            }
            """,
            File.ReadAllBytes(typeof(LinearMemory).Assembly.Location));
        Assert.Equal(43, Run<int>(user, "Run", program.Memory));

        // Not by default: whoever has not asked finds the assembly as it was
        using var without = CompiledProgram.Build(Source, new CompiledProgram.Options { ClangOptions = ["-O1"], Triple = triple });
        Assert.Null(without.Assembly.GetType("Rilica.Test.Program.Callbacks"));
        Assert.Null(without.Assembly.GetType("Rilica.Test.Program.FunctionPointers"));
        Assert.Equal(3 + 1, TableSizeOf(program) - TableSizeOf(without));
    }

    // Functions of the program's own that it is given by its caller: twice is one whose address no C takes, thrice one whose address it does
    private const string Exported = Apply +
        """

        int twice(void *user, int value) { return value * 2; }
        int thrice(void *user, int value) { return value * 3; }
        extern int doubled(void *user, int value) __attribute__((alias("twice")));
        void *address_of_thrice(void) { return thrice; }
        """;

    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.TripleAArch64)]
    public void AnExportedFunctionIsAPointerToo(string triple)
    {
        using var program = Build(
            Exported +
            """

            int sum(int count, ...) { __builtin_va_list list; __builtin_va_start(list, count); int r = 0; while (count--) r += __builtin_va_arg(list, int); return r; }
            int variadic(int (*f)(int, ...)) { return f(3, 1, 20, 300); }
            const char *skip(const char *text) { return text + 1; }
            const char *call_skip(const char *(*f)(const char *), const char *text) { return f(f(text)); }
            """,
            triple);
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                // Before the first call of an export: a pointer is made for one
                static readonly void* s_twice = FunctionPointers.twice(), s_thrice = FunctionPointers.thrice();

                public static string Everything()
                {
                    // One function has one pointer, under each of its names and to the C code as well
                    bool same = s_twice == FunctionPointers.twice() && s_twice == FunctionPointers.doubled() && s_twice != s_thrice && s_thrice == Exports.address_of_thrice();
                    byte* text = stackalloc byte[4];
                    long skipped = (byte*)Exports.call_skip(FunctionPointers.skip(), text) - text;
                    return $"{Exports.apply(s_twice, null, 4)} {Exports.apply(s_thrice, null, 4)} {same} {Exports.variadic(FunctionPointers.sum())} {skipped}";
                }
            }
            """);
        Assert.Equal("9 13 True 321 2", Run<string>(user, "Everything"));
    }

    [Fact]
    public void AnExportedFunctionTakesNoCallback()
    {
        using var program = Build(Exported, compile: static options => options.CallbackSlots = 1);
        using var none = Build(Exported, compile: static options => options.CallbackSlots = 0);
        const string User =
            """
            using Rilica.Test.Program;
            public static unsafe partial class User
            {
                public static long Twice() => (long)FunctionPointers.twice();
                public static long Thrice() => (long)FunctionPointers.thrice();
                public static int Apply(long f, int value) => Exports.apply((void*)f, null, value);
            }

            """;
        const string Callback =
            """
            public static unsafe partial class User
            {
                static int Add(void* user, int value) => value + 100;
                public static long Create() => (long)Callbacks.Create(&Add);
                public static void Free(long f) => Callbacks.Free((void*)f);
            }
            """;
        var (user, userOfNone) = (program.LoadUser(User + Callback), none.LoadUser(User));
        Assert.Null(none.Assembly.GetType("Rilica.Test.Program.Callbacks"));
        Assert.Equal(1, TableSizeOf(program) - TableSizeOf(none));
        Assert.All([user, userOfNone], static user =>
        {
            Assert.Equal(9, Run<int>(user, "Apply", Run<long>(user, "Twice"), 4));
            Assert.Equal(13, Run<int>(user, "Apply", Run<long>(user, "Thrice"), 4));
        });

        long twice = Run<long>(user, "Twice"), created = Run<long>(user, "Create");
        Assert.Throws<InvalidOperationException>(() => Run<long>(user, "Create"));
        Assert.Equal((105, 9), (Run<int>(user, "Apply", created, 4), Run<int>(user, "Apply", twice, 4)));

        // It is there for as long as the program is
        Assert.Throws<ArgumentException>(() => Run<object?>(user, "Free", twice));
        Assert.Equal(9, Run<int>(user, "Apply", twice, 4));
    }

    [Fact]
    public void AFunctionThatCouldNotBeCalledThroughAPointerHasNone()
    {
        using var program = Build(Exported + "\nint value = 1;\nlong other(long value) { return value; }\nvoid *address_of_other(void) { return other; }");
        var pointers = program.Type("FunctionPointers");
        Assert.True(pointers is { IsPublic: true, IsAbstract: true, IsSealed: true });
        Assert.Equal(
            ["doubled", "thrice", "twice"],
            pointers.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(static m => m.Name).Order(StringComparer.Ordinal));

        // A program that calls nothing through a pointer is given none
        using var direct = Build("int twice(int value) { return value * 2; }");
        Assert.Null(direct.Assembly.GetType("Rilica.Test.Program.FunctionPointers"));
    }

    [Fact]
    public void AnInstanceHasThePointersOfItsOwnFunctions()
    {
        using var program = Build("int state;\nint add(void *user, int value) { return state += value; }\n" + Apply, compile: static options => options.StateMode = StateMode.Instance);
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                public static string Run(object first, object second)
                {
                    State a = (State)first, b = (State)second;
                    void* inA = FunctionPointers.add(a), inB = FunctionPointers.add(b);
                    return $"{inA == inB} {Exports.apply(inA, null, 2, a)} {Exports.apply(inA, null, 2, a)} {Exports.apply(inB, null, 2, b)}";
                }
            }
            """);
        Assert.Equal("False 3 5 3", Run<string>(user, "Run", program.State, program.Type("Module").GetMethod("Initialize")!.Invoke(null, [])));
    }

    private static int TableSizeOf(CompiledProgram program) => (int)program.Type("Module").GetField("TableSize")!.GetRawConstantValue()!;
}
