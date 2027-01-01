using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;
using static Rilica.Compiler.Tests.TypedLibrary;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The types that pointers to functions have in C# where the description names them: a method of C# is given to C as
/// <c>new(&amp;Method)</c>, and what is no pointer to a function of the type does not compile.
/// </summary>
public sealed class TypedCallbackTests
{
    private const string Source =
        """
        typedef int (*row_func)(void *user, unsigned columns, char **values);
        typedef long compare(const int *, const int *);
        struct stream { void *(*alloc)(void *, unsigned, unsigned long); row_func row; row_func rows[2]; compare *by; };

        int each(row_func row, void *user, char **values) { return row ? row(user, 2, values) + 1 : -1; }
        long compared(compare *by, int a, int b) { return by(&a, &b); }
        void *allocate(struct stream *stream) { return stream->alloc(stream, 2, 3); }
        int all(struct stream *stream, void *user) { return stream->row(user, 0, 0) + 10 * stream->rows[0](user, 0, 0) + 100 * stream->rows[1](user, 0, 0); }
        row_func exchange(row_func *at, row_func with) { row_func old = *at; *at = with; return old; }
        static int seven(void *user, unsigned columns, char **values) { return 7; }
        row_func own(void) { return seven; }
        int option(int kind, ...)
        {
            __builtin_va_list list;
            __builtin_va_start(list, kind);
            row_func row = __builtin_va_arg(list, row_func);
            void *user = __builtin_va_arg(list, void *);
            __builtin_va_end(list);
            return row ? row(user, kind, 0) : -1;
        }
        """;

    private const string Items =
        """
        "functions": {
          "each": { "returns": "i32", "parameters": [{ "name": "row", "type": "row_func*" }, { "name": "user", "type": "void*" }, { "name": "values", "type": "u8**" }] },
          "compared": { "returns": "i64", "parameters": [{ "name": "by", "type": "compare*" }, { "name": "a", "type": "i32" }, { "name": "b", "type": "i32" }] },
          "allocate": { "returns": "void*", "parameters": [{ "name": "stream", "type": "stream*" }] },
          "all": { "returns": "i32", "parameters": [{ "name": "stream", "type": "stream*" }, { "name": "user", "type": "void*" }] },
          "exchange": { "returns": "row_func*", "parameters": [{ "name": "at", "type": "row_func**" }, { "name": "with", "type": "row_func*" }] },
          "own": { "returns": "row_func*", "parameters": [] },
          "option": { "returns": "i32", "parameters": [{ "name": "kind", "type": "i32" }], "variadic": true }
        },
        "types": {
          "stream": { "kind": "struct", "size": 40, "align": 8, "fields": [
            { "name": "alloc", "offset": 0, "type": "stream_alloc*" }, { "name": "row", "offset": 8, "type": "row_func*" },
            { "name": "rows", "offset": 16, "type": "row_func*[2]" }, { "name": "by", "offset": 32, "type": "compare*" }] },
          "row_func": { "kind": "function", "typedef": "row_func", "returns": "i32", "parameters": ["void*", "u32", "u8**"] },
          "compare": { "kind": "function", "typedef": "compare", "returns": "i64", "parameters": ["i32*", "i32*"] },
          "stream_alloc": { "kind": "function", "returns": "void*", "parameters": ["void*", "u32", "u64"] }
        }
        """;

    private const string Methods =
        """
        static int Row(void* user, uint columns, byte** values) => (user == null ? 0 : ++*(int*)user) + (int)columns;
        static int Other(void* user, uint columns, void* values) => 3;
        static long Descending(int* a, int* b) => *b - (long)*a;
        static void* Allocate(void* stream, uint count, ulong size) => (byte*)stream + count * size;
        """;

