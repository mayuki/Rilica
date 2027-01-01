using System.Reflection;
using System.Runtime.CompilerServices;
using Rilica.Compiler.Types;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;
using static Rilica.Compiler.Tests.TypedLibrary;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The structures, constants and variables that a library's assembly has by a description of its headers: whether C# finds each field
/// where C has it. (<see cref="TypedExportTests"/> has the functions.)
/// </summary>
public sealed class DescribedTypeTests
{
    private const string Layouts =
        """
        #include <stddef.h>
        struct plain { char a; long b; short c; };
        struct __attribute__((packed)) packed { char a; long b; };
        #pragma pack(push, 2)
        struct packed2 { char a; int b; double c; short d; };
        #pragma pack(pop)
        struct __attribute__((aligned(64))) aligned { int a; };
        struct member16 { char a; _Alignas(16) int b; };
        union number { double d; unsigned char bytes[8]; int i; };
        enum kind { LOW = -1, HIGH = 5 };
        struct nested { char a; struct plain b; struct { int x; union { int y; float z; }; }; union number u; struct packed p; enum kind k; };
        struct bits { int a; unsigned f : 3, g : 9; long b; char tail[]; };
        struct arrays
        {
            unsigned char message[5];
            int m[3][4];
            struct plain plains[2];
            void *reserved[6];
            int (*functions[2])(int);
            enum kind kinds[3];
            _Bool flags[4];
            struct packed packeds[3];
            int (*row)[4];
        };
        #define F(type, field) offsetof(type, field)
        const unsigned long facts[] = {
            sizeof(struct plain), F(struct plain, a), F(struct plain, b), F(struct plain, c),
            sizeof(struct packed), F(struct packed, a), F(struct packed, b),
            sizeof(struct packed2), F(struct packed2, a), F(struct packed2, b), F(struct packed2, c), F(struct packed2, d),
            sizeof(struct aligned), F(struct aligned, a),
            sizeof(struct member16), F(struct member16, a), F(struct member16, b),
            sizeof(union number), F(union number, d), F(union number, bytes), F(union number, i),
            sizeof(struct nested), F(struct nested, a), F(struct nested, b), F(struct nested, x), F(struct nested, y), F(struct nested, z), F(struct nested, u),
            F(struct nested, p), F(struct nested, k),
            sizeof(struct bits), F(struct bits, a), F(struct bits, b),
            sizeof(struct arrays), F(struct arrays, message), F(struct arrays, m), F(struct arrays, plains), F(struct arrays, reserved), F(struct arrays, functions),
            F(struct arrays, kinds), F(struct arrays, flags), F(struct arrays, packeds), F(struct arrays, row),
        };
        long sum(const struct arrays *of)
        {
            long s = of->message[4] + of->m[2][3] + of->plains[1].b + (long)of->reserved[5] + of->kinds[2] + of->flags[3] + of->packeds[2].b;
            return s + (of->row ? of->row[1][2] : 0) + (of->functions[1] ? 1 : 0);
        }
        """;

