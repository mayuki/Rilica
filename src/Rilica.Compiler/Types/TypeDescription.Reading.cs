using System.Text.Json;

namespace Rilica.Compiler.Types;

public sealed partial record TypeDescription
{
    /// <summary>Reads a description. Whether what it says can be is looked at by <see cref="Check"/>.</summary>
    /// <param name="json">The bytes of the file.</param>
    /// <param name="name">What messages call it.</param>
    /// <exception cref="CompileException">It is no JSON, or no description of <see cref="Schema"/>.</exception>
    public static TypeDescription Read(ReadOnlyMemory<byte> json, string name)
    {
        // (editors of Windows can write it, and the reader takes none)
        ReadOnlySpan<byte> mark = [0xEF, 0xBB, 0xBF];
        if (json.Span.StartsWith(mark))
        {
            json = json[mark.Length..];
        }

        try
        {
            using var document = JsonDocument.Parse(
                json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false });
            return new Item(document.RootElement, "").ReadDescription(name);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException) // (text that ends in half a character)
        {
            throw new CompileException($"{name}: {e.Message}");
        }
    }

    /// <summary>A value of the file, and where it is for a message.</summary>
    private readonly record struct Item(JsonElement Value, string Where)
    {
        public TypeDescription ReadDescription(string name)
        {
            // (first the number that says what else there can be)
            if (Value.ValueKind != JsonValueKind.Object || !Value.TryGetProperty("schema", out var schema))
            {
                throw new FormatException("this is no type description: it has no 'schema'");
            }

            if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int version) || version != Schema)
            {
                throw new FormatException($"schema {schema.GetRawText()} is not one that this version of Rilica reads, which is {Schema}");
            }

            string? target = null;
            DescribedAbi? abi = null;
            var description = new TypeDescription { Name = name, Target = "", Abi = new DescribedAbi(0, 0, false) };
            foreach (var item in Items())
            {
                switch (item.Name)
                {
                    case "schema":
                    case "source": // (how the description was made, for whoever makes it again)
                        break;
                    case "target":
                        target = item.Of.Text();
                        break;
                    case "abi":
                        abi = item.Of.ReadAbi();
                        break;
                    case "functions":
                        description = description with { Functions = item.Of.Entries(static function => function.ReadFunction()) };
                        break;
                    case "variables":
                        description = description with { Variables = item.Of.Entries(static variable => variable.ReadType()) };
                        break;
                    case "types":
                        description = description with { Types = item.Of.Entries(static type => type.ReadDescribedType()) };
                        break;
                    case "constants":
                        description = description with { Constants = item.Of.Entries(static constant => constant.ReadConstant()) };
                        break;
                    case "skipped":
                        description = description with { Skipped = item.Of.Entries(static reason => reason.Text()) };
                        break;
                    default:
                        throw Unknown(item.Name);
                }
            }

            return description with { Target = target ?? throw Missing("target"), Abi = abi ?? throw Missing("abi") };
        }

        private DescribedAbi ReadAbi()
        {
            int? pointer = null, @long = null;
            bool? charIsSigned = null;
            foreach (var item in Items())
            {
                switch (item.Name)
                {
                    case "pointer":
                        pointer = (int)item.Of.Integer(0, 16);
                        break;
                    case "long":
                        @long = (int)item.Of.Integer(0, 16);
                        break;
                    case "charIsSigned":
                        charIsSigned = item.Of.Truth();
                        break;
                    default:
                        throw Unknown(item.Name);
                }
            }

            return new DescribedAbi(pointer ?? throw Missing("pointer"), @long ?? throw Missing("long"), charIsSigned ?? throw Missing("charIsSigned"));
        }

        private DescribedFunction ReadFunction()
        {
            CType? returns = null;
            List<DescribedParameter>? parameters = null;
            bool isVariadic = false;
            foreach (var item in Items())
            {
                switch (item.Name)
                {
                    case "returns":
                        returns = item.Of.ReadType();
                        break;
                    case "parameters":
                        parameters = item.Of.Elements(static parameter => parameter.ReadParameter());
                        break;
                    case "variadic":
                        isVariadic = item.Of.Truth();
                        break;
                    default:
                        throw Unknown(item.Name);
                }
            }

            return new DescribedFunction(returns ?? throw Missing("returns"), parameters ?? throw Missing("parameters"), isVariadic);
        }

        private DescribedParameter ReadParameter()
        {
            string? name = null, declared = null;
            CType? type = null;
            foreach (var item in Items())
            {
                switch (item.Name)
                {
                    case "name":
                        name = item.Of.Text();
                        break;
                    case "type":
                        type = item.Of.ReadType();
                        break;
                    case "c":
                        declared = item.Of.Text();
                        break;
                    default:
                        throw Unknown(item.Name);
                }
            }

            return new DescribedParameter(name ?? throw Missing("name"), type ?? throw Missing("type"), declared);
        }

        private DescribedType ReadDescribedType()
        {
            string? kind = null, tag = null, typedef = null;
            long? size = null, align = null;
            List<DescribedField>? fields = null;
            IReadOnlyDictionary<string, string>? omitted = null;
            CType? type = null;
            IReadOnlyDictionary<string, Int128>? members = null;
            CType? returns = null;
            List<CType>? parameters = null;
            bool? isVariadic = null;
            string? problem = null;
            foreach (var item in Items())
            {
                switch (item.Name)
                {
                    case "kind":
                        kind = item.Of.Text();
                        break;
                    case "tag":
                        tag = item.Of.Text();
                        break;
                    case "typedef":
                        typedef = item.Of.Text();
                        break;
                    case "size":
                        size = (long)item.Of.Integer(0, int.MaxValue);
                        break;
                    case "align":
                        align = (long)item.Of.Integer(1, int.MaxValue);
                        break;
                    case "fields":
                        fields = item.Of.Elements(static field => field.ReadField());
                        break;
                    case "omitted":
                        omitted = item.Of.Entries(static reason => reason.Text());
                        break;
                    case "type":
                        type = item.Of.ReadType();
                        break;
                    case "members":
                        members = item.Of.Entries(static member => member.Integer(long.MinValue, ulong.MaxValue));
                        break;
                    case "returns":
                        returns = item.Of.ReadType();
                        break;
                    case "parameters":
                        parameters = item.Of.Elements(static parameter => parameter.ReadType());
                        break;
                    case "variadic":
                        isVariadic = item.Of.Truth();
                        break;
                    case "problem":
                        problem = item.Of.Text();
                        break;
                    default:
                        throw Unknown(item.Name);
                }
            }

            bool isRecord = kind is "struct" or "union", isEnum = kind is "enum", isFunction = kind is "function", isKnown = isFunction && problem is null;
            string? unexpected =
                !isRecord && size is not null ? "size" :
                !isRecord && align is not null ? "align" :
                !isRecord && fields is not null ? "fields" :
                !isRecord && omitted is not null ? "omitted" :
                !isEnum && type is not null ? "type" :
                !isEnum && members is not null ? "members" :
                !isKnown && returns is not null ? "returns" :
                !isKnown && parameters is not null ? "parameters" :
                !isKnown && isVariadic is not null ? "variadic" :
                !isFunction && problem is not null ? "problem" :
                isFunction && tag is not null ? "tag" :
                null;
            return kind switch
            {
                null => throw Missing("kind"),
                "struct" or "union" or "enum" or "opaque" or "function" when unexpected is not null => throw Unknown(unexpected),
                "struct" or "union" => new DescribedRecord(
                    kind == "union",
                    size ?? throw Missing("size"),
                    align ?? throw Missing("align"),
                    fields ?? throw Missing("fields"),
                    omitted ?? new Dictionary<string, string>()) { Tag = tag, Typedef = typedef },
                "enum" => new DescribedEnum(
                    type is CType.Basic { Type: var basic } ? basic : throw (type is null ? Missing("type") : new FormatException($"{Where}type: an enumeration is of an integer, not of {type}")),
                    members ?? throw Missing("members")) { Tag = tag, Typedef = typedef },
                "opaque" => new DescribedOpaque { Tag = tag, Typedef = typedef },
                "function" when problem is not null => new DescribedFunctionType(null, []) { Typedef = typedef, Problem = problem },
                "function" => new DescribedFunctionType(
                    returns ?? throw Missing("returns"), parameters ?? throw Missing("parameters"), isVariadic ?? false) { Typedef = typedef },
                _ => throw new FormatException($"{Where}kind has to be struct, union, enum, opaque or function, not '{kind}'"),
            };
        }

        private DescribedField ReadField()
        {
            string? name = null;
            long? offset = null;
            CType? type = null;
            foreach (var item in Items())
            {
                switch (item.Name)
                {
                    case "name":
                        name = item.Of.Text();
                        break;
                    case "offset":
                        offset = (long)item.Of.Integer(0, int.MaxValue);
                        break;
                    case "type":
                        type = item.Of.ReadType();
                        break;
                    default:
                        throw Unknown(item.Name);
                }
            }

            return new DescribedField(name ?? throw Missing("name"), offset ?? throw Missing("offset"), type ?? throw Missing("type"));
        }

        private DescribedConstant ReadConstant()
        {
            string? type = null;
            Item? value = null;
            foreach (var item in Items())
            {
                switch (item.Name)
                {
                    case "type":
                        type = item.Of.Text();
                        break;
                    case "value":
                        value = item.Of;
                        break;
                    default:
                        throw Unknown(item.Name);
                }
            }

            var given = value ?? throw Missing("value");
            return new DescribedConstant(type switch
            {
                null => throw Missing("type"),
                "i32" => (int)given.Integer(int.MinValue, int.MaxValue),
                "u32" => (uint)given.Integer(uint.MinValue, uint.MaxValue),
                "i64" => (long)given.Integer(long.MinValue, long.MaxValue),
                "u64" => (ulong)given.Integer(ulong.MinValue, ulong.MaxValue),
                "f64" => given.Number(),
                "string" => given.Text(),
                _ => throw new FormatException($"{Where}type has to be i32, u32, i64, u64, f64 or string, not '{type}'"),
            });
        }

        // ---- The values of JSON ----

        private IEnumerable<(string Name, Item Of)> Items()
        {
            if (Value.ValueKind != JsonValueKind.Object)
            {
                throw Expected("an object");
            }

            string where = Where;
            return Value.EnumerateObject().Select(item => (item.Name, new Item(item.Value, $"{where}{item.Name}: ")));
        }

        /// <summary>The entries of an object whose names are those of the program, in their order.</summary>
        private OrderedDictionary<string, T> Entries<T>(Func<Item, T> read)
        {
            var entries = new OrderedDictionary<string, T>(StringComparer.Ordinal);
            foreach (var (name, item) in Items())
            {
                entries.Add(name, read(item));
            }

            return entries;
        }

        private List<T> Elements<T>(Func<Item, T> read)
        {
            if (Value.ValueKind != JsonValueKind.Array)
            {
                throw Expected("a list");
            }

            string where = Where[..^": ".Length];
            return [.. Value.EnumerateArray().Select((element, i) => read(new Item(element, $"{where} {i + 1}: ")))];
        }

        private string Text() => Value.ValueKind == JsonValueKind.String ? Value.GetString()! : throw Expected("a string");

        private bool Truth() => Value.ValueKind is JsonValueKind.True or JsonValueKind.False ? Value.GetBoolean() : throw Expected("true or false");

        private Int128 Integer(Int128 least, Int128 most)
        {
            // (not by way of a double, which has no place for all digits of 64 bits)
            Int128? value = Value.ValueKind != JsonValueKind.Number ? null : Value.TryGetInt64(out long signed) ? signed : Value.TryGetUInt64(out ulong unsigned) ? unsigned : null;
            return value is { } given && given >= least && given <= most ? given : throw Expected($"an integer from {least} to {most}");
        }

        private double Number() =>
            Value.ValueKind == JsonValueKind.Number && Value.TryGetDouble(out double value) && double.IsFinite(value) ? value : throw Expected("a number");

        private CType ReadType() => CType.TryParse(Text(), out var type, out string? problem) ? type : throw new FormatException(Where + problem);

        private FormatException Expected(string what) => new($"{(Where.Length > 0 ? Where[..^": ".Length] : "the file")} has to be {what}");

        private FormatException Missing(string name) => new($"{Where}'{name}' is missing");

        private FormatException Unknown(string name) => new($"{Where}unknown item '{name}'");
    }
}