    [Fact]
    public void PointersToFunctionsHaveTypes()
    {
        using var program = Build(Source, Items);
        Assert.Equal("Int32 each(row_func row, Void* user, Byte** values)", SignatureOf(program, "each"));
        Assert.Equal("Int64 compared(compare by, Int32 a, Int32 b)", SignatureOf(program, "compared"));
        Assert.Equal("row_func exchange(row_func* at, row_func with)", SignatureOf(program, "exchange"));
        Assert.Equal("row_func own()", SignatureOf(program, "own"));
        Assert.Equal(
            ["stream_alloc alloc", "row_func row", "InlineArray2_row_func rows", "compare by"],
            program.Type("stream").GetFields().Select(static field => $"{field.FieldType.Name} {field.Name}"));

        // One is made of a method of the same type, or of a pointer that C has given
        var type = program.Type("row_func");
        Assert.True(type is { IsPublic: true, IsValueType: true, IsSealed: true });
        Assert.Empty(type.GetFields());
        Assert.Equal(
            ["Int32(Void*, UInt32, Byte**) method", "Void* pointer"],
            type.GetConstructors().Select(static constructor => constructor.GetParameters().Single()).Select(static parameter => $"{NameOf(parameter.ParameterType)} {parameter.Name}"));

        static string NameOf(Type type) => type.IsFunctionPointer
            ? $"{type.GetFunctionPointerReturnType().Name}({string.Join(", ", type.GetFunctionPointerParameterTypes().Select(static p => p.Name))})"
            : type.Name;
    }

    [Fact]
    public void MethodsAreGivenToC()
    {
        using var program = Build(Source, Items);
        Assert.Equal(
            "4 4 -3 True 7 21 -1 -1 8",
            Use(
                program,
                """
                int state = 0;
                int first = Exports.each(new(&Row), &state, null), second = Exports.each(new row_func(&Row), &state, null) - 1;
                long compared = Exports.compared(new(&Descending), 5, 2);

                // (the fields of a structure, and the elements of an array in it)
                stream stream = default;
                stream.alloc = new(&Allocate);
                bool allocated = Exports.allocate(&stream) == (byte*)&stream + 6;
                stream.row = Exports.own();
                int own = stream.row == Exports.own() ? Exports.each(stream.row, null, null) - 1 : 0;
                stream.rows[0] = stream.rows[1] = stream.row = new(&Other);
                int all = Exports.all(&stream, null) / 111 * 7;

                // (null and nothing are a null pointer)
                return $"{first} {second} {compared} {allocated} {own} {all} {Exports.each(null, null, null)} {Exports.each(default, null, null)} {Exports.each(Exports.own(), null, null)}";
                """,
                Methods));
    }

    [Fact]
    public void TheyAreValuesAsPointersAre()
    {
        using var program = Build(Source, Items);
        Assert.Equal(
            "True True True True True True True True",
            Use(
                program,
                """
                row_func row = new(&Row), none = null, at = row;
                row_func old = Exports.exchange(&at, Exports.own());
                void* pointer = row;
                row_func again = new(pointer), transient = new((void*)-1);
                return $"{old == row} {at == Exports.own()} {row != none} {none == null} {again == row} {(nint)(void*)transient == -1} {row.Equals(again)} {new row_func(null) == default}";
                """,
                Methods));
    }

    /// <summary>A callback can be made where it is needed: there is one pointer for a method, however often it is asked for.</summary>
    [Fact]
    public void AMethodHasOnePointer()
    {
        using var program = Build(Source, Items, static options => options.CallbackSlots = 3);
        Assert.Equal(
            "3000 True True shared shared",
            Use(
                program,
                """
                int sum = 0;
                for (int i = 0; i < 1000; i++) sum += Exports.each(new(&Row), null, null);
                bool same = new row_func(&Row) == new row_func(&Row), other = new row_func(&Row) != new row_func(&Other);

                // (it is not one's own to free, as that of Create is, which is another)
                void* own = Callbacks.Create((delegate*<void*, int, void*, int>)(void*)(delegate*<void*, uint, byte**, int>)&Row);
                same &= own != (void*)new row_func(&Row);
                Callbacks.Free(own);
                string Free(void* pointer) { try { Callbacks.Free(pointer); return "freed"; } catch (System.ArgumentException e) { return e.Message.Contains("shared") ? "shared" : e.Message; } }
                string first = Free(new row_func(&Row));
                return $"{sum} {same} {other} {first} {Free(new row_func(&Row))}";
                """,
                Methods));
    }