    private const string LayoutTypes =
        """
        "functions": { "sum": { "returns": "i64", "parameters": [{ "name": "of", "type": "arrays*" }] } },
        "variables": { "facts": "u64[43]" },
        "types": {
          "arrays": { "kind": "struct", "size": 224, "align": 8, "fields": [
            { "name": "message", "offset": 0, "type": "u8[5]" }, { "name": "m", "offset": 8, "type": "i32[4][3]" }, { "name": "plains", "offset": 56, "type": "plain[2]" },
            { "name": "reserved", "offset": 104, "type": "void*[6]" }, { "name": "functions", "offset": 152, "type": "void*[2]" }, { "name": "kinds", "offset": 168, "type": "kind[3]" },
            { "name": "flags", "offset": 180, "type": "bool[4]" }, { "name": "packeds", "offset": 184, "type": "packed[3]" }, { "name": "row", "offset": 216, "type": "i32[4]*" }] },
          "plain": { "kind": "struct", "size": 24, "align": 8, "fields": [
            { "name": "a", "offset": 0, "type": "u8" }, { "name": "b", "offset": 8, "type": "i64" }, { "name": "c", "offset": 16, "type": "i16" }] },
          "packed": { "kind": "struct", "size": 9, "align": 1, "fields": [{ "name": "a", "offset": 0, "type": "u8" }, { "name": "b", "offset": 1, "type": "i64" }] },
          "packed2": { "kind": "struct", "size": 16, "align": 2, "fields": [
            { "name": "a", "offset": 0, "type": "u8" }, { "name": "b", "offset": 2, "type": "i32" }, { "name": "c", "offset": 6, "type": "f64" }, { "name": "d", "offset": 14, "type": "i16" }] },
          "aligned": { "kind": "struct", "size": 64, "align": 64, "fields": [{ "name": "a", "offset": 0, "type": "i32" }] },
          "member16": { "kind": "struct", "size": 32, "align": 16, "fields": [{ "name": "a", "offset": 0, "type": "u8" }, { "name": "b", "offset": 16, "type": "i32" }] },
          "number": { "kind": "union", "size": 8, "align": 8, "fields": [
            { "name": "d", "offset": 0, "type": "f64" }, { "name": "bytes", "offset": 0, "type": "u8[8]" }, { "name": "i", "offset": 0, "type": "i32" }] },
          "kind": { "kind": "enum", "type": "i32", "members": { "LOW": -1, "HIGH": 5 } },
          "nested": { "kind": "struct", "size": 64, "align": 8, "fields": [
            { "name": "a", "offset": 0, "type": "u8" }, { "name": "b", "offset": 8, "type": "plain" }, { "name": "x", "offset": 32, "type": "i32" }, { "name": "y", "offset": 36, "type": "i32" },
            { "name": "z", "offset": 36, "type": "f32" }, { "name": "u", "offset": 40, "type": "number" }, { "name": "p", "offset": 48, "type": "packed" }, { "name": "k", "offset": 60, "type": "kind" }] },
          "bits": { "kind": "struct", "size": 16, "align": 8, "fields": [{ "name": "a", "offset": 0, "type": "i32" }, { "name": "b", "offset": 8, "type": "i64" }],
            "omitted": { "f": "a bit-field", "g": "a bit-field", "tail": "an array without a size" } }
        }
        """;

    /// <summary>The facts of the C file above, as C# has them.</summary>
    private const string LayoutsInCSharp =
        """
        static string Compare()
        {
            plain plain; packed packed; packed2 packed2; aligned aligned; member16 member16; number number; nested nested; bits bits; arrays arrays;
            long[] offsets =
            [
                sizeof(plain), (byte*)&plain.a - (byte*)&plain, (byte*)&plain.b - (byte*)&plain, (byte*)&plain.c - (byte*)&plain,
                sizeof(packed), (byte*)&packed.a - (byte*)&packed, (byte*)&packed.b - (byte*)&packed,
                sizeof(packed2), (byte*)&packed2.a - (byte*)&packed2, (byte*)&packed2.b - (byte*)&packed2, (byte*)&packed2.c - (byte*)&packed2, (byte*)&packed2.d - (byte*)&packed2,
                sizeof(aligned), (byte*)&aligned.a - (byte*)&aligned,
                sizeof(member16), (byte*)&member16.a - (byte*)&member16, (byte*)&member16.b - (byte*)&member16,
                sizeof(number), (byte*)&number.d - (byte*)&number, (byte*)&number.bytes - (byte*)&number, (byte*)&number.i - (byte*)&number,
                sizeof(nested), (byte*)&nested.a - (byte*)&nested, (byte*)&nested.b - (byte*)&nested, (byte*)&nested.x - (byte*)&nested, (byte*)&nested.y - (byte*)&nested,
                (byte*)&nested.z - (byte*)&nested, (byte*)&nested.u - (byte*)&nested, (byte*)&nested.p - (byte*)&nested, (byte*)&nested.k - (byte*)&nested,
                sizeof(bits), (byte*)&bits.a - (byte*)&bits, (byte*)&bits.b - (byte*)&bits,
                sizeof(arrays), (byte*)&arrays.message - (byte*)&arrays, (byte*)&arrays.m - (byte*)&arrays, (byte*)&arrays.plains - (byte*)&arrays, (byte*)&arrays.reserved - (byte*)&arrays,
                (byte*)&arrays.functions - (byte*)&arrays, (byte*)&arrays.kinds - (byte*)&arrays, (byte*)&arrays.flags - (byte*)&arrays, (byte*)&arrays.packeds - (byte*)&arrays,
                (byte*)&arrays.row - (byte*)&arrays,
            ];
            ulong* facts = Exports.facts();
            for (int i = 0; i < offsets.Length; i++)
            {
                if ((ulong)offsets[i] != facts[i]) return $"fact {i} is {facts[i]} in C, and {offsets[i]} in C#";
            }
            return $"{offsets.Length} equal";
        }
        """;

