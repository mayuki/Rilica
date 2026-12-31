using System.Globalization;
using System.Text.Json;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>A declaration or a type, or a part of an expression, as clang describes it: what the headers are read by, and no more of it.</summary>
internal sealed class AstNode
{
    /// <summary>What it is, by the name of clang's class: <c>RecordDecl</c>, <c>PointerType</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>What other nodes of the same run of clang call it.</summary>
    public ulong Id { get; set; }

    public string? Name { get; set; }

    /// <summary>The name that a function or a variable has in the object, which <c>__asm__("name")</c> can have changed.</summary>
    public string? SymbolName { get; set; }

    /// <summary>The path of the file that it is in, as clang has it.</summary>
    public string? File { get; set; }

    /// <summary>Whether clang declares it by itself.</summary>
    public bool IsImplicit { get; set; }

    /// <summary><c>static</c> or <c>extern</c>, if it says so.</summary>
    public string? StorageClass { get; set; }

    public bool IsInline { get; set; }

    /// <summary>Whether a function takes variable arguments.</summary>
    public bool IsVariadic { get; set; }

    /// <summary><c>struct</c> or <c>union</c>.</summary>
    public string? Tag { get; set; }

    /// <summary>Whether a structure or a union has its fields here.</summary>
    public bool IsDefinition { get; set; }

    public bool IsBitField { get; set; }

    /// <summary>The type as C writes it.</summary>
    public string? Type { get; set; }

    /// <summary>What is written after the type's own name: <c>const</c>, of a node that has nothing else.</summary>
    public string? Qualifiers { get; set; }

    /// <summary>What a type is of that has a declaration: a structure, an enumeration, a typedef.</summary>
    public (ulong Id, string Name)? Declaration { get; set; }

    /// <summary>The number of elements of an array.</summary>
    public long Count { get; set; }

    /// <summary>The value of a constant expression or a literal.</summary>
    public string? Value { get; set; }

    /// <summary>The operator of an expression that has one.</summary>
    public string? Operator { get; set; }

    public IReadOnlyList<AstNode> Inner { get; set; } = [];

    /// <summary>The nodes under it that are types.</summary>
    public IEnumerable<AstNode> InnerTypes => Inner.Where(static node => node.Kind.EndsWith("Type", StringComparison.Ordinal));
}

