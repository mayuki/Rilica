using System.Text;
using Rilica.Compiler.Types;

namespace Rilica.Compiler.Tests;

/// <summary>The file with the types of a library's headers (<see cref="TypeDescription"/>): what is read of it, and what is refused.</summary>
public sealed class TypeDescriptionTests
{
    private const string Head = """ "schema": 1, "target": "aarch64-unknown-linux-musl", "abi": { "pointer": 8, "long": 8, "charIsSigned": false } """;

    private static TypeDescription Read(string json) => TypeDescription.Read(Encoding.UTF8.GetBytes(json), "a.types.json");

    private static string ErrorOf(string items)
    {
        var error = Assert.Throws<CompileException>(() => Read($"{{ {Head}, {items} }}").Check());
        return error.Message;
    }

    [Fact]
    public void ReadsWhatHeadersDeclare()
    {
        var description = Read(
            $$"""
            {
              {{Head}},
              // How it was made is not read
              "source": { "headers": ["zlib.h"], "anything": [1, null] },
              "functions": {
                "compress2": {
                  "returns": "i32",
                  "parameters": [{ "name": "dest", "type": "u8*", "c": "Bytef *" }, { "name": "level", "type": "i32" }],
                },
                "gzprintf": { "returns": "void", "parameters": [], "variadic": true },
              },
              "variables": { "names": "u8*[10]" },
              "types": {
                "z_stream": {
                  "kind": "struct", "tag": "z_stream_s", "typedef": "z_stream", "size": 16, "align": 8,
                  "fields": [{ "name": "next_in", "offset": 0, "type": "u8*" }, { "name": "state", "offset": 8, "type": "internal_state*" }],
                  "omitted": { "bits": "a bit-field" },
                },
                "number": { "kind": "union", "size": 8, "align": 8, "fields": [{ "name": "m", "offset": 0, "type": "u8[4][2]" }] },
                "internal_state": { "kind": "opaque", "tag": "internal_state" },
                "kind": { "kind": "enum", "type": "i64", "members": { "LEAST": -9223372036854775808, "MOST": 9223372036854775807 } },
                "wide": { "kind": "enum", "type": "u64", "members": { "ALL": 18446744073709551615 } },
                "alloc_func": { "kind": "function", "typedef": "alloc_func", "returns": "void*", "parameters": ["void*", "u32", "alloc_func*"] },
                "log_func": { "kind": "function", "returns": "void", "parameters": [], "variadic": true },
                "wide_func": { "kind": "function", "problem": "the result is long double" },
              },
              "constants": {
                "Z_DATA_ERROR": { "type": "i32", "value": -3 },
                "ALL": { "type": "u64", "value": 18446744073709551615 },
                "HALF": { "type": "f64", "value": 0.5 },
                "ZLIB_VERSION": { "type": "string", "value": "1.3.1" },
              },
              "skipped": { "wide_add": "long double" },
            }
            """);
        description.Check();

        Assert.Equal(["compress2", "gzprintf"], description.Functions.Keys);
        var compress2 = description.Functions["compress2"];
        Assert.Equal("i32", compress2.Returns.ToString());
        Assert.Equal(["dest u8* Bytef *", "level i32 "], compress2.Parameters.Select(static p => $"{p.Name} {p.Type} {p.Declared}"));
        Assert.False(compress2.IsVariadic);
        Assert.True(description.Functions["gzprintf"].IsVariadic);
        Assert.Equal(new CType.Array(new CType.Pointer(new CType.Basic(BasicType.U8)), 10), description.Variables["names"]);

        var stream = Assert.IsType<DescribedRecord>(description.Types["z_stream"]);
        Assert.Equal((false, 16L, 8L, "z_stream_s", "z_stream"), (stream.IsUnion, stream.Size, stream.Align, stream.Tag, stream.Typedef));
        Assert.Equal(["next_in 0 u8*", "state 8 internal_state*"], stream.Fields.Select(static f => $"{f.Name} {f.Offset} {f.Type}"));
        Assert.Equal("a bit-field", stream.Omitted["bits"]);
        Assert.True(Assert.IsType<DescribedRecord>(description.Types["number"]).IsUnion);
        Assert.IsType<DescribedOpaque>(description.Types["internal_state"]);
        Assert.Equal([long.MinValue, long.MaxValue], Assert.IsType<DescribedEnum>(description.Types["kind"]).Members.Values);
        Assert.Equal([ulong.MaxValue], Assert.IsType<DescribedEnum>(description.Types["wide"]).Members.Values);
        var allocate = Assert.IsType<DescribedFunctionType>(description.Types["alloc_func"]);
        Assert.Equal(("void*", "void* u32 alloc_func*", false, "alloc_func"), ($"{allocate.Returns}", string.Join(' ', allocate.Parameters), allocate.IsVariadic, allocate.Typedef));
        Assert.True(Assert.IsType<DescribedFunctionType>(description.Types["log_func"]).IsVariadic);
        Assert.Equal((null, "the result is long double"), (description.Types["wide_func"] as DescribedFunctionType) is { } wide ? (wide.Returns, wide.Problem) : default);
        Assert.Equal([-3, ulong.MaxValue, 0.5, "1.3.1"], description.Constants.Values.Select(static constant => constant.Value));
        Assert.Equal("long double", description.Skipped["wide_add"]);
    }