    /// <summary>What C reads of the elements that C# wrote.</summary>
    private const string FillsArrays =
        """
        arrays arrays = default;
        arrays.message[4] = 1;
        arrays.m[2][3] = 2;
        arrays.plains[1].b = 4;
        ((void**)&arrays.reserved)[5] = (void*)8;
        arrays.kinds[2] = kind.HIGH;
        arrays.flags[3] = true;
        arrays.packeds[2].b = 16;
        InlineArray4_int* rows = stackalloc InlineArray4_int[2];
        rows[1][2] = 32;
        arrays.row = rows;
        System.Span<byte> message = arrays.message;
        return $"{Compare()} {Exports.sum(&arrays)} {message.Length} {message[4]}";
        """;

    [Fact]
    public void AFieldIsWhereCHasIt()
    {
        using var program = Build(Layouts, LayoutTypes, link: static options => options.Exports.Add("facts"));
        Assert.Equal($"43 equal {1 + 2 + 4 + 8 + 5 + 1 + 16 + 32} 5 1", Use(program, FillsArrays, LayoutsInCSharp));
        Assert.Equal(
            [
                "InlineArray2_plain", "InlineArray2_void_ptr", "InlineArray3_InlineArray4_int", "InlineArray3_kind", "InlineArray3_packed", "InlineArray4_bool",
                "InlineArray4_int", "InlineArray5_byte", "InlineArray6_void_ptr", "InlineArray8_byte",
            ],
            program.Assembly.GetExportedTypes().Where(static type => type.GetCustomAttribute<InlineArrayAttribute>() is not null).Select(static type => type.Name).Order(StringComparer.Ordinal));
        Assert.Equal(5, program.Type("InlineArray5_byte").GetCustomAttribute<InlineArrayAttribute>()!.Length);
    }

