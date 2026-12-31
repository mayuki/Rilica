using Microsoft.Extensions.Logging;
using Rilica.Compiler.Types;
using Rilica.TestSupport;
using static Rilica.Compiler.Tests.TypedLibrary;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The structures of a description against those that the debug information of the program has: a header that is read with other macros
/// than the program was compiled with gives a C# structure that is too small for what the program writes into it.
/// </summary>
public sealed class RecordComparisonTests
{
    private const string Header =
        """
        # 1 "stream.h"
        typedef struct stream_s
        {
            const unsigned char *next;
            unsigned available;
        #ifdef WIDE
            long extra;
        #endif
            union { long number; void *pointer; };
            unsigned narrow : 3;
            char name[16];
            long double precise;
        } stream;
        typedef struct { int a, b; } pair;
        struct hidden;

        """;

    private const string Source = Header +
        """
        struct hidden { int a; };
        int size(void *p) { return ((stream *)p)->available + ((pair *)p)->a + ((struct hidden *)p)->a; }
        """;

    private const string Functions = """ "functions": { "size": { "returns": "i32", "parameters": [{ "name": "p", "type": "void*" }] } } """;

    private const string Fields =
        """
        { "name": "next", "offset": 0, "type": "u8*" }, { "name": "available", "offset": 8, "type": "u32" }, { "name": "number", "offset": 16, "type": "i64" },
        { "name": "pointer", "offset": 16, "type": "void*" }, { "name": "name", "offset": 25, "type": "u8[16]" }
        """;

    private static string Types(string fields = Fields, int size = 64, string omitted = "\"narrow\": \"bit-field\", \"precise\": \"long double\"", string pair = "\"b\", \"offset\": 4") =>
        $$"""
        {{Functions}}, "types": {
          "stream": { "kind": "struct", "tag": "stream_s", "typedef": "stream", "size": {{size}}, "align": 16, "fields": [{{fields}}], "omitted": { {{omitted}} } },
          "pair": { "kind": "struct", "typedef": "pair", "size": 8, "align": 4, "fields": [{ "name": "a", "offset": 0, "type": "i32" }, { "name": {{pair}}, "type": "i32" }] },
          "hidden": { "kind": "opaque", "tag": "hidden" },
          "nobody": { "kind": "struct", "tag": "nobody", "size": 4, "align": 4, "fields": [] }
        }
        """;

    private static string ErrorWith(string types, params string[] clangOptions)
    {
        var error = Assert.Throws<CompileException>(() => Build([Source], types, clangOptions: ["-g", .. clangOptions]));
        Assert.Equal(TypesError.Disagreement, error.TypesError);
        return error.Message;
    }

    [Fact]
    public void ThoseThatAreTheSameAreNoError()
    {
        var log = new List<string>();
        using var program = Build([Source], Types(), clangOptions: ["-g"], log: new Collector(log));
        Assert.Contains("The program's debug information has 2 of the 3 structures and unions of lib.types.json, with the same sizes and offsets", log);

        // Without debug information there is nothing to compare with
        log.Clear();
        using var wide = Build([Source], Types(), clangOptions: ["-DWIDE"], log: new Collector(log));
        Assert.Contains("The structures and unions of lib.types.json are not compared with the program, which has no debug information (-g)", log);
    }

    [Fact]
    public void AStructureOfOtherMacrosIsAnError()
    {
        Assert.Equal(
            """
            the header and the compiled code disagree about 'stream' (struct stream_s):
              its size is 64 in lib.types.json, and 80 in the program
              'number' is at 16 in lib.types.json, and at 24 in the program
              only the program has 'extra'
              the program has it in stream.h:1
              note: the header may have been read with other options than the program was compiled with (-D, -I)
            """,
            ErrorWith(Types(), "-DWIDE"), ignoreLineEndingDifferences: true);
    }

    [Theory]
    [InlineData("\"c\", \"offset\": 4", "'pair':\n  only lib.types.json has 'c'\n  only the program has 'b'\n  the program has it in stream.h:13\n")]
    [InlineData("\"b\", \"offset\": 0", "'pair':\n  'b' is at 0 in lib.types.json, and at 4 in the program\n  the program has it in stream.h:13\n")]
    public void AFieldOfAnotherNameOrPlaceIsAnError(string field, string message) =>
        Assert.Contains($"disagree about {message}", ErrorWith(Types(pair: field)));