    /// <summary>The file as it is written: what this reads is the format that people see, so that it is here as it is.</summary>
    [Fact]
    public void WritesWhatItReads()
    {
        const string Written =
            """
            {
              "schema": 1,
              "target": "aarch64-unknown-linux-musl",
              "abi": { "pointer": 8, "long": 8, "charIsSigned": false },
              "functions": {
                "compress2": {
                  "returns": "i32",
                  "parameters": [
                    { "name": "dest", "type": "u8*", "c": "Bytef *" },
                    { "name": "level", "type": "i32" }
                  ]
                },
                "gzprintf": {
                  "returns": "void",
                  "parameters": [],
                  "variadic": true
                }
              },
              "variables": {
                "names": "u8*[10]"
              },
              "types": {
                "z_stream": {
                  "kind": "struct",
                  "tag": "z_stream_s",
                  "typedef": "z_stream",
                  "size": 16,
                  "align": 8,
                  "fields": [
                    { "name": "next_in", "offset": 0, "type": "u8*" },
                    { "name": "state", "offset": 8, "type": "internal_state*" }
                  ],
                  "omitted": {
                    "bits": "a bit-field"
                  }
                },
                "number": {
                  "kind": "union",
                  "size": 8,
                  "align": 8,
                  "fields": []
                },
                "internal_state": {
                  "kind": "opaque",
                  "tag": "internal_state"
                },
                "kind": {
                  "kind": "enum",
                  "type": "i64",
                  "members": {
                    "LEAST": -9223372036854775808,
                    "MOST": 9223372036854775807
                  }
                },
                "alloc_func": {
                  "kind": "function",
                  "typedef": "alloc_func",
                  "returns": "void*",
                  "parameters": ["void*", "u32"]
                },
                "log_func": {
                  "kind": "function",
                  "returns": "void",
                  "parameters": [],
                  "variadic": true
                },
                "wide_func": {
                  "kind": "function",
                  "problem": "the result is long double"
                }
              },
              "constants": {
                "Z_DATA_ERROR": { "type": "i32", "value": -3 },
                "ONES": { "type": "u32", "value": 4294967295 },
                "LONG": { "type": "i64", "value": -1 },
                "ALL": { "type": "u64", "value": 18446744073709551615 },
                "HALF": { "type": "f64", "value": 0.1 },
                "TWO": { "type": "f64", "value": 2 },
                "HUGE": { "type": "f64", "value": 1.7976931348623157E+308 },
                "TEXT": { "type": "string", "value": "1.3.1 \"é\" <\\>\u0001\n" }
              },
              "skipped": {
                "wide_add": "long double"
              }
            }

            """;
        var description = Read(Written);
        description.Check();
        Assert.Equal(Written.ReplaceLineEndings("\n"), Encoding.UTF8.GetString(description.ToJson()));
        Assert.Equal("1.3.1 \"é\" <\\>\u0001\n", description.Constants["TEXT"].Value);
        Assert.Equal(2.0, description.Constants["TWO"].Value);
    }

