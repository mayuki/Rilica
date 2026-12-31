using System.Diagnostics.CodeAnalysis;

namespace Rilica.Compiler.Types;

/// <summary>The types that a type description has by itself: those of C with their sizes on the target.</summary>
public enum BasicType
{
    /// <summary>Nothing: what a function returns that returns nothing, and what a <c>void*</c> points to.</summary>
    Void,
    Bool,
    I8,
    U8,
    I16,
    U16,
    I32,
    U32,
    I64,
    U64,
    F32,
    F64,

    /// <summary>A function, of which there are only pointers.</summary>
    Func,
}

/// <summary>
/// A type of C as a type description writes it: <c>u8*</c>, <c>z_stream*</c>, <c>i32[4]</c>. An array of arrays is written from
/// the inside: <c>int m[3][4]</c> is <c>i32[4][3]</c>.
/// </summary>
public abstract record CType
{
    /// <summary>One of the types that need no description.</summary>
    public sealed record Basic(BasicType Type) : CType
    {
        public override string ToString() => Type.ToString().ToLowerInvariant();
    }

    /// <summary>A type of <see cref="TypeDescription.Types"/>.</summary>
    public sealed record Named(string Name) : CType
    {
        public override string ToString() => Name;
    }

    public sealed record Pointer(CType Element) : CType
    {
        public override string ToString() => $"{Element}*";
    }

    /// <param name="Count">The number of elements, or 0 for a variable whose declaration does not say it (<c>extern const char version[];</c>).</param>
    public sealed record Array(CType Element, int Count) : CType
    {
        public override string ToString() => Count == 0 ? $"{Element}[]" : $"{Element}[{Count}]";
    }

    /// <summary>The names that are no names of described types.</summary>
    private static readonly Dictionary<string, BasicType> s_basicTypes =
        Enum.GetValues<BasicType>().ToDictionary(static type => type.ToString().ToLowerInvariant(), StringComparer.Ordinal);

    /// <summary>Whether a described type cannot have the name, because a type without a description has it.</summary>
    public static bool IsBasicName(string name) => s_basicTypes.ContainsKey(name);

    /// <summary>Whether a name is one that C can have, and that a type expression can therefore contain.</summary>
    /// <remarks>Which of the letters beyond ASCII C takes, its compiler has decided before.</remarks>
    public static bool IsName(string name) =>
        name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(static c => c is '_' or '$' || char.IsAsciiLetterOrDigit(c) || (!char.IsAscii(c) && !char.IsControl(c) && !char.IsWhiteSpace(c)));

    /// <summary>Reads a type as a type description writes it.</summary>
    /// <param name="problem">What is wrong with the text, if it is no type.</param>
    public static bool TryParse(string text, [NotNullWhen(true)] out CType? type, [NotNullWhen(false)] out string? problem)
    {
        int end = text.AsSpan().IndexOfAny('*', '[');
        string name = end < 0 ? text : text[..end];
        type = null;
        problem = null;
        if (!IsName(name))
        {
            problem = $"'{text}' is no type";
            return false;
        }

        CType parsed = s_basicTypes.TryGetValue(name, out var basic) ? new Basic(basic) : new Named(name);
        for (var rest = text.AsSpan(name.Length); rest.Length > 0;)
        {
            if (rest[0] == '*')
            {
                parsed = new Pointer(parsed);
                rest = rest[1..];
                continue;
            }

            int close = rest.IndexOf(']');
            int count = 0;
            if (rest[0] != '[' || close < 0 || (close > 1 && !int.TryParse(rest[1..close], System.Globalization.NumberStyles.None, null, out count)))
            {
                problem = $"'{text}' is no type";
                return false;
            }

            if (count == 0 && close > 1)
            {
                // (the runtime does not load a type with an array of no elements)
                problem = $"'{text}' is an array without elements: leave it out";
                return false;
            }

            parsed = new Array(parsed, count);
            rest = rest[(close + 1)..];
        }

        type = parsed;
        return true;
    }

    /// <exception cref="FormatException">The text is no type.</exception>
    public static CType Parse(string text) => TryParse(text, out var type, out string? problem) ? type : throw new FormatException(problem);
}