    /// <summary>
    /// C# takes every pointer for a <c>void*</c>, also one to code of its own, which the program cannot call. It is an error where it is given,
    /// and not where the program calls it. What C itself returns is as it is.
    /// </summary>
    [Fact]
    public void APointerThatCCannotCallIsAnError()
    {
        using var program = Build(
            [Source + "row_func odd(void) { return (row_func)0x123456789; }\n"],
            Items.Replace("\"functions\": {", "\"functions\": { \"odd\": { \"returns\": \"row_func*\", \"parameters\": [] },", StringComparison.Ordinal));
        Assert.Equal(
            "no no no -1 4095 True",
            Use(
                program,
                """
                delegate*<void*, void*, int> method = &Wrong;
                int local = 0;
                return $"{Of(method)} {Of(&local)} {Of((void*)0x123456789)} {Of((void*)-1)} {Of((void*)4095)} {(void*)Exports.odd() == (void*)0x123456789}";

                static string Of(void* pointer)
                {
                    try { return $"{(nint)(void*)new row_func(pointer)}"; }
                    catch (System.ArgumentException e) when (e.Message.Contains("new(&Method)")) { return "no"; }
                }
                """,
                "static int Wrong(void* a, void* b) => 0;"));
    }

    [Fact]
    public void VariableArgumentsTakeThem()
    {
        using var program = Build(Source, Items);
        Assert.Equal("6 -1 7", Use(program, "int state = 0; row_func own = Exports.own(); return $\"{Exports.option(5, new row_func(&Row), &state)} {Exports.option(5, null)} {Exports.option(5, own)}\";", Methods));
    }

    /// <summary>What C# finds out when it compiles, and not the program when it calls.</summary>
    [Theory]
    [InlineData("Exports.each(&Row, null, null)", "cannot convert from '&method group' to 'Rilica.Test.Program.row_func'")]
    [InlineData("Exports.each(new(&Descending), null, null)", "cannot convert from '&method group' to 'delegate*<void*, uint, byte**, int>'")]
    [InlineData("Exports.each(new compare(&Descending), null, null)", "cannot convert from 'Rilica.Test.Program.compare' to 'Rilica.Test.Program.row_func'")]
    [InlineData("Exports.each((void*)null, null, null)", "cannot convert from 'void*' to 'Rilica.Test.Program.row_func'")]
    public void AnotherTypeDoesNotCompile(string call, string error)
    {
        using var program = Build(Source, Items);
        Assert.Contains(error, Assert.Throws<InvalidOperationException>(() => Use(program, $"return {call};", Methods)).Message);
    }

    /// <summary>
    /// Integers of fewer than 32 bits and truth values are what C passes, whatever is in the upper bits of the registers: a method of .NET
    /// takes none of them for its own.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SmallIntegersAreThoseOfC(bool isOptimized)
    {
        using var program = Build(
            [
                """
                typedef signed char (*small)(_Bool, signed char, unsigned char, short, unsigned short, long, _Bool, unsigned char);
                typedef _Bool (*ask)(unsigned short);
                int call(small f, int v) { return f(v & 1, v, v, v, v, v, v & 2, v >> 8); }
                int asked(ask f, int v) { return f(v) ? 10 : 20; }
                """,
            ],
            """
            "functions": {
              "call": { "returns": "i32", "parameters": [{ "name": "f", "type": "small*" }, { "name": "v", "type": "i32" }] },
              "asked": { "returns": "i32", "parameters": [{ "name": "f", "type": "ask*" }, { "name": "v", "type": "i32" }] }
            },
            "types": {
              "small": { "kind": "function", "returns": "i8", "parameters": ["bool", "i8", "u8", "i16", "u16", "i64", "bool", "u8"] },
              "ask": { "kind": "function", "returns": "bool", "parameters": ["u16"] }
            }
            """,
            clangOptions: isOptimized ? ["-O2"] : ["-O0"]);
        Assert.Equal(
            "-4 [True -125 131 -32381 33155 305430915 True 129] 10 20",
            Use(
                program,
                """return $"{Exports.call(new(&Small), 0x12348183)} [{s_seen}] {Exports.asked(new(&Ask), 0x70005)} {Exports.asked(new(&Ask), 0x70006)}";""",
                """
                static string s_seen = "";
                static sbyte Small(bool a, sbyte b, byte c, short d, ushort e, long f, bool g, byte h) { s_seen = $"{a} {b} {c} {d} {e} {f} {g} {h}"; return -4; }
                static bool Ask(ushort value) => value == 5;
                """));
    }