    [Theory]
    [InlineData("struct s { int a; long b; };", "the size of 'a' is 8 in lib.types.json, and 4 in the program")]
    [InlineData("union s { long a, b; long all[2]; };", "it is a structure in lib.types.json, and a union in the program\n  'b' is at 8 in lib.types.json, and at 0 in the program\n  only the program has 'all'")]
    public void AFieldOfAnotherSizeAndAUnionAreErrors(string type, string message) =>
        Assert.Contains(
            $"disagree about 's':\n  {message}\n  the program has it in s.h:1\n",
            Assert.Throws<CompileException>(() => Build(
                [$"# 1 \"s.h\"\n{type}\nint size(void *p) {{ return (({type[..type.IndexOf('{')]} *)p)->b; }}"],
                Functions + """, "types": { "s": { "kind": "struct", "tag": "s", "size": 16, "align": 8, "fields": [{ "name": "a", "offset": 0, "type": "i64" }, { "name": "b", "offset": 8, "type": "i64" }] } } """,
                clangOptions: ["-g"])).Message);

    [Fact]
    public void EveryDifferenceIsTold()
    {
        string error = ErrorWith(Types("", omitted: "", pair: "\"c\", \"offset\": 4"));
        Assert.Contains("'stream' (struct stream_s):\n  only the program has 'next', 'available', 'number' and 3 more\n", error);
        Assert.Contains("'pair'", error);
    }

    /// <summary>Each file of a library can have a structure of its own under a name.</summary>
    [Fact]
    public void OneFileThatHasTheSameIsEnough()
    {
        const string Other = "struct stream_s { int other; }; int other(void *p) { return ((struct stream_s *)p)->other; }";
        using var program = Build([Other, Source], Types(), clangOptions: ["-g"]);
        var error = Assert.Throws<CompileException>(() => Build([Other, Source], Types(), clangOptions: ["-g", "-DWIDE"]));
        Assert.Contains("and 80 in the program", error.Message);
    }

    [Fact]
    public void OneThatIsToHaveNoFieldsIsNotCompared()
    {
        const string Program = Source +
            """

            struct both { pair first; stream second[2]; int last; };
            stream *open(struct both *both) { return both->second; }
            long byValue(pair p) { return p.a; }
            pair one = { 1, 2 };
            """;
        const string Items =
            """
            "functions": {
              "open": { "returns": "stream*", "parameters": [{ "name": "both", "type": "both*" }] },
              "byValue": { "returns": "i64", "parameters": [{ "name": "p", "type": "pair" }] }
            },
            "variables": { "one": "pair" },
            "types": {
              "stream": { "kind": "struct", "tag": "stream_s", "size": 48, "align": 16, "fields": [] },
              "pair": { "kind": "struct", "typedef": "pair", "size": 4, "align": 4, "fields": [] },
              "both": { "kind": "struct", "tag": "both", "size": 160, "align": 16, "fields": [
                { "name": "first", "offset": 0, "type": "pair" }, { "name": "second", "offset": 16, "type": "stream[2]" }, { "name": "last", "offset": 144, "type": "i32" }] },
              "kind": { "kind": "enum", "type": "u32", "members": {} }
            }
            """;
        var log = new List<string>();
        using var program = Build(
            [Program], Items, static options => options.Untyped.UnionWith(["stream", "pair"]), clangOptions: ["-g"], link: static options => options.Exports.Add("one"), log: new Collector(log));

        Assert.Equal("stream* open(both* both)", SignatureOf(program, "open"));
        Assert.Equal("Int64 byValue(Int64 )", SignatureOf(program, "byValue"));
        Assert.Equal("pair* one()", SignatureOf(program, "one"));
        Assert.Contains(log, static line => line.Contains("byValue: it takes or returns 'pair', which has no fields, as was asked for"));
        Assert.Equal(["last"], program.Type("both").GetFields().Select(static field => field.Name));
        Assert.Empty(program.Type("stream").GetFields());
        Assert.Equal("160 1", Use(program, "return $\"{sizeof(both)} {sizeof(stream)}\";"));

        // An enumeration has no layout
        Assert.Equal(
            "lib.types.json has no function, variable, structure or union 'kind', which was to be left without types",
            ErrorOf(Program, Items, static options => options.Untyped.Add("kind")));
    }

    private sealed class Collector(List<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => messages.Add(formatter(state, exception));
    }
}
