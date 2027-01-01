using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Rilica.Compiler.Types;

public sealed partial record TypeDescription
{
    /// <summary>
    /// Writes the description as a file that <see cref="Read"/> reads, for people to read too: a function or a type has a line for each of its
    /// parts. The same description is always the same bytes.
    /// </summary>
    public byte[] ToJson()
    {
        var text = new JsonText();
        text.Object(null, () =>
        {
            text.Item("schema", $"{Schema}");
            text.Item("target", Quoted(Target));
            text.Item("abi", Line(("pointer", $"{Abi.Pointer}"), ("long", $"{Abi.Long}"), ("charIsSigned", Truth(Abi.CharIsSigned))));
            if (Source is { } source)
            {
                text.Object("source", () =>
                {
                    if (source.Library is not null)
                    {
                        text.Item("library", Quoted(source.Library));
                    }

                    text.Item("headers", List(source.Headers));
                    text.Item("flags", List(source.Flags));
                    if (source.Clang is not null)
                    {
                        text.Item("clang", Quoted(source.Clang));
                    }

                    text.List("files", source.Files.Select(static file => Line(("path", Quoted(file.Path)), ("sha256", file.Hash is { } hash ? Quoted(hash) : null))));
                });
            }

            text.Entries("functions", Functions, Write);
            text.Entries("variables", Variables, (name, type) => text.Item(name, Quoted(type)));
            text.Entries("types", Types, Write);
            text.Entries("constants", Constants, (name, constant) => text.Item(name, Line(("type", TypeOf(constant.Value)), ("value", ValueOf(constant.Value)))));
            text.Entries("skipped", Skipped, (name, reason) => text.Item(name, Quoted(reason)));
        });
        return text.ToBytes();

        void Write(string name, object entry) => text.Object(name, () =>
        {
            switch (entry)
            {
                case DescribedFunction function:
                    text.Item("returns", Quoted(function.Returns));
                    text.List("parameters", function.Parameters.Select(static parameter =>
                        Line(("name", Quoted(parameter.Name)), ("type", Quoted(parameter.Type)), ("c", parameter.Declared is { } declared ? Quoted(declared) : null))));
                    if (function.IsVariadic)
                    {
                        text.Item("variadic", Truth(true));
                    }

                    break;
                case DescribedRecord record:
                    WriteNames(record.IsUnion ? "union" : "struct", record);
                    text.Item("size", $"{record.Size}");
                    text.Item("align", $"{record.Align}");
                    text.List("fields", record.Fields.Select(static field =>
                        Line(("name", Quoted(field.Name)), ("offset", $"{field.Offset}"), ("type", Quoted(field.Type)))));
                    if (record.Omitted.Count > 0)
                    {
                        text.Entries("omitted", record.Omitted, (field, reason) => text.Item(field, Quoted(reason)));
                    }

                    break;
                case DescribedEnum enumeration:
                    WriteNames("enum", enumeration);
                    text.Item("type", Quoted(new CType.Basic(enumeration.Type)));
                    text.Entries("members", enumeration.Members, (member, value) => text.Item(member, value.ToString(CultureInfo.InvariantCulture)));
                    break;
                case DescribedFunctionType function:
                    WriteNames("function", function);
                    if (function.Returns is null)
                    {
                        text.Item("problem", Quoted(function.Problem ?? ""));
                        break;
                    }

                    text.Item("returns", Quoted(function.Returns));
                    text.Item("parameters", List([.. function.Parameters.Select(static parameter => parameter.ToString())]));
                    if (function.IsVariadic)
                    {
                        text.Item("variadic", Truth(true));
                    }

                    break;
                case DescribedOpaque opaque:
                    WriteNames("opaque", opaque);
                    break;
            }
        });

        void WriteNames(string kind, DescribedType type)
        {
            text.Item("kind", Quoted(kind));
            foreach (var (item, name) in (ReadOnlySpan<(string, string?)>)[("tag", type.Tag), ("typedef", type.Typedef)])
            {
                if (name is not null)
                {
                    text.Item(item, Quoted(name));
                }
            }
        }

        static string List(IReadOnlyList<string> texts) => $"[{string.Join(", ", texts.Select(static text => Quoted(text)))}]";

        static string TypeOf(object value) => Quoted(value switch
        {
            int => "i32",
            uint => "u32",
            long => "i64",
            ulong => "u64",
            double => "f64",
            _ => "string",
        });

        static string ValueOf(object value) => value as string is { } characters ? Quoted(characters) : ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture);
    }

    private static string Truth(bool value) => value ? "true" : "false";

    private static string Quoted(CType type) => Quoted(type.ToString());

    // (the file is read by people, and is no part of a page)
    private static string Quoted(string value) => $"\"{JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";

    /// <summary>An object on one line.</summary>
    private static string Line(params ReadOnlySpan<(string Name, string? Value)> items)
    {
        var line = new StringBuilder("{");
        foreach (var (name, value) in items)
        {
            if (value is not null)
            {
                line.Append(line.Length == 1 ? " " : ", ").Append(Quoted(name)).Append(": ").Append(value);
            }
        }

        return line.Append(" }").ToString();
    }

    /// <summary>
    /// The text of a JSON file. (A <see cref="Utf8JsonWriter"/> puts everything on a line of its own or nothing, and a description of ten
    /// thousand lines has five for each parameter then.)
    /// </summary>
    private sealed class JsonText
    {
        private readonly StringBuilder _text = new();
        private int _depth;
        private bool _isFirst = true;

        public byte[] ToBytes() => Encoding.UTF8.GetBytes(_text.Append('\n').ToString());

        public void Item(string name, string value) => NewLine().Append(Quoted(name)).Append(": ").Append(value);

        public void Object(string? name, Action content) => Within('{', '}', name, content);

        public void Entries<T>(string name, IReadOnlyDictionary<string, T> entries, Action<string, T> write) => Object(name, () =>
        {
            foreach (var (key, entry) in entries)
            {
                write(key, entry);
            }
        });

        public void List(string name, IEnumerable<string> elements) => Within('[', ']', name, () =>
        {
            foreach (string element in elements)
            {
                NewLine().Append(element);
            }
        });

        private void Within(char open, char close, string? name, Action content)
        {
            if (name is not null)
            {
                Item(name, "");
            }

            _text.Append(open);
            _depth++;
            _isFirst = true;
            content();
            _depth--;
            if (!_isFirst)
            {
                _text.Append('\n').Append(' ', _depth * 2);
            }

            _isFirst = false;
            _text.Append(close);
        }

        private StringBuilder NewLine()
        {
            _text.Append(_isFirst ? "\n" : ",\n").Append(' ', _depth * 2);
            _isFirst = false;
            return _text;
        }
    }
}
