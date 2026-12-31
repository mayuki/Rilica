using System.Reflection;
using Microsoft.Extensions.Logging;
using Rilica.Runtime;
using Rilica.TestSupport;
using static Rilica.Compiler.Tests.TypedLibrary;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Exports that take and return structures themselves, and not pointers to them. How the IR has one depends on its size and its fields, and
/// on the version of clang: the workflow runs these with one of each kind (up to 20, and from 21).
/// </summary>
public sealed class StructureByValueTests
{
    /// <summary>
    /// Structures of each way in which they are passed: in the bytes of one or two registers, of pointers alone, of up to four floating-point
    /// numbers, and by the address of a copy.
    /// </summary>
    private static readonly (string Name, string Fields, int Size, int Align)[] s_structures =
    [
        .. Enumerable.Range(1, 24).Select(static size => ($"b{size}", $"unsigned char b[{size}];", size, 1)),
        ("packed", "int a __attribute__((packed)); char b;", 5, 1),
        ("ints", "int a, b, c;", 12, 4),
        ("shorts", "short a, b, c;", 6, 2),
        ("buffer", "char *base; unsigned long length;", 16, 8),
        ("p1", "void *a;", 8, 8),
        ("p2", "void *a[2];", 16, 8),
        ("p2f", "struct { void (*f)(void); } a; void *b;", 16, 8),
        ("f1", "float a;", 4, 4),
        ("f2", "float a, b;", 8, 4),
        ("f3", "float a[3];", 12, 4),
        ("f4", "struct { float a, b; } a[2];", 16, 4),
        ("f5", "float a[5];", 20, 4),
        ("d1", "double a;", 8, 8),
        ("d2", "double a, b;", 16, 8),
        ("d3", "double a, b, c;", 24, 8),
        ("d4", "struct { double a, b; } a; double b[2];", 32, 8),
        ("d5", "double a[5];", 40, 8),
        ("mixed", "float a; int b;", 8, 4),
        ("numbers", "double a; float b, c;", 16, 8),
        ("large", "long a[40];", 320, 8),
        ("aligned16", "_Alignas(16) long a[4];", 32, 16),
        ("aligned64", "_Alignas(64) char a; long b[7];", 64, 64),
        ("aligned_floats", "_Alignas(16) double a; double b;", 16, 16),

        // (with a field that no type of .NET has: only one to four of these alone are passed as such)
        ("extended", "long double a; int b[4];", 32, 16),
        ("extended5", "long double a[5];", 80, 16),
        ("half", "__fp16 a, b; int c;", 8, 4),
        ("vector", "__attribute__((vector_size(16))) int a; int b[4];", 32, 16),
    ];

    private static string TypesOf(IEnumerable<(string Name, string Fields, int Size, int Align)> structures) => string.Join(
        ", ",
        structures.Select(static s => $$"""
            "{{s.Name}}": { "kind": "struct", "tag": "{{s.Name}}", "size": {{s.Size}}, "align": {{s.Align}}, "fields": [{ "name": "bytes", "offset": 0, "type": "{{(s.Name is "p1" or "p2" or "p2f" ? $"void*[{s.Size / 8}]" : $"u8[{s.Size}]")}}" }] }
            """));