/// <summary>Reads what <c>clang -Xclang -ast-dump=json</c> writes.</summary>
/// <remarks>
/// The files are large: 30 MB for the headers of Mbed TLS, most of it places and the bodies of inline functions. So this keeps
/// what <see cref="AstNode"/> has, where a <see cref="JsonDocument"/> has a place for every word.
/// </remarks>
internal ref struct ClangAst
{
    private Utf8JsonReader _reader;

    /// <summary>
    /// The file of the last place that was read. clang writes the file of a place only where it is another than that of the place it wrote
    /// before, whatever that was of: so every place is read, in the order in which they are written.
    /// </summary>
    private string? _file;

    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _strings;

    private ClangAst(ReadOnlySpan<byte> json)
    {
        // (as deep as an expression is nested; clang itself goes as deep when it writes it)
        _reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 1_000_000, AllowMultipleValues = true });
        _strings = new HashSet<string>(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>Reads the declarations of a file.</summary>
    /// <exception cref="JsonException">It is not what clang writes.</exception>
    public static IReadOnlyList<AstNode> Read(ReadOnlySpan<byte> json)
    {
        var ast = new ClangAst(json);
        ast._reader.Read();
        return ast.ReadNode().Inner;
    }

    /// <summary>Reads declarations of which each is described by itself.</summary>
    /// <inheritdoc cref="Read"/>
    public static List<AstNode> ReadSeveral(ReadOnlySpan<byte> json)
    {
        var ast = new ClangAst(json);
        var nodes = new List<AstNode>();
        while (ast._reader.Read())
        {
            nodes.Add(ast.ReadNode());
        }

        return nodes;
    }

    private AstNode ReadNode()
    {
        var node = new AstNode();
        Expect(JsonTokenType.StartObject);
        while (_reader.Read() && _reader.TokenType == JsonTokenType.PropertyName)
        {
            // (a comparison for each name, in the order of how often they are there)
            if (_reader.ValueTextEquals("id"u8))
            {
                _reader.Read();
                node.Id = Id();
            }
            else if (_reader.ValueTextEquals("kind"u8))
            {
                node.Kind = Text() ?? "";
            }
            else if (_reader.ValueTextEquals("loc"u8))
            {
                ReadPlace();
                node.File = _file;
            }
            else if (_reader.ValueTextEquals("range"u8))
            {
                ReadPlace();
            }
            else if (_reader.ValueTextEquals("type"u8))
            {
                node.Type = ReadReference("qualType"u8).Text;
            }
            else if (_reader.ValueTextEquals("inner"u8))
            {
                node.Inner = ReadInner(HasPartsToKeep(node.Kind));
            }
            else if (_reader.ValueTextEquals("name"u8))
            {
                node.Name = Text();
            }
            else if (_reader.ValueTextEquals("mangledName"u8))
            {
                node.SymbolName = Text();
            }
            else if (_reader.ValueTextEquals("decl"u8))
            {
                var (id, name) = ReadReference("name"u8);
                node.Declaration = (id, name ?? "");
            }
            else if (_reader.ValueTextEquals("value"u8))
            {
                node.Value = Text();
            }
            else if (_reader.ValueTextEquals("opcode"u8))
            {
                node.Operator = Text();
            }
            else if (_reader.ValueTextEquals("isImplicit"u8))
            {
                node.IsImplicit = Truth();
            }
            else if (_reader.ValueTextEquals("storageClass"u8))
            {
                node.StorageClass = Text();
            }
            else if (_reader.ValueTextEquals("inline"u8))
            {
                node.IsInline = Truth();
            }
            else if (_reader.ValueTextEquals("variadic"u8))
            {
                node.IsVariadic = Truth();
            }
            else if (_reader.ValueTextEquals("tagUsed"u8))
            {
                node.Tag = Text();
            }
            else if (_reader.ValueTextEquals("completeDefinition"u8))
            {
                node.IsDefinition = Truth();
            }
            else if (_reader.ValueTextEquals("isBitfield"u8))
            {
                node.IsBitField = Truth();
            }
            else if (_reader.ValueTextEquals("qualifiers"u8))
            {
                node.Qualifiers = Text();
            }
            else if (_reader.ValueTextEquals("size"u8))
            {
                _reader.Read();
                node.Count = _reader.TokenType == JsonTokenType.Number && _reader.TryGetInt64(out long count) ? count : long.MaxValue;
            }
            else
            {
                _reader.Read();
                _reader.Skip();
            }
        }

        Expect(JsonTokenType.EndObject);
        return node;
    }

    /// <summary>Whether what is in a node is looked at by anybody: not the code of a function, nor what a variable begins with.</summary>
    private static bool HasPartsToKeep(string kind) => kind is not ("CompoundStmt" or "VarDecl" or "ParmVarDecl" or "FieldDecl");

    private IReadOnlyList<AstNode> ReadInner(bool isKept)
    {
        _reader.Read();
        Expect(JsonTokenType.StartArray);
        List<AstNode>? inner = null;
        if (!isKept)
        {
            ReadPlacesInArray();
        }

        while (isKept && _reader.Read() && _reader.TokenType == JsonTokenType.StartObject)
        {
            var node = ReadNode();
            if (node.Kind.Length > 0)
            {
                (inner ??= []).Add(node);
            }
        }

        Expect(JsonTokenType.EndArray);
        return inner ?? (IReadOnlyList<AstNode>)[];
    }

    /// <summary>Reads an array of nodes for their places alone, and not node by node: a function can be nested deeper than the stack is.</summary>
    private void ReadPlacesInArray()
    {
        int depth = _reader.CurrentDepth;
        while (_reader.Read() && _reader.CurrentDepth > depth)
        {
            if (_reader.TokenType != JsonTokenType.PropertyName || _reader.ValueTextEquals("inner"u8))
            {
                // (a node or an array of nodes begins or ends)
            }
            else if (_reader.ValueTextEquals("loc"u8) || _reader.ValueTextEquals("range"u8))
            {
                ReadPlace();
            }
            else
            {
                _reader.Read();
                _reader.Skip();
            }
        }
    }

    /// <summary>
    /// Reads a place or a range of places, of which only the file is of interest. In a macro there are two, that of the text and that of its
    /// use; the second is where a declaration is.
    /// </summary>
    private void ReadPlace()
    {
        _reader.Read();
        if (_reader.TokenType != JsonTokenType.StartObject)
        {
            return;
        }

        while (_reader.Read() && _reader.TokenType == JsonTokenType.PropertyName)
        {
            if (_reader.ValueTextEquals("file"u8))
            {
                _file = Text();
            }
            else if (_reader.ValueTextEquals("begin"u8) || _reader.ValueTextEquals("end"u8) || _reader.ValueTextEquals("spellingLoc"u8) || _reader.ValueTextEquals("expansionLoc"u8))
            {
                ReadPlace();
            }
            else
            {
                // (the file of includedFrom is not that of the place)
                _reader.Read();
                _reader.Skip();
            }
        }
    }

    /// <summary>Reads an object for its id and one of its texts.</summary>
    private (ulong Id, string? Text) ReadReference(ReadOnlySpan<byte> name)
    {
        _reader.Read();
        Expect(JsonTokenType.StartObject);
        ulong id = 0;
        string? text = null;
        while (_reader.Read() && _reader.TokenType == JsonTokenType.PropertyName)
        {
            if (_reader.ValueTextEquals(name))
            {
                text = Text();
            }
            else if (_reader.ValueTextEquals("id"u8))
            {
                _reader.Read();
                id = Id();
            }
            else
            {
                _reader.Read();
                _reader.Skip();
            }
        }

        return (id, text);
    }

    /// <summary>The number that the text of an id is (<c>0x56298af95a20</c>).</summary>
    private readonly ulong Id() =>
        _reader.TokenType == JsonTokenType.String && _reader.ValueSpan.StartsWith("0x"u8) && ulong.TryParse(_reader.ValueSpan[2..], NumberStyles.AllowHexSpecifier, null, out ulong id) ? id : 0;

    private bool Truth()
    {
        _reader.Read();
        return _reader.TokenType == JsonTokenType.True;
    }

    /// <summary>Reads a string, or null for what is none. The same one is there many times.</summary>
    private string? Text()
    {
        _reader.Read();
        if (_reader.TokenType != JsonTokenType.String)
        {
            _reader.Skip();
            return null;
        }

        const int OnStack = 256;
        if (_reader.ValueSpan.Length > OnStack)
        {
            return _reader.GetString();
        }

        Span<char> text = stackalloc char[OnStack];
        text = text[.._reader.CopyString(text)];
        if (!_strings.TryGetValue(text, out string? kept))
        {
            _strings.Add(text);
            _strings.TryGetValue(text, out kept);
        }

        return kept;
    }

    private readonly void Expect(JsonTokenType type)
    {
        if (_reader.TokenType != type)
        {
            throw new JsonException($"clang's description of the declarations has {_reader.TokenType} at {_reader.TokenStartIndex}, and not {type}");
        }
    }
}
