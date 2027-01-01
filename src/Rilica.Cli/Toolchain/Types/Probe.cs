using System.Globalization;
using System.Text;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>
/// Questions to clang, as C that follows the headers: the type of an expression is that of a typedef, and a number is an enumerator.
/// Nothing of C is read or computed here.
/// </summary>
internal sealed class Probe(string headers)
{
    /// <summary>What the names begin with that this declares.</summary>
    public const string Prefix = "rilica_probe_";

    /// <summary>The words of C in the questions, which a header can have made macros (<c>#define char signed char</c>).</summary>
    private static readonly string[] s_words = ["char", "short", "int", "long", "void", "struct", "union", "enum", "typedef", "sizeof"];

    private readonly StringBuilder _text = new StringBuilder(headers).AppendJoin("", s_words.Select(static word => $"#undef {word}\n"));

    /// <summary>Whether a name is one of a question, and none of the headers.</summary>
    public static bool IsQuestion(string name) => name.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Asks for the type of an expression or a type.</summary>
    /// <param name="question">The name of the question.</param>
    /// <param name="names">The names in the expression that are the header's.</param>
    public void AskType(string question, string expression, params ReadOnlySpan<string> names)
    {
        Undefine(names);
        _text.Append(CultureInfo.InvariantCulture, $"typedef __typeof__({expression}) {Prefix}{question};\n");
    }

    /// <summary>Asks for the value of an integer.</summary>
    /// <inheritdoc cref="AskType"/>
    public void AskNumber(string question, string expression, params ReadOnlySpan<string> names)
    {
        Undefine(names);
        _text.Append(CultureInfo.InvariantCulture, $"enum {{ {Prefix}{question} = ({expression}) }};\n");
    }

    /// <summary>
    /// Takes macros away. The names are those that the declarations have after the preprocessor, and it would replace them again: musl has a
    /// field <c>sa_handler</c> in a union, and a macro <c>sa_handler</c> that is <c>__sa_handler.sa_handler</c>.
    /// </summary>
    private void Undefine(ReadOnlySpan<string> names)
    {
        foreach (string name in names)
        {
            _text.Append(CultureInfo.InvariantCulture, $"#undef {name}\n");
        }
    }

    public override string ToString() => _text.ToString();

    /// <summary>Clang's answers, by the names of the questions. One that it could not answer is not there.</summary>
    public sealed class Answers
    {
        private readonly Dictionary<string, AstNode> _types = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Int128> _numbers = new(StringComparer.Ordinal);

        public Answers(IReadOnlyList<AstNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node is { Kind: "TypedefDecl", Name: { } typedef } && IsQuestion(typedef) && node.InnerTypes.LastOrDefault() is { } type)
                {
                    _types[typedef[Prefix.Length..]] = type;
                }
                else if (node.Kind == "EnumDecl")
                {
                    foreach (var number in node.Inner)
                    {
                        if (number is { Kind: "EnumConstantDecl", Name: { } name } && IsQuestion(name) && ValueOf(number) is { } value)
                        {
                            _numbers[name[Prefix.Length..]] = value;
                        }
                    }
                }
            }
        }

        public AstNode? TypeOf(string question) => _types.GetValueOrDefault(question);

        public Int128? NumberOf(string question) => _numbers.TryGetValue(question, out var value) ? value : null;

    }

    /// <summary>The value of an enumerator that clang computed, under the conversions that it wrote around it.</summary>
    public static Int128? ValueOf(AstNode node)
    {
        foreach (var inner in node.Inner)
        {
            if (inner is { Kind: "ConstantExpr", Value: { } text })
            {
                return
                    text is "true" or "false" ? text == "true" ? 1 : 0 :
                    Int128.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
            }

            if (ValueOf(inner) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