    /// <summary>
    /// A truth value has one bit in the IR, and what LLVM makes of the code can leave others above it. To C# any of them would make it true.
    /// </summary>
    [Fact]
    public void ATruthValueIsItsOneBit()
    {
        using var program = CompiledProgram.Build(
            [
                ModuleLoader.Load(
                    Encoding.UTF8.GetBytes(
                        """
                        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                        target triple = "aarch64-unknown-linux-musl"
                        define i32 @tell(ptr %f, i32 %x) {
                          %odd = trunc i32 %x to i1
                          %r = call i32 %f(i1 %odd)
                          ret i32 %r
                        }
                        """),
                    "truth.ll"),
            ],
            new CompiledProgram.Options
            {
                Link = static options => options.AddressModel = AddressModel.Host,
                Compile = static options => options.Types = Describe(
                    """
                    "functions": { "tell": { "returns": "i32", "parameters": [{ "name": "f", "type": "told*" }, { "name": "x", "type": "i32" }] } },
                    "types": { "told": { "kind": "function", "returns": "i32", "parameters": ["bool"] } }
                    """),
            });
        Assert.Equal("10 20 10", Use(program, "return $\"{Exports.tell(new(&Told), 7)} {Exports.tell(new(&Told), 6)} {Exports.tell(new(&Told), 0x101)}\";", "static int Told(bool odd) => odd ? 10 : 20;"));
    }

    /// <summary>A pointer that a callback itself is given or returns is of its type too.</summary>
    [Fact]
    public void ACallbackCanTakeAnother()
    {
        using var program = Build(
            """
            typedef int (*inner)(int);
            typedef inner (*outer)(int, inner, double, inner *);
            static int twice(int v) { return 2 * v; }
            int call(outer f, int v) { inner other = twice; inner g = f(v, twice, 0.5, &other); return g(v) + 100 * other(v); }
            """,
            """
            "functions": { "call": { "returns": "i32", "parameters": [{ "name": "f", "type": "outer*" }, { "name": "v", "type": "i32" }] } },
            "types": {
              "inner": { "kind": "function", "returns": "i32", "parameters": ["i32"] },
              "outer": { "kind": "function", "returns": "inner*", "parameters": ["i32", "inner*", "f64", "inner**"] }
            }
            """);
        Assert.Equal(
            "1014 707",
            Use(
                program,
                """return $"{Exports.call(new(&Outer), 7)} {Exports.call(new(&Same), 7) / 2}";""",
                """
                static int AddThree(int v) => v + 3;
                static inner Outer(int v, inner given, double half, inner* other) { *other = new(&AddThree); return half == 0.5 ? given : null; }
                static inner Same(int v, inner given, double half, inner* other) => *other = given;
                """));
    }

    /// <summary>
    /// A program that is built without a part of itself may call nothing of a type. What uses it compiles all the same, and its method is not called.
    /// </summary>
    [Fact]
    public void ATypeThatTheProgramDoesNotCallTakesMethods()
    {
        using var program = Build(
            "void *kept; int keep(void (*f)(float)) { kept = f; return f != 0; }",
            """
            "functions": { "keep": { "returns": "i32", "parameters": [{ "name": "f", "type": "never*" }] } },
            "types": { "never": { "kind": "function", "returns": "void", "parameters": ["f32"] } }
            """);
        Assert.Equal("1 0", Use(program, "return $\"{Exports.keep(new(&Never))} {Exports.keep(null)}\";", "static void Never(float value) { }"));
    }