    /// <summary>The types are what a static link leaves as it is, with all that the merger has to carry over.</summary>
    [Fact]
    public void AStaticLinkKeepsTheTypes()
    {
        using var program = Build(
            Layouts,
            LayoutTypes + """, "constants": { "Z_OK": { "type": "i32", "value": 0 }, "NAME": { "type": "string", "value": "arrays" } } """,
            static options =>
            {
                options.StaticLink = true;
                options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(typeof(LinearMemory).Assembly.Location), "Rilica.Runtime.dll"));
            },
            link: static options => options.Exports.Add("facts"));
        Assert.DoesNotContain(program.Assembly.GetReferencedAssemblies(), static name => name.Name!.StartsWith("Rilica", StringComparison.Ordinal));
        Assert.Equal("Int64 sum(arrays* of)", SignatureOf(program, "sum"));
        Assert.Equal(
            $"arrays 0 43 equal {1 + 2 + 4 + 8 + 5 + 1 + 16 + 32} 5 1",
            Use(program, FillsArrays.Replace("return $\"", "return $\"{Constants.NAME} {Constants.Z_OK} ", StringComparison.Ordinal), LayoutsInCSharp));
        Assert.Contains(program.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>(), static attribute => attribute.Key == "Rilica.Types");
    }

    [Fact]
    public void ConstantsHaveTheirValues()
    {
        using var program = Build(
            "int started; __attribute__((constructor)) static void start(void) { started = 1; } int f(void) { return started; }",
            """
            "functions": { "f": { "returns": "i32", "parameters": [] } },
            "constants": {
              "Z_DATA_ERROR": { "type": "i32", "value": -3 }, "ALL": { "type": "u32", "value": 4294967295 }, "LEAST": { "type": "i64", "value": -9223372036854775808 },
              "MOST": { "type": "u64", "value": 18446744073709551615 }, "HALF": { "type": "f64", "value": 0.5 }, "VERSION": { "type": "string", "value": "1.3.1 \"é\"\u0000\n" }
            }
            """);
        Assert.Equal(
            "-3 4294967295 -9223372036854775808 18446744073709551615 0.5 1.3.1 \"é\"\0\n Int32 UInt32 Int64 UInt64 Double",
            Use(
                program,
                """
                const int Constant = Constants.Z_DATA_ERROR; // (which only a literal can be)
                return $"{Constant} {Constants.ALL} {Constants.LEAST} {Constants.MOST} {Constants.HALF.ToString(System.Globalization.CultureInfo.InvariantCulture)} {Constants.VERSION} " +
                    $"{Constants.Z_DATA_ERROR.GetType().Name} {Constants.ALL.GetType().Name} {Constants.LEAST.GetType().Name} {Constants.MOST.GetType().Name} {Constants.HALF.GetType().Name}";
                """));

        using var without = Build("int f(void) { return 0; }", """ "functions": { "f": { "returns": "i32", "parameters": [] } } """);
        Assert.Null(without.Assembly.GetType("Rilica.Test.Program.Constants"));
    }

    [Fact]
    public void AVariableIsAPointerToItsType()
    {
        using var program = Build(
            """
            int verbose = 3;
            const char *const names[3] = { "a", "b", "c" };
            struct pair { int a, b; } pairs[2][2] = { { { 1, 2 }, { 3, 4 } }, { { 5, 6 }, { 7, 8 } } }, one = { 9, 10 };
            struct unknown { int i; } hidden;
            int (*function)(int);
            long plain, other;
            const char version[] = "1.2";
            int f(void) { return verbose; }
            """,
            """
            "functions": { "f": { "returns": "i32", "parameters": [] } },
            "variables": { "verbose": "i32", "names": "u8*[3]", "pairs": "pair[2][2]", "one": "pair", "hidden": "unknown", "function": "void*", "other": "i64", "version": "u8[]" },
            "types": {
              "pair": { "kind": "struct", "size": 8, "align": 4, "fields": [{ "name": "a", "offset": 0, "type": "i32" }, { "name": "b", "offset": 4, "type": "i32" }] },
              "unknown": { "kind": "opaque" }
            }
            """,
            static options => options.Untyped.Add("other"),
            link: static options => options.Exports.AddRange(["verbose", "names", "pairs", "one", "hidden", "function", "plain", "other", "version", "f"]));
        Assert.Equal(
            ["Int32* verbose()", "Byte** names()", "InlineArray2_pair* pairs()", "pair* one()", "unknown* hidden()", "Void** function()", "Void* plain()", "Void* other()", "Byte* version()"],
            ((string[])["verbose", "names", "pairs", "one", "hidden", "function", "plain", "other", "version"]).Select(name => SignatureOf(program, name)));
        Assert.Equal(
            "b 6 10 4",
            Use(program, "*Exports.verbose() = 4; return $\"{(char)*Exports.names()[1]} {Exports.pairs()[1][0].b} {Exports.one()->b} {Exports.f()}\";"));
    }

    [Theory]
    [InlineData("long v = 1;", "i32", "it is i32 (4 bytes) in lib.types.json, and has 8 bytes in the program")]
    [InlineData("int v[3] = { 1 };", "i32[4]", "it is i32[4] (16 bytes) in lib.types.json, and has 12 bytes in the program")]
    [InlineData("short v = 1;", "s", "it is s (4 bytes) in lib.types.json, and has 2 bytes in the program")]
    [InlineData("struct { int count; int data[]; } v = { 2, { 3, 4 } };", "s", null)]
    [InlineData("int v[3] = { 1 };", "o", null)]
    [InlineData("int v[3] = { 1 };", "i32[]", null)]
    public void AVariableOfAnotherSizeStopsTheCompilation(string source, string type, string? message)
    {
        string items =
            $$"""
            "variables": { "v": "{{type}}" },
            "types": { "s": { "kind": "struct", "size": 4, "align": 4, "fields": [{ "name": "count", "offset": 0, "type": "i32" }] }, "o": { "kind": "opaque" } }
            """;
        if (message is null)
        {
            using var program = Export();
            Assert.EndsWith("* v()", SignatureOf(program, "v"));
        }
        else
        {
            Assert.StartsWith($"the header and the compiled code disagree about 'v':\n  {message}\n  note: ", Assert.Throws<CompileException>(() => Export()).Message);
            using var program = Export(static options => options.Untyped.Add("v"));
            Assert.Equal("Void* v()", SignatureOf(program, "v"));
        }

        CompiledProgram Export(Action<CompilerOptions>? compile = null) => Build(source, items, compile, link: static options => options.Exports.Add("v"));
    }

    [Fact]
    public void APointerToWhatCanHaveNoTypeIsAPointerToNothing()
    {
        using var program = Build(
            "int f(void *a, void *b, void *c, void *d) { return 0; }",
            """
            "functions": { "f": { "returns": "i32", "parameters": [
              { "name": "a", "type": "i32[4]*" }, { "name": "b", "type": "i64[2000000000]*" }, { "name": "c", "type": "nothing[4]**" }, { "name": "d", "type": "unknown[4]*" }] } },
            "types": {
              "unknown": { "kind": "opaque" },
              "nothing": { "kind": "struct", "size": 0, "align": 1, "fields": [] },
              "holder": { "kind": "struct", "size": 16, "align": 8, "fields": [{ "name": "large", "offset": 0, "type": "i64[2000000000]*[2]" }] }
            }
            """);
        Assert.Equal("Int32 f(InlineArray4_int* a, Void* b, Void** c, Void* d)", SignatureOf(program, "f"));
        Assert.Equal("InlineArray2_void_ptr", program.Type("holder").GetField("large")!.FieldType.Name);
        Assert.Equal(16, Use(program, "holder holder = default; return sizeof(holder);"));
    }

    [Fact]
    public void ATypeOfAnArrayTakesNoNameOfC()
    {
        using var program = Build(
            "int f(void *a) { return 0; }",
            """
            "functions": { "f": { "returns": "i32", "parameters": [{ "name": "a", "type": "value*" }] } },
            "types": {
              "value": { "kind": "struct", "size": 16, "align": 4, "fields": [{ "name": "value", "offset": 0, "type": "i32[4]" }] },
              "InlineArray4_int": { "kind": "opaque" },
              "Exports": { "kind": "opaque" },
              "holder": { "kind": "struct", "size": 16, "align": 8, "fields": [{ "name": "exports", "offset": 0, "type": "Exports*[2]" }] }
            }
            """);
        Assert.Equal("InlineArray4_int_", program.Type("value").GetField("value")!.FieldType.Name);
        Assert.Equal("InlineArray2_Exports__ptr", program.Type("holder").GetField("exports")!.FieldType.Name);
        Assert.Equal(7, Use(program, "value value = default; value.value[3] = 7; return value.value[3];"));
    }

    [Fact]
    public void TheAssemblySaysWhichDescriptionItHas()
    {
        const string Source = "int f(void) { return 0; }", Items = """ "functions": { "f": { "returns": "i32", "parameters": [] } } """;
        static string? HashOf(string items)
        {
            using var program = Build(Source, items);
            return program.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(static attribute => attribute.Key == "Rilica.Types")?.Value;
        }

        string? hash = HashOf(Items);
        Assert.Matches("^sha256:[0-9a-f]{64}$", hash);

        // How the description was made is no part of it
        Assert.Equal(hash, HashOf(Items + """, "source": { "headers": ["/home/me/a.h"] }, "constants": {} """));
        Assert.NotEqual(hash, HashOf(Items + """, "constants": { "ONE": { "type": "i32", "value": 1 } } """));

        using var without = Build(Source, items: null);
        Assert.DoesNotContain(without.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>(), static attribute => attribute.Key == "Rilica.Types");
    }

    [Fact]
    public void AFieldThatNoTypeCanHaveIsAnError()
    {
        const string Source = "int f(void *a) { return 0; }";
        static string Items(string fields) => $$"""
            "functions": { "f": { "returns": "i32", "parameters": [{ "name": "a", "type": "large*" }] } },
            "types": { "large": { "kind": "struct", "size": 200000000, "align": 8, "fields": [{{fields}}] } }
            """;
        Assert.EndsWith("field 'a': 134217721 bytes at 0 are more than a field of .NET can have, or farther away: leave the field out", ErrorOf(Source, Items("""{ "name": "a", "offset": 0, "type": "u8[134217721]" }""")));
        Assert.EndsWith("field 'a': 8 bytes at 199999992 are more than a field of .NET can have, or farther away: leave the field out", ErrorOf(Source, Items("""{ "name": "a", "offset": 199999992, "type": "i64" }""")));

        // The largest that the runtime loads
        using var program = Build(Source, Items("""{ "name": "a", "offset": 0, "type": "u8[134217712]" }, { "name": "b", "offset": 134217712, "type": "i64" }"""));
        Assert.Equal(
            "200000000 134217712",
            Use(program, "long some; large* large = (large*)&some; return $\"{sizeof(large)} {(byte*)&large->b - (byte*)&some}\";"));
    }
}
