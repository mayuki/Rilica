using System.Reflection;
using System.Text;
using Rilica.Compiler.Types;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The exports of a library that has a description of its headers (<see cref="CompilerOptions.Types"/>): their methods have the types
/// of C, and what the description says that the program is not stops the compilation. The descriptions are written by hand here.
/// </summary>
public sealed unsafe class TypedExportTests
{
    private const string Head = """ "schema": 1, "target": "aarch64-unknown-linux-musl", "abi": { "pointer": 8, "long": 8, "charIsSigned": false } """;

    private static TypeDescription Describe(string items) => TypeDescription.Read(Encoding.UTF8.GetBytes($"{{ {Head}, {items} }}"), "lib.types.json");

    private static CompiledProgram Build(
        string source, string? items, Action<CompilerOptions>? compile = null, string triple = Clang.TripleAArch64, AddressModel model = AddressModel.Host, Action<LinkOptions>? link = null) =>
        CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Triple = triple,
            Link = options =>
            {
                options.AddressModel = model;
                link?.Invoke(options);
            },
            Compile = options =>
            {
                options.Types = items is null ? null : Describe(items);
                compile?.Invoke(options);
            },
        });

    private static string ErrorOf(string source, string items, Action<CompilerOptions>? compile = null) =>
        Assert.Throws<CompileException>(() => Build(source, items, compile)).Message;

    /// <summary>An export as C# shows it.</summary>
    private static string SignatureOf(CompiledProgram program, string name)
    {
        var method = program.Type("Exports").GetMethod(name)!;
        return $"{method.ReturnType.Name} {name}({string.Join(", ", method.GetParameters().Select(static p => $"{p.ParameterType.Name} {p.Name}"))})";
    }

    private static object? Use(CompiledProgram program, string body, string members = "") =>
        program.LoadUser(
            $$"""
            using Rilica.Test.Program;
            public static unsafe class User
            {
                {{members}}
                public static object Run()
                {
                    {{body}}
                }
            }
            """).GetType("User")!.GetMethod("Run")!.Invoke(null, null);

    private const string Compress =
        """
        typedef struct z_stream_s { const unsigned char *next_in; unsigned avail_in; struct internal_state *state; } z_stream;
        struct internal_state { int level; };
        enum shape_kind { SHAPE_CIRCLE, SHAPE_SQUARE };
        int compress2(unsigned char *dest, unsigned long *destLen, const unsigned char *source, unsigned long sourceLen, int level)
        {
            for (unsigned long i = 0; i < sourceLen; i++) dest[i] = source[i] + level;
            *destLen = sourceLen;
            return -3;
        }
        int inflate(z_stream *strm, int flush) { return strm->avail_in + flush; }
        struct internal_state *stateOf(z_stream *strm) { return strm->state; }
        const char *zlibVersion(void) { return "1.3.1"; }
        enum shape_kind flip(enum shape_kind kind) { return kind == SHAPE_CIRCLE ? SHAPE_SQUARE : SHAPE_CIRCLE; }
        double scale(float value, double by) { return value * by; }
        int apply(int (*function)(int), void *data) { return function ? 1 : 2; }
        long undeclared(void *p) { return (long)p; }
        """;

    private const string CompressTypes =
        """
        "functions": {
          "compress2": { "returns": "i32", "parameters": [
            { "name": "dest", "type": "u8*" }, { "name": "destLen", "type": "u64*" }, { "name": "source", "type": "u8*" },
            { "name": "sourceLen", "type": "u64" }, { "name": "level", "type": "i32" }] },
          "inflate": { "returns": "i32", "parameters": [{ "name": "strm", "type": "z_stream*" }, { "name": "flush", "type": "i32" }] },
          "stateOf": { "returns": "internal_state*", "parameters": [{ "name": "strm", "type": "z_stream*" }] },
          "zlibVersion": { "returns": "u8*", "parameters": [] },
          "flip": { "returns": "shape_kind", "parameters": [{ "name": "kind", "type": "shape_kind" }] },
          "scale": { "returns": "f64", "parameters": [{ "name": "value", "type": "f32" }, { "name": "by", "type": "f64" }] },
          "apply": { "returns": "i32", "parameters": [{ "name": "function", "type": "func*" }, { "name": "data", "type": "void*" }] },
          "notThere": { "returns": "i32", "parameters": [] }
        },
        "types": {
          "z_stream": { "kind": "struct", "tag": "z_stream_s", "typedef": "z_stream", "size": 24, "align": 8, "fields": [
            { "name": "next_in", "offset": 0, "type": "u8*" }, { "name": "avail_in", "offset": 8, "type": "u32" }, { "name": "state", "offset": 16, "type": "internal_state*" }] },
          "internal_state": { "kind": "opaque", "tag": "internal_state" },
          "shape_kind": { "kind": "enum", "type": "u32", "members": { "SHAPE_CIRCLE": 0, "SHAPE_SQUARE": 1 } }
        }
        """;

    [Fact]
    public void ExportsHaveTheTypesOfTheirHeader()
    {
        using var program = Build(Compress, CompressTypes);

        Assert.Equal("Int32 compress2(Byte* dest, UInt64* destLen, Byte* source, UInt64 sourceLen, Int32 level)", SignatureOf(program, "compress2"));
        Assert.Equal("Int32 inflate(z_stream* strm, Int32 flush)", SignatureOf(program, "inflate"));
        Assert.Equal("internal_state* stateOf(z_stream* strm)", SignatureOf(program, "stateOf"));
        Assert.Equal("Byte* zlibVersion()", SignatureOf(program, "zlibVersion"));
        Assert.Equal("shape_kind flip(shape_kind kind)", SignatureOf(program, "flip"));
        Assert.Equal("Double scale(Single value, Double by)", SignatureOf(program, "scale"));
        Assert.Equal("Int32 apply(Void* function, Void* data)", SignatureOf(program, "apply"));

        // (what the header does not have is as it is without one)
        Assert.Equal("Int64 undeclared(Void* )", SignatureOf(program, "undeclared"));
        Assert.Null(program.Type("Exports").GetMethod("notThere"));
        Assert.Equal(
            ["internal_state", "shape_kind", "z_stream"],
            program.Assembly.GetExportedTypes().Where(static type => type.IsValueType).Select(static type => type.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["SHAPE_CIRCLE", "SHAPE_SQUARE"], program.Type("shape_kind").GetEnumNames());
        Assert.Equal(typeof(uint), program.Type("shape_kind").GetEnumUnderlyingType());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CSharpCallsThemWithoutACast(bool holdsLock)
    {
        // (a register global is what a program has a lock for, inside of which its functions are called)
        using var program = Build(Compress + (holdsLock ? "long current(void) __asm__(\"rilica.global.get.current\"); long now(void) { return current(); }" : ""), CompressTypes);
        Assert.Equal(holdsLock, program.Type("Exports").GetField("s_lock", BindingFlags.Static | BindingFlags.NonPublic) is not null);
        Assert.Equal(
            "-3 3 6 7 8 | 1 2 | 1.3.1 | SHAPE_SQUARE SHAPE_CIRCLE | 3 | 2",
            Use(
                program,
                """
                byte* from = stackalloc byte[] { 1, 2, 3 }, to = stackalloc byte[3];
                ulong length = 0;
                int error = Exports.compress2(to, &length, from, 3, 5);
                byte* strm = stackalloc byte[sizeof(z_stream)];
                ((int*)strm)[2] = 1;
                ((long*)strm)[2] = 2;
                internal_state* state = Exports.stateOf((z_stream*)strm);
                return $"{error} {length} {to[0]} {to[1]} {to[2]} | {Exports.inflate((z_stream*)strm, 0)} {(long)state} | {new string((sbyte*)Exports.zlibVersion())} | " +
                    $"{Exports.flip(shape_kind.SHAPE_CIRCLE)} {Exports.flip(shape_kind.SHAPE_SQUARE)} | {Exports.scale(1.5f, 2)} | {Exports.apply(null, null)}";
                """));
    }

    [Fact]
    public void AResultHasTheBitsOfItsTypeAlone()
    {
        const string Source =
            """
            unsigned char u8(int v) { return v; }
            signed char i8(int v) { return v; }
            unsigned short u16(int v) { return v; }
            short i16(int v) { return v; }
            _Bool odd(const unsigned char *v) { return *v & 1; }
            int isTrue(_Bool v) { return v ? 1 : 0; }
            int number(_Bool v) { return v; }
            int low(unsigned char a, signed char b, unsigned short c, short d) { return a + b + c + d; }
            """;
        using var program = Build(
            Source,
            """
            "functions": {
              "u8": { "returns": "u8", "parameters": [{ "name": "v", "type": "i32" }] },
              "i8": { "returns": "i8", "parameters": [{ "name": "v", "type": "i32" }] },
              "u16": { "returns": "u16", "parameters": [{ "name": "v", "type": "i32" }] },
              "i16": { "returns": "i16", "parameters": [{ "name": "v", "type": "i32" }] },
              "odd": { "returns": "bool", "parameters": [{ "name": "v", "type": "u8*" }] },
              "isTrue": { "returns": "i32", "parameters": [{ "name": "v", "type": "bool" }] },
              "number": { "returns": "i32", "parameters": [{ "name": "v", "type": "bool" }] },
              "low": { "returns": "i32", "parameters": [{ "name": "a", "type": "u8" }, { "name": "b", "type": "i8" }, { "name": "c", "type": "u16" }, { "name": "d", "type": "i16" }] }
            }
            """);
        const string Any = "static bool Any(byte value) => *(bool*)&value;";
        Assert.Equal(
            "255 0 | -1 127 | 65535 0 | -1 -32768 | True False | 65790 | 1 1 0",
            Use(
                program,
                """
                byte one = 3, two = 2;
                return $"{Exports.u8(-1)} {Exports.u8(256)} | {Exports.i8(255)} {Exports.i8(127)} | {Exports.u16(-1)} {Exports.u16(65536)} | " +
                    $"{Exports.i16(65535)} {Exports.i16(32768)} | {Exports.odd(&one)} {Exports.odd(&two)} | {Exports.low(255, -1, 65535, 1)} | " +
                    $"{Exports.isTrue(Any(2))} {Exports.number(Any(2))} {Exports.number(false)}";
                """,
                Any));
    }

    [Fact]
    public void VariableArgumentsAreAPointerAfterTheOthers()
    {
        const string Source =
            """
            int count(const char *format, ...) { __builtin_va_list list; __builtin_va_start(list, format); int v = __builtin_va_arg(list, int); __builtin_va_end(list); return v; }
            int other(int arguments, ...) { return arguments; }
            """;
        using var program = Build(
            Source,
            """
            "functions": {
              "count": { "returns": "i32", "parameters": [{ "name": "format", "type": "u8*" }], "variadic": true },
              "other": { "returns": "i32", "parameters": [{ "name": "arguments", "type": "i32" }], "variadic": true }
            }
            """);
        Assert.Equal("Int32 count(Byte* format, Void* arguments)", SignatureOf(program, "count"));
        Assert.Equal("Int32 other(Int32 arguments, Void* arguments_)", SignatureOf(program, "other"));
        Assert.Equal(7, Use(program, "long* arguments = stackalloc long[8]; arguments[0] = 7; return Exports.count(null, arguments);"));
    }

    [Fact]
    public void AStructureByValueLeavesAFunctionAsItIs()
    {
        using var program = Build(
            """
            struct pair { long a, b; };
            long sum(struct pair p) { return p.a + p.b; }
            struct pair make(long a) { struct pair p = { a, a }; return p; }
            long first(const struct pair *p) { return p->a; }
            """,
            """
            "functions": {
              "sum": { "returns": "i64", "parameters": [{ "name": "p", "type": "pair" }] },
              "make": { "returns": "pair", "parameters": [{ "name": "a", "type": "i64" }] },
              "first": { "returns": "i64", "parameters": [{ "name": "p", "type": "pair*" }] }
            },
            "types": { "pair": { "kind": "struct", "size": 16, "align": 8, "fields": [] } }
            """);
        Assert.Equal("Int64 sum(Int64 , Int64 )", SignatureOf(program, "sum"));
        Assert.Equal("Void make(Void* , Int64 )", SignatureOf(program, "make"));
        Assert.Equal("Int64 first(pair* p)", SignatureOf(program, "first"));
    }

    [Fact]
    public void ATypeIsAsLargeAsInC()
    {
        using var program = Build(
            "long f(void *p) { return 0; }",
            """
            "functions": { "f": { "returns": "i64", "parameters": [{ "name": "p", "type": "packed*" }] } },
            "types": {
              "packed": { "kind": "struct", "size": 9, "align": 1, "fields": [] },
              "aligned": { "kind": "struct", "size": 256, "align": 256, "fields": [] },
              "both": { "kind": "union", "size": 8, "align": 8, "fields": [] },
              "nothing": { "kind": "struct", "size": 0, "align": 1, "fields": [] },
              "unknown": { "kind": "opaque" },
              "small": { "kind": "enum", "type": "i8", "members": { "MINUS": -1 } }
            }
            """);
        Assert.Equal(
            "9 256 8 1 1 1 27",
            Use(
                program,
                "packed* three = stackalloc packed[3]; return $\"{sizeof(packed)} {sizeof(aligned)} {sizeof(both)} {sizeof(nothing)} {sizeof(unknown)} {sizeof(small)} {(byte*)(three + 3) - (byte*)three}\";"));
    }

    // ---- What does not fit ----

    [Theory]
    [InlineData("int f(int a, int b) { return a; }", "i32", "\"name\": \"a\", \"type\": \"i32\"", "it has 1 parameter in lib.types.json, and 2 in the program")]
    [InlineData("int f(int a) { return a; }", "i32", "\"name\": \"a\", \"type\": \"u64\", \"c\": \"uLong\"", "parameter 1 'a' is 'uLong' (u64) in lib.types.json, and i32 in the program")]
    [InlineData("int f(long a) { return a; }", "i32", "\"name\": \"a\", \"type\": \"u8*\"", "parameter 1 'a' is u8* in lib.types.json, and i64 in the program")]
    [InlineData("int f(void *a) { return !a; }", "i32", "\"name\": \"a\", \"type\": \"i64\"", "parameter 1 'a' is i64 in lib.types.json, and ptr in the program")]
    [InlineData("int f(double a) { return a; }", "i32", "\"name\": \"a\", \"type\": \"i64\"", "parameter 1 'a' is i64 in lib.types.json, and double in the program")]
    [InlineData("int f(float a) { return a; }", "i32", "\"name\": \"a\", \"type\": \"f64\"", "parameter 1 'a' is f64 in lib.types.json, and float in the program")]
    [InlineData("int f(char a) { return a; }", "i32", "\"name\": \"a\", \"type\": \"bool\"", "parameter 1 'a' is bool in lib.types.json, and i8 in the program")]
    [InlineData("int f(char a) { return a; }", "i32", "\"name\": \"a\", \"type\": \"kind\"", "parameter 1 'a' is kind (u32) in lib.types.json, and i8 in the program")]
    [InlineData("void f(int a) { }", "i32", "\"name\": \"a\", \"type\": \"i32\"", "the result is i32 in lib.types.json, and void in the program")]
    [InlineData("int f(int a) { return a; }", "void", "\"name\": \"a\", \"type\": \"i32\"", "the result is void in lib.types.json, and i32 in the program")]
    [InlineData("int f(int a, ...) { return a; }", "i32", "\"name\": \"a\", \"type\": \"i32\"", "it takes variable arguments in the program, and none in lib.types.json")]
    public void ADifferenceStopsTheCompilation(string source, string returns, string parameter, string message)
    {
        string items = $$"""
            "functions": { "f": { "returns": "{{returns}}", "parameters": [{ {{parameter}} }] } },
            "types": { "kind": { "kind": "enum", "type": "u32", "members": {} } }
            """;
        Assert.StartsWith($"the header and the compiled code disagree about 'f':\n  {message}\n  note: ", ErrorOf(source, items));

        // The function keeps what the program says of it where its types are not wanted
        using var program = Build(source, items, static options => options.Untyped.Add("f"));
        Assert.All(program.Type("Exports").GetMethod("f")!.GetParameters(), static p => Assert.Null(p.Name));
    }

    [Fact]
    public void TellsOfVariableArgumentsThatTheProgramDoesNotTake() => Assert.Contains(
        "it takes variable arguments in lib.types.json, and none in the program",
        ErrorOf("int f(int a) { return a; }", """ "functions": { "f": { "returns": "i32", "parameters": [{ "name": "a", "type": "i32" }], "variadic": true } } """));

    [Fact]
    public void TellsOfANameThatIsNotInTheDescription()
    {
        const string Source = "int f(int a) { return a; }";
        const string Items = """ "functions": { "f": { "returns": "i32", "parameters": [{ "name": "a", "type": "i32" }] } }, "skipped": { "g": "long double" } """;
        Assert.Equal("--untyped: lib.types.json has no function or variable 'F'", ErrorOf(Source, Items, static options => options.Untyped.Add("F")));
        using var program = Build(Source, Items, static options => options.Untyped.Add("g"));
        Assert.Equal("Int32 f(Int32 a)", SignatureOf(program, "f"));
    }

    [Fact]
    public void TellsOfEveryFunctionThatIsAnother()
    {
        string error = ErrorOf(
            "int f(int a) { return a; } int g(int a) { return a; } int h(int a) { return a; }",
            """
            "functions": {
              "f": { "returns": "i32", "parameters": [] },
              "g": { "returns": "i32", "parameters": [{ "name": "a", "type": "i32" }] },
              "h": { "returns": "i64", "parameters": [{ "name": "a", "type": "i32" }] }
            }
            """);
        Assert.Contains("'f':", error);
        Assert.DoesNotContain("'g':", error);
        Assert.Contains("'h':", error);
    }

    [Fact]
    public void AnAliasIsComparedWithTheFunctionThatItNames()
    {
        const string Source = "long whole(long a) { return a; } extern __typeof__(whole) other __attribute__((alias(\"whole\")));";
        static void ExportOther(LinkOptions options) => options.Exports.Add("other");
        using var program = Build(Source, """ "functions": { "other": { "returns": "u64", "parameters": [{ "name": "a", "type": "u64" }] } } """, link: ExportOther);
        Assert.Equal("UInt64 other(UInt64 a)", SignatureOf(program, "other"));
        Assert.Equal("Int64 whole(Int64 )", SignatureOf(program, "whole"));

        var error = Assert.Throws<CompileException>(() => Build(
            Source, """ "functions": { "other": { "returns": "i32", "parameters": [{ "name": "a", "type": "u64" }] } } """, link: ExportOther));
        Assert.Contains("'other':", error.Message);
    }

    [Fact]
    public void ADescriptionOfNoneOfTheExportsIsAnError()
    {
        const string Other = """ "functions": { "g": { "returns": "i32", "parameters": [] } }, "skipped": { "wide": "long double" } """;
        Assert.StartsWith("the exported function 'f' is not declared in lib.types.json\n  note: ", ErrorOf("int f(void) { return 0; }", Other));
        Assert.StartsWith("none of the 2 exported functions is declared in lib.types.json\n  note: ", ErrorOf("int f(void) { return 0; } int h(void) { return 0; }", Other));

        // One is declared whose type cannot be described, and nothing is exported
        Build("int wide(void) { return 0; }", Other).Dispose();
        Build("static int f(void) { return 0; }", Other).Dispose();
    }

    [Fact]
    public void IsForALibraryForLinuxWithAddressesOfTheHost()
    {
        const string Source = "int f(void) { return 0; }", Items = """ "functions": { "f": { "returns": "i32", "parameters": [] } } """;
        string ErrorWith(Action<CompilerOptions>? compile = null, string triple = Clang.TripleAArch64, AddressModel model = AddressModel.Host) =>
            Assert.Throws<CompileException>(() => Build(Source, Items, compile, triple, model)).Message;

        Assert.Equal("the types of C headers are for a library whose pointers are addresses of the host", ErrorWith(model: AddressModel.Isolated));
        Assert.Equal("the types of C headers are for a library whose state is in static fields", ErrorWith(static options => options.StateMode = StateMode.Instance));
        Assert.Equal("the types of C headers are for a library for Linux on AArch64", ErrorWith(triple: Clang.Triple));
        Assert.Equal(
            "lib.types.json is for x86_64-unknown-linux-musl, and the program is for Linux on AArch64",
            ErrorWith(static options => options.Types = options.Types! with { Target = "x86_64-unknown-linux-musl" }));
    }

    // ---- The names ----

    [Fact]
    public void ATypeWhoseNameTheCompilerHasGetsAnother()
    {
        using var program = Build(
            "int f(void *a, void *b, void *c, void *d) { return 0; }",
            """
            "functions": { "f": { "returns": "i32", "parameters": [
              { "name": "a", "type": "Exports*" }, { "name": "b", "type": "F12*" }, { "name": "c", "type": "Frame64*" }, { "name": "d", "type": "Exports_*" }] } },
            "types": {
              "Exports": { "kind": "opaque" }, "Exports_": { "kind": "opaque" }, "F12": { "kind": "opaque" }, "Frame64": { "kind": "opaque" },
              "F": { "kind": "opaque" }, "Frame6x": { "kind": "opaque" }
            }
            """);
        Assert.Equal("Int32 f(Exports__* a, F12_* b, Frame64_* c, Exports_* d)", SignatureOf(program, "f"));
        Assert.True(program.Type("F").IsValueType);
        Assert.True(program.Type("Frame6x").IsValueType);
    }

    /// <summary>Everything that the compiler puts into a library's namespace has a name that it keeps from the types of C.</summary>
    [Fact]
    public void TheCompilerKnowsTheNamesOfItsOwnTypes()
    {
        using var program = Build(
            """
            extern int given(int);
            extern int use(char *);
            _Thread_local int each = 3;
            int shared; int *p = &shared;
            int large(int n) { char room[5000]; for (int i = 0; i < n; i++) room[i] = i; int s = 0; for (int i = 0; i < n; i++) s += room[(i * 7) % n]; return s; }
            int call(int (*function)(int), int v) { return function(v) + given(v) + each; }
            """,
            items: null);
        var names = program.Assembly.GetTypes().Where(static type => type.Namespace == "Rilica.Test.Program").Select(static type => type.Name).ToList();

        Assert.Contains("Callbacks", names);
        Assert.Contains("FunctionPointers", names);
        Assert.Contains("Imports", names);
        Assert.Contains(names, static name => name.StartsWith("Frame", StringComparison.Ordinal));
        Assert.All(names, static name => Assert.True(ModuleCompiler.IsNameOfCompiler(name), name));
    }
}