    [Theory]
    [InlineData("void")]
    [InlineData("u8**")]
    [InlineData("row_func*")]
    [InlineData("i32[4][3]")]
    [InlineData("z_stream[2]*")]
    [InlineData("u8[]")]
    public void ATypeIsWrittenAsItIsRead(string text) => Assert.Equal(text, CType.Parse(text).ToString());

    [Theory]
    [InlineData("", "'' is no type")]
    [InlineData("*", "'*' is no type")]
    [InlineData("u8 *", "'u8 *' is no type")]
    [InlineData("const u8*", "'const u8*' is no type")]
    [InlineData("8bytes", "'8bytes' is no type")]
    [InlineData("u8[", "'u8[' is no type")]
    [InlineData("u8[-1]", "'u8[-1]' is no type")]
    [InlineData("u8[4]x", "'u8[4]x' is no type")]
    [InlineData("u8[0]", "'u8[0]' is an array without elements: leave it out")]
    public void TellsWhatIsNoType(string text, string message) =>
        Assert.Equal(message, Assert.Throws<FormatException>(() => CType.Parse(text)).Message);

    [Theory]
    [InlineData("[]", "this is no type description: it has no 'schema'")]
    [InlineData("{}", "this is no type description: it has no 'schema'")]
    [InlineData("""{ "schema": 2, "later": true }""", "schema 2 is not one that this version of Rilica reads, which is 1")]
    [InlineData("""{ "schema": 1 }""", "'target' is missing")]
    [InlineData("""{ "schema": 1, "target": "x" }""", "'abi' is missing")]
    public void TellsWhatIsNoDescription(string json, string message) =>
        Assert.Equal("a.types.json: " + message, Assert.Throws<CompileException>(() => Read(json)).Message);

    [Fact]
    public void ReadsAFileWithAByteOrderMark() => Assert.Equal("a.types.json", Read($"\uFEFF{{ {Head} }}").Name);

    [Fact]
    public void TellsWhereTheFileIsNoJson() =>
        Assert.StartsWith("a.types.json: ", Assert.Throws<CompileException>(() => Read("{ \"schema\": 1,\n  oops }")).Message);

    [Theory]
    [InlineData(""" "function": {} """, "unknown item 'function'")]
    [InlineData(""" "functions": [] """, "functions has to be an object")]
    [InlineData(""" "functions": { "f": { "parameters": [] } } """, "functions: f: 'returns' is missing")]
    [InlineData(""" "functions": { "f": { "returns": "i32", "parameters": [{ "name": "a" }] } } """, "functions: f: parameters 1: 'type' is missing")]
    [InlineData(""" "functions": { "f": { "returns": "i32", "parameters": [{ "name": "a", "type": "i32", "size": 1 }] } } """, "functions: f: parameters 1: unknown item 'size'")]
    [InlineData(""" "functions": { "f": { "returns": "i3 2", "parameters": [] } } """, "functions: f: returns: 'i3 2' is no type")]
    [InlineData(""" "types": { "t": { "size": 1 } } """, "types: t: 'kind' is missing")]
    [InlineData(""" "types": { "t": { "kind": "class" } } """, "types: t: kind has to be struct, union, enum, opaque or function, not 'class'")]
    [InlineData(""" "types": { "t": { "kind": "opaque", "size": 1 } } """, "types: t: unknown item 'size'")]
    [InlineData(""" "types": { "t": { "kind": "opaque", "parameters": [] } } """, "types: t: unknown item 'parameters'")]
    [InlineData(""" "types": { "t": { "kind": "function", "returns": "void" } } """, "types: t: 'parameters' is missing")]
    [InlineData(""" "types": { "t": { "kind": "function", "returns": "void", "parameters": ["u8 *"] } } """, "types: t: parameters 1: 'u8 *' is no type")]
    [InlineData(""" "types": { "t": { "kind": "function", "problem": "x", "returns": "void" } } """, "types: t: unknown item 'returns'")]
    [InlineData(""" "types": { "t": { "kind": "struct", "size": 1.5 } } """, "types: t: size has to be an integer from 0 to 2147483647")]
    [InlineData(""" "constants": { "C": { "type": "i32", "value": 2147483648 } } """, "constants: C: value has to be an integer from -2147483648 to 2147483647")]
    [InlineData(""" "constants": { "C": { "type": "u8", "value": 1 } } """, "constants: C: type has to be i32, u32, i64, u64, f64 or string, not 'u8'")]
    [InlineData(""" "constants": { "C": { "type": "f64", "value": 1e999 } } """, "constants: C: value has to be a number")]
    public void TellsWhatIsNotInTheFormat(string items, string message) => Assert.Equal("a.types.json: " + message, ErrorOf(items));