    /// <summary>All bytes of a structure have their way to C and back, among other arguments, and with none of what is beside it.</summary>
    [Theory]
    [InlineData("-O2", false, false)]
    [InlineData("-O0", false, false)]
    [InlineData("-O2", true, false)]
    [InlineData("-O2", false, true)]
    public void HaveAllTheirBytes(string level, bool holdsLock, bool isStatic)
    {
        // (more arguments than there are registers, so that some structures are passed on the stack)
        string source =
            "#include <stddef.h>\n" +
            (holdsLock ? "long current(void) __asm__(\"rilica.global.get.current\"); long now(void) { return current(); }\n" : "") +
            string.Concat(s_structures.Select(static s =>
                $$"""
                struct {{s.Name}} { {{s.Fields}} };
                _Static_assert(sizeof(struct {{s.Name}}) == {{s.Size}}, "{{s.Name}}");
                struct {{s.Name}} mix_{{s.Name}}(int a, struct {{s.Name}} x, double b, struct {{s.Name}} y, long c, struct {{s.Name}} z)
                {
                    struct {{s.Name}} r;
                    for (size_t i = 0; i < sizeof r; i++)
                        ((unsigned char *)&r)[i] = ((unsigned char *)&x)[i] + 3 * ((unsigned char *)&y)[i] + 7 * ((unsigned char *)&z)[i] + a + (int)b + c + i;
                    ((unsigned char *)&x)[0] = 0;
                    return r;
                }
                struct {{s.Name}} same_{{s.Name}}(struct {{s.Name}} x) { return x; }
                int first_{{s.Name}}(struct {{s.Name}} x) { return ((unsigned char *)&x)[0]; }

                """));
        string functions = string.Join(
            ", ",
            s_structures.Select(static s => $$"""
                "mix_{{s.Name}}": { "returns": "{{s.Name}}", "parameters": [
                  { "name": "a", "type": "i32" }, { "name": "x", "type": "{{s.Name}}" }, { "name": "b", "type": "f64" }, { "name": "y", "type": "{{s.Name}}" },
                  { "name": "c", "type": "i64" }, { "name": "z", "type": "{{s.Name}}" }] },
                "same_{{s.Name}}": { "returns": "{{s.Name}}", "parameters": [{ "name": "x", "type": "{{s.Name}}" }] },
                "first_{{s.Name}}": { "returns": "i32", "parameters": [{ "name": "x", "type": "{{s.Name}}" }] }
                """));

        using var program = Build(
            [source], $$""" "functions": { {{functions}} }, "types": { {{TypesOf(s_structures)}} } """,
            options =>
            {
                if (isStatic)
                {
                    options.StaticLink = true;
                    options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(typeof(LinearMemory).Assembly.Location), "Rilica.Runtime.dll"));
                }
            },
            clangOptions: [level]);

        Assert.Equal(holdsLock, program.Type("Exports").GetField("s_lock", BindingFlags.Static | BindingFlags.NonPublic) is not null);
        Assert.Equal(
            "",
            Use(
                program,
                $"var wrong = new System.Text.StringBuilder();\n{string.Concat(s_structures.Select(static s => $"wrong.Append(Check<{s.Name}>(&Exports.mix_{s.Name}, &Exports.same_{s.Name}, &Exports.first_{s.Name}));\n"))}return wrong.ToString();",
                """
                static string Check<T>(delegate*<int, T, double, T, long, T, T> mix, delegate*<T, T> same, delegate*<T, int> first) where T : unmanaged
                {
                    // (with something on both sides of each, which must not be seen or changed)
                    T* of = stackalloc T[9];
                    var all = new System.Span<byte>(of, 9 * sizeof(T));
                    byte* x = (byte*)&of[1], y = (byte*)&of[3], z = (byte*)&of[5], r = (byte*)&of[7];
                    System.Random.Shared.NextBytes(all);
                    byte[] expected = all.ToArray();
                    of[7] = mix(100, of[1], 2.5, of[3], 5, of[5]);
                    for (int i = 0; i < sizeof(T); i++)
                    {
                        expected[7 * sizeof(T) + i] = (byte)(x[i] + 3 * y[i] + 7 * z[i] + 107 + i);
                    }

                    if (!System.MemoryExtensions.SequenceEqual<byte>(all, expected)) return $"{typeof(T).Name}: mix; ";
                    of[7] = same(of[1]);
                    all.Slice(sizeof(T), sizeof(T)).CopyTo(System.MemoryExtensions.AsSpan(expected, 7 * sizeof(T)));
                    if (!System.MemoryExtensions.SequenceEqual<byte>(all, expected)) return $"{typeof(T).Name}: same; ";
                    return first(of[1]) == x[0] ? "" : $"{typeof(T).Name}: first; ";
                }
                """));
    }

    [Fact]
    public void AreThoseOfTheHeaderInCSharp()
    {
        const string Source =
            """
            #include <stdarg.h>
            typedef struct { char *base; unsigned long len; } uv_buf_t;
            uv_buf_t uv_buf_init(char *base, unsigned len) { uv_buf_t buf = { base, len }; return buf; }
            typedef struct { union { int int32; double float64; void *ptr; } u; long tag; } JSValue;
            JSValue JS_NewInt32(void *ctx, int value) { JSValue v = { { value }, 0 }; return v; }
            int JS_ToInt32(void *ctx, int *result, JSValue value) { *result = value.u.int32; return value.tag; }
            typedef struct { double x, y; } point;
            point middle(point a, point b) { point r = { (a.x + b.x) / 2, (a.y + b.y) / 2 }; return r; }
            typedef struct { unsigned low : 4, high : 28; int all; } bits;
            bits bits_of(unsigned low, unsigned high) { bits b = { low, high, low + high }; return b; }
            unsigned sum_of(bits b) { return b.low * 1000 + b.high + b.all; }
            int sum(point first, int count, ...)
            {
                va_list list;
                va_start(list, count);
                int sum = first.x + first.y;
                while (count-- > 0) sum += va_arg(list, int);
                va_end(list);
                return sum;
            }
            """;
        using var program = Build(
            Source,
            """
            "functions": {
              "uv_buf_init": { "returns": "uv_buf_t", "parameters": [{ "name": "base", "type": "u8*" }, { "name": "len", "type": "u32" }] },
              "JS_NewInt32": { "returns": "JSValue", "parameters": [{ "name": "ctx", "type": "void*" }, { "name": "value", "type": "i32" }] },
              "JS_ToInt32": { "returns": "i32", "parameters": [{ "name": "ctx", "type": "void*" }, { "name": "result", "type": "i32*" }, { "name": "value", "type": "JSValue" }] },
              "middle": { "returns": "point", "parameters": [{ "name": "a", "type": "point" }, { "name": "b", "type": "point" }] },
              "bits_of": { "returns": "bits", "parameters": [{ "name": "low", "type": "u32" }, { "name": "high", "type": "u32" }] },
              "sum_of": { "returns": "u32", "parameters": [{ "name": "b", "type": "bits" }] },
              "sum": { "returns": "i32", "parameters": [{ "name": "first", "type": "point" }, { "name": "count", "type": "i32" }], "variadic": true }
            },
            "types": {
              "uv_buf_t": { "kind": "struct", "size": 16, "align": 8, "fields": [{ "name": "base", "offset": 0, "type": "u8*" }, { "name": "len", "offset": 8, "type": "u64" }] },
              "JSValue": { "kind": "struct", "size": 16, "align": 8, "fields": [{ "name": "u", "offset": 0, "type": "JSValue_u" }, { "name": "tag", "offset": 8, "type": "i64" }] },
              "JSValue_u": { "kind": "union", "size": 8, "align": 8, "fields": [
                { "name": "int32", "offset": 0, "type": "i32" }, { "name": "float64", "offset": 0, "type": "f64" }, { "name": "ptr", "offset": 0, "type": "void*" }] },
              "point": { "kind": "struct", "size": 16, "align": 8, "fields": [{ "name": "x", "offset": 0, "type": "f64" }, { "name": "y", "offset": 8, "type": "f64" }] },
              "bits": { "kind": "struct", "size": 8, "align": 4, "fields": [{ "name": "all", "offset": 4, "type": "i32" }], "omitted": { "low": "a bit-field", "high": "a bit-field" } }
            }
            """);

        Assert.Equal("uv_buf_t uv_buf_init(Byte* base, UInt32 len)", SignatureOf(program, "uv_buf_init"));
        Assert.Equal("Int32 JS_ToInt32(Void* ctx, Int32* result, JSValue value)", SignatureOf(program, "JS_ToInt32"));
        Assert.Equal("Int32 sum(point first, Int32 count, Void* arguments)", SignatureOf(program, "sum"));

        // (what C# has no field for is still there in what C has made)
        Assert.Equal(
            "True 4000000000 | 0 -42 | 2 3 | 105 7105 | 18",
            Use(
                program,
                """
                byte text;
                uv_buf_t buffer = Exports.uv_buf_init(&text, 4000000000);
                int back;
                int error = Exports.JS_ToInt32(null, &back, Exports.JS_NewInt32(null, -42));
                point middle = Exports.middle(new() { x = 1, y = 2 }, new() { x = 3, y = 4 });
                bits made = Exports.bits_of(7, 98);
                int all = made.all;
                made.all = 7;
                long* arguments = stackalloc long[8];
                (arguments[0], arguments[1]) = (4, 5);
                return $"{buffer.@base == &text} {buffer.len} | {error} {back} | {middle.x} {middle.y} | {all} {Exports.sum_of(made)} | {Exports.sum(new() { x = 4, y = 5 }, 2, arguments)}";
                """));
    }

    /// <summary>C may count on the alignment that it gives a type, which .NET gives neither an argument nor a local variable beyond 8 bytes.</summary>
    [Fact]
    public void AreWhereTheirAlignmentIs()
    {
        const string Structures = "struct a16 { _Alignas(16) long a[4]; }; struct a128 { _Alignas(128) char a[128]; };\n";
        string Functions(string name) =>
            $$"""
            int low_{{name}}(int first, struct {{name}} x, struct {{name}} y) { return low(&x) | low(&y); }
            struct {{name}} result_{{name}}(int first) { struct {{name}} r; set_low(&r); return r; }

            """;
        using var program = Build(
            [
                $"{Structures}int low(void *p); void set_low(void *p);\n{Functions("a16")}{Functions("a128")}",
                "int low(void *p) { return (long)p & 127; }\nvoid set_low(void *p) { *(long *)p = (long)p & 127; }",
            ],
            $$"""
            "functions": {
              "low_a16": { "returns": "i32", "parameters": [{ "name": "first", "type": "i32" }, { "name": "x", "type": "a16" }, { "name": "y", "type": "a16" }] },
              "low_a128": { "returns": "i32", "parameters": [{ "name": "first", "type": "i32" }, { "name": "x", "type": "a128" }, { "name": "y", "type": "a128" }] },
              "result_a16": { "returns": "a16", "parameters": [{ "name": "first", "type": "i32" }] },
              "result_a128": { "returns": "a128", "parameters": [{ "name": "first", "type": "i32" }] } },
            "types": { {{TypesOf([("a16", "", 32, 16), ("a128", "", 128, 128)])}} }
            """);

        // (at other depths of the stack, which is at a multiple of 16 of its own for some)
        Assert.Equal(
            "0 0, 0 0",
            Use(
                program,
                """
                int argument16 = 0, argument128 = 0, result16 = 0, result128 = 0;
                Deeper(8);
                return $"{argument16 % 16} {argument128}, {result16 % 16} {result128}";
                void Deeper(int depth)
                {
                    byte* here = stackalloc byte[8 * depth + 1];
                    here[8 * depth] = 1;
                    argument16 |= Exports.low_a16(here[8 * depth], default, default);
                    argument128 |= Exports.low_a128(here[8 * depth], default, default);
                    a16 a = Exports.result_a16(here[8 * depth]);
                    a128 b = Exports.result_a128(here[8 * depth]);
                    result16 |= *(int*)&a;
                    result128 |= *(int*)&b;
                    if (depth > 0) Deeper(depth - 1);
                }
                """));
    }

    private static string Items(int size, string returns, string type) =>
        $$"""
        "functions": { "f": { "returns": "{{returns}}", "parameters": [{ "name": "a", "type": "{{type}}", "c": "struct s" }] } },
        "types": { "s": { "kind": "struct", "size": {{size}}, "align": 1, "fields": [] } }
        """;

    [Theory]
    [InlineData("struct s { int a[3]; }; int f(struct s a) { return a.a[2]; }", 20, "i32", "s", "parameter 1 'a' is 'struct s' (20 bytes) in lib.types.json, and [2 x i64] in the program")]
    [InlineData("struct s { int a[3]; }; int f(struct s a) { return a.a[2]; }", 8, "i32", "s", "parameter 1 'a' is 'struct s' (8 bytes) in lib.types.json, and [2 x i64] in the program")]
    [InlineData("struct s { double a, b; }; int f(struct s a) { return a.b; }", 24, "i32", "s", "parameter 1 'a' is 'struct s' (24 bytes) in lib.types.json, and [2 x double] in the program")]
    [InlineData("struct s { long a[3]; }; int f(struct s a) { return a.a[2]; }", 12, "i32", "s", "parameter 1 'a' is 'struct s' (12 bytes) in lib.types.json, and ptr in the program")]
    [InlineData("struct s { int a[2]; }; int f(struct s *a) { return a->a[1]; }", 16, "i32", "s", "parameter 1 'a' is 'struct s' (16 bytes) in lib.types.json, and ptr in the program")]
    [InlineData("struct s { int a[3]; }; int f(struct s a) { return a.a[2]; }", 12, "i32", "i64", "parameter 1 'a' is 'struct s' (i64) in lib.types.json, and [2 x i64] in the program")]
    [InlineData("struct s { int a[3]; }; struct s f(int a) { struct s s = { a }; return s; }", 8, "s", "i32", "the result is s (8 bytes) in lib.types.json, and [2 x i64] in the program")]
    [InlineData("struct s { char a[3]; }; struct s f(int a) { struct s s = { a }; return s; }", 4, "s", "i32", "the result is s (4 bytes) in lib.types.json, and i24 in the program")]
    [InlineData("struct s { long a[3]; }; struct s f(int a) { struct s s = { a }; return s; }", 16, "s", "i32", "the result is s (16 bytes) in lib.types.json, and a structure of 24 bytes in the program")]
    [InlineData("struct s { long a[3]; }; struct s f(int a) { struct s s = { a }; return s; }", 16, "void", "i32", "the result is void in lib.types.json, and a structure of 24 bytes in the program")]
    [InlineData("struct s { long a[40]; }; struct s f(int a) { struct s s = { a }; return s; }", 24, "s", "i32", "the result is s (24 bytes) in lib.types.json, and a structure of 320 bytes in the program")]
    [InlineData("void f(int a) { }", 24, "s", "i32", "the result is s (24 bytes) in lib.types.json, and void in the program")]
    [InlineData("struct s { long a[3]; }; struct s f(int a, int b) { struct s s = { a }; return s; }", 24, "s", "i32", "it has 1 parameter in lib.types.json, and 2 in the program")]
    public void ADifferenceStopsTheCompilation(string source, int size, string returns, string type, string message) =>
        Assert.StartsWith($"the header and the compiled code disagree about 'f':\n  {message}\n  note: ", ErrorOf(source, Items(size, returns, type)));

    /// <summary>The address of a copy is as much a pointer as a structure of one pointer is from clang 21 on: the fields tell them apart.</summary>
    [Theory]
    [InlineData("i64", false)]
    [InlineData("i32[2]", false)]
    [InlineData("number", false)]
    [InlineData("i64*", true)]
    [InlineData("void*[1]", true)]
    [InlineData("pointer", true)]
    public void TheAddressOfACopyIsNoStructureOfNumbers(string field, bool isOfPointers)
    {
        const string Source = "struct s { long a[3]; }; int f(struct s a) { return a.a[2]; }";
        string items =
            $$"""
            "functions": { "f": { "returns": "i32", "parameters": [{ "name": "a", "type": "s", "c": "struct s" }] } },
            "types": {
              "s": { "kind": "struct", "size": 8, "align": 8, "fields": [{ "name": "a", "offset": 0, "type": "{{field}}" }] },
              "number": { "kind": "union", "size": 8, "align": 8, "fields": [{ "name": "a", "offset": 0, "type": "void*" }, { "name": "b", "offset": 0, "type": "u64" }] },
              "pointer": { "kind": "union", "size": 8, "align": 8, "fields": [{ "name": "a", "offset": 0, "type": "void*" }, { "name": "b", "offset": 0, "type": "s*" }] } }
            """;
        if (isOfPointers)
        {
            // (which nothing in the IR tells from such a structure)
            using var program = Build([Source], items);
            return;
        }

        Assert.StartsWith(
            "the header and the compiled code disagree about 'f':\n  parameter 1 'a' is 'struct s' (8 bytes) in lib.types.json, and ptr in the program\n  note: ",
            ErrorOf(Source, items));
    }

    /// <summary>What is passed as no structure of a description is known to be is no difference: the function keeps the types of the program.</summary>
    [Theory]
    [InlineData("struct s { __int128 a; }; int f(struct s a) { return a.a; }", 16, "i32", "s", "its parameter 'a' is a structure as i128")]
    [InlineData("struct s { __int128 a; }; struct s f(int a) { struct s s = { a }; return s; }", 16, "s", "i32", "its result is a structure as i128")]
    [InlineData("struct s { long double a, b; }; int f(struct s a) { return a.b; }", 32, "i32", "s", "its parameter 'a' is a structure as [2 x fp128]")]
    [InlineData("typedef __attribute__((vector_size(16))) int v; struct s { v a, b; }; int f(struct s a) { return a.b[0]; }", 32, "i32", "s", "its parameter 'a' is a structure as [2 x <4 x i32>]")]
    [InlineData("struct s { _Alignas(16) int a; }; int f(struct s a) { return a.a; }", 16, "i32", "s", "its parameter 'a' is a structure as i128")]
    [InlineData("struct s { __fp16 a, b; }; struct s f(int a) { struct s s = { a }; return s; }", 4, "s", "i32", "its result is a structure as %struct.s")]
    [InlineData("typedef union { int a; float b; } s __attribute__((transparent_union)); int f(s a) { return a.a; }", 4, "i32", "s", "its parameter 'a' is a structure as i32")]
    [InlineData("struct s { }; int f(struct s a, int b) { return b; }", 0, "i32", "s", "it takes or returns 's', which has no bytes")]
    [InlineData("struct s { }; struct s f(int a) { struct s s; return s; }", 0, "s", "i32", "it takes or returns 's', which has no bytes")]
    public void KeepsTheTypesOfTheProgramWhereItIsPassedInAnotherWay(string source, int size, string returns, string type, string reason)
    {
        var log = new Collector();
        using var program = Build([source], Items(size, returns, type), log: log);

        Assert.All(program.Type("Exports").GetMethod("f")!.GetParameters(), static p => Assert.Null(p.Name));
        Assert.Contains($"0 of the 1 exported functions have the types of lib.types.json; f: {reason}", log.Messages);
    }

    /// <summary>Keeps what is logged.</summary>
    private sealed class Collector : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