    /// <summary>A type of which no method can be made has a name all the same, and takes a pointer of another way.</summary>
    [Fact]
    public void SomeTypesTakeNoMethod()
    {
        var log = new Collector();
        using var program = Build(
            [
                """
                struct pair { long a, b; };
                int by_value(long (*f)(struct pair)) { struct pair p = { 1, 2 }; return f(p); }
                int variadic(int (*f)(const char *, ...)) { return f("", 1); }
                int wide(int (*f)(long double)) { return f != 0; }
                int many(int (*f)(long, long, long, long, long, long, long, long, double, short)) { return f(1, 2, 3, 4, 5, 6, 7, 8, 9, -10); }
                int plain(int (*f)(long, long, long, long, long, long, long, short, double, int)) { return f(1, 2, 3, 4, 5, 6, 7, -8, 9, 10); }
                """,
            ],
            """
            "functions": {
              "by_value": { "returns": "i32", "parameters": [{ "name": "f", "type": "by_value_f*" }] },
              "variadic": { "returns": "i32", "parameters": [{ "name": "f", "type": "variadic_f*" }] },
              "wide": { "returns": "i32", "parameters": [{ "name": "f", "type": "wide_f*" }] },
              "many": { "returns": "i32", "parameters": [{ "name": "f", "type": "many_f*" }] },
              "plain": { "returns": "i32", "parameters": [{ "name": "f", "type": "plain_f*" }] }
            },
            "types": {
              "pair": { "kind": "struct", "size": 16, "align": 8, "fields": [{ "name": "a", "offset": 0, "type": "i64" }, { "name": "b", "offset": 8, "type": "i64" }] },
              "by_value_f": { "kind": "function", "returns": "i64", "parameters": ["pair"] },
              "variadic_f": { "kind": "function", "returns": "i32", "parameters": ["u8*"], "variadic": true },
              "wide_f": { "kind": "function", "problem": "parameter 1 is long double" },
              "many_f": { "kind": "function", "returns": "i32", "parameters": ["i64", "i64", "i64", "i64", "i64", "i64", "i64", "i64", "f64", "i16"] },
              "plain_f": { "kind": "function", "returns": "i32", "parameters": ["i64", "i64", "i64", "i64", "i64", "i64", "i64", "i16", "f64", "i32"] }
            }
            """,
            log: log);
        foreach (string name in (string[])["by_value_f", "variadic_f", "wide_f", "many_f"])
        {
            Assert.Equal(typeof(void).MakePointerType(), Assert.Single(program.Type(name).GetConstructors()).GetParameters().Single().ParameterType);
            Assert.Equal(name, program.Type("Exports").GetMethod(name[..^2])!.GetParameters().Single().ParameterType.Name);
        }

        Assert.Contains(
            log.Messages,
            static message => message ==
                "C# can give its methods to 1 of the 5 types of functions of lib.types.json; by_value_f: it takes or returns a structure by value; " +
                "variadic_f: it takes variable arguments; wide_f: parameter 1 is long double; many_f: parameter 10 has less than 32 bits and is passed in memory");
        Assert.Equal(
            "3 1 True",
            Use(
                program,
                """
                int plain = Exports.plain(new(&Plain));
                return $"{Exports.by_value(new(Callbacks.Create(&Sum)))} {plain} {Exports.wide(default) == 0}";
                """,
                """
                static long Sum(void* a, long b) => 0;
                static long Sum(System.UInt128 pair) => (long)(pair >> 64) + (long)pair;
                static long Sum(long a, long b) => a + b;
                static int Plain(long a, long b, long c, long d, long e, long f, long g, short h, double i, int j) => h == -8 && j == 10 ? 1 : 0;
                """));
    }

    [Fact]
    public void WithoutRoomForCallbacksThereAreOnlyPointers()
    {
        using var program = Build(Source, Items, static options => options.CallbackSlots = 0);
        Assert.Single(program.Type("row_func").GetConstructors());
        Assert.Equal("8 -1", Use(program, "return $\"{Exports.each(Exports.own(), null, null)} {Exports.each(default, null, null)}\";"));
    }

    [Fact]
    public void ANameOfTheCompilersIsNotTaken()
    {
        using var program = Build(
            "int f(int (*callback)(void)) { return callback(); }",
            """
            "functions": { "f": { "returns": "i32", "parameters": [{ "name": "callback", "type": "Callbacks*" }] } },
            "types": { "Callbacks": { "kind": "function", "returns": "i32", "parameters": [] } }
            """);
        Assert.Equal("Int32 f(Callbacks_ callback)", SignatureOf(program, "f"));
        Assert.Equal(5, Use(program, "return Exports.f(new(&Five));", "static int Five() => 5;"));
    }
}