    [Theory]
    [InlineData(""" "functions": { "f": { "returns": "thing*", "parameters": [] } } """, "functions: f: returns: there is no type 'thing' in 'types'")]
    [InlineData(""" "functions": { "f": { "returns": "void[2]", "parameters": [] } } """, "functions: f: returns: 'void[2]' is an array, which C passes as a pointer")]
    [InlineData(""" "functions": { "f": { "returns": "void", "parameters": [{ "name": "a", "type": "void" }] } } """, "functions: f: parameter 1 'a': there is no value of 'void'")]
    [InlineData(""" "functions": { "f": { "returns": "void", "parameters": [{ "name": "a", "type": "u8[2]" }] } } """, "functions: f: parameter 1 'a': 'u8[2]' is an array, which C passes as a pointer")]
    [InlineData(""" "functions": { "f": { "returns": "u8[]*", "parameters": [] } } """, "functions: f: returns: 'u8[]*' is an array without a length, which only a variable can be")]
    [InlineData(""" "variables": { "v": "u8[][2]" } """, "variables: v: 'u8[][2]' is an array without a length, which only a variable can be")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 8, "align": 4, "fields": [{ "name": "a", "offset": 4, "type": "i32[]" }] } } """, "types: s: field 'a': 'i32[]' is an array without a length, which only a variable can be")]
    [InlineData(""" "functions": { "f": { "returns": "void", "parameters": [{ "name": "a", "type": "void[2]*" }] } } """, "functions: f: parameter 1 'a': there is no value of 'void'")]
    [InlineData(""" "functions": { "f": { "returns": "void", "parameters": [{ "name": "a", "type": "u8" }, { "name": "a", "type": "u8" }] } } """, "functions: f: parameter 2 'a': another parameter has this name")]
    [InlineData(""" "functions": { "f": { "returns": "void", "parameters": [{ "name": "", "type": "u8" }] } } """, "functions: f: parameter 1 '': it has to have a name")]
    [InlineData(""" "types": { "c": { "kind": "function", "returns": "void", "parameters": ["c"] } } """, "types: c: parameter 1: there is no value of 'c', which is a function: a pointer to it is 'c*'")]
    [InlineData(""" "types": { "c": { "kind": "function", "returns": "u8[2]", "parameters": [] } } """, "types: c: returns: 'u8[2]' is an array, which C passes as a pointer")]
    [InlineData(""" "types": { "c": { "kind": "function", "returns": "void", "parameters": [] }, "s": { "kind": "struct", "size": 8, "align": 8, "fields": [{ "name": "c", "offset": 0, "type": "c" }] } } """, "types: s: field 'c': there is no value of 'c', which is a function: a pointer to it is 'c*'")]
    [InlineData(""" "types": { "c": { "kind": "function", "returns": "void", "parameters": ["c[2]*"] } } """, "types: c: parameter 1: there is no value of 'c', which is a function: a pointer to it is 'c*'")]
    [InlineData(""" "types": { "o": { "kind": "opaque" } }, "functions": { "f": { "returns": "o", "parameters": [] } } """, "functions: f: returns: there is no value of 'o', which has no definition")]
    [InlineData(""" "types": { "i32": { "kind": "opaque" } } """, "types: i32: the name is that of a type which needs no description")]
    [InlineData(""" "types": { "a.b": { "kind": "opaque" } } """, "types: a.b: this is no name of a type")]
    [InlineData(""" "types": { "e": { "kind": "enum", "type": "f32", "members": {} } } """, "types: e: an enumeration is of an integer, not of f32")]
    [InlineData(""" "types": { "e": { "kind": "enum", "type": "u8", "members": { "A": 256 } } } """, "types: e: A: 256 is no value of u8")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 6, "align": 3, "fields": [] } } """, "types: s: the alignment 3 is no power of two")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 6, "align": 4, "fields": [] } } """, "types: s: the size 6 is no multiple of the alignment 4")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 8, "align": 4, "fields": [{ "name": "a", "offset": 4, "type": "i32[2]" }] } } """, "types: s: field 'a': 8 bytes at 4 are not within the 8 bytes of the type")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 8, "align": 4, "fields": [{ "name": "a", "offset": 0, "type": "i32" }, { "name": "a", "offset": 4, "type": "i32" }] } } """, "types: s: field 'a': another field has this name")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 4, "align": 4, "fields": [{ "name": "", "offset": 0, "type": "i32" }] } } """, "types: s: field '': it has to have a name")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 4, "align": 4, "fields": [{ "name": "a\u0000b", "offset": 0, "type": "i32" }] } } """, "types: s: field 'a\0b': this is no name of C")]
    [InlineData(""" "types": { "e": { "kind": "enum", "type": "u8", "members": { "a b": 1 } } } """, "types: e: 'a b': this is no name of C")]
    [InlineData(""" "constants": { "": { "type": "i32", "value": 1 } } """, "constants: '': it has to have a name")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 4, "align": 4, "fields": [{ "name": "a", "offset": 4, "type": "e" }] }, "e": { "kind": "struct", "size": 0, "align": 1, "fields": [] } } """, "types: s: field 'a': 'e' has no size, which a field of .NET always has: leave the field out")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 4, "align": 4, "fields": [{ "name": "a", "offset": 0, "type": "t[1]" }] }, "t": { "kind": "struct", "size": 4, "align": 4, "fields": [{ "name": "b", "offset": 0, "type": "s" }] } } """, "types: s: the type contains itself")]
    [InlineData(""" "types": { "s": { "kind": "struct", "size": 4, "align": 4, "fields": [{ "name": "a", "offset": 0, "type": "i32" }], "omitted": { "a": "a bit-field" } } } """, "types: s: field 'a': it is in 'omitted' too")]
    [InlineData(""" "functions": { "f": { "returns": "void", "parameters": [] } }, "skipped": { "f": "the result is long double" } """, "functions: f: it is in 'skipped' too")]
    public void TellsWhatDoesNotFitTogether(string items, string message) => Assert.Equal("a.types.json: " + message, ErrorOf(items));

    [Fact]
    public void AVariableMayBeOfASizeThatIsNotKnown() =>
        Read($$"""{ {{Head}}, "types": { "o": { "kind": "opaque" } }, "variables": { "v": "o", "a": "u8[]", "b": "i32[2][]" } }""").Check();

    [Fact]
    public void WritesWhatADescriptionWasMadeOf()
    {
        var source = new DescribedSource(["include/a.h"], ["-DA=\"b\""], "18.1.3", [new("a.h", "00ff"), new("a.y", null)]);
        string written = Encoding.UTF8.GetString((Read($"{{ {Head} }}") with { Source = source }).ToJson());

        Assert.Contains(
            """
              "source": {
                "headers": ["include/a.h"],
                "flags": ["-DA=\"b\""],
                "clang": "18.1.3",
                "files": [
                  { "path": "a.h", "sha256": "00ff" },
                  { "path": "a.y" }
                ]
              },
              "functions"
            """,
            written);
        Assert.Null(Read(written).Source);
    }
}
