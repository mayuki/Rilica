using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>The values of C's literals, which clang writes as C does.</summary>
internal static class Literals
{
    /// <summary>The number of a floating-point literal, with a sign or without; null for any other expression, and for one that is infinite.</summary>
    public static double? FloatingPointOf(AstNode expression)
    {
        switch (expression)
        {
            case { Kind: "ParenExpr" or "UnaryOperator", Operator: null or "+" or "-", Inner: [var inner, ..] }:
                return expression.Operator == "-" ? -FloatingPointOf(inner) : FloatingPointOf(inner);
            case { Kind: "FloatingLiteral", Value: { } value }:
                return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : null;
            default:
                return null;
        }
    }

    /// <summary>The number of an integer literal, with a sign or without; null for any other expression.</summary>
    public static Int128? IntegerOf(AstNode expression) => expression switch
    {
        { Kind: "ParenExpr" or "UnaryOperator" or "ImplicitCastExpr", Operator: null or "+" or "-", Inner: [var inner, ..] } =>
            expression.Operator == "-" ? -IntegerOf(inner) : IntegerOf(inner),
        { Kind: "IntegerLiteral", Value: { } value } => Int128.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null,
        _ => null,
    };

    /// <summary>The text of a string literal; null for any other expression, for one of wide characters, and for bytes that are no UTF-8.</summary>
    public static string? TextOf(AstNode expression)
    {
        // (clang writes the parts of a string as one, with a backslash before what has to have one, and other bytes as three octal digits)
        if (expression is not { Kind: "StringLiteral", Value: { } literal })
        {
            return null;
        }

        var text = literal.AsSpan();
        text = text.StartsWith("u8", StringComparison.Ordinal) ? text[2..] : text;
        if (text is not ['"', .. var written, '"'])
        {
            return null;
        }

        var bytes = new List<byte>(written.Length);
        for (int i = 0; i < written.Length; i++)
        {
            if (written[i] != '\\')
            {
                if (!char.IsAscii(written[i]))
                {
                    return null;
                }

                bytes.Add((byte)written[i]);
                continue;
            }

            if (++i == written.Length)
            {
                return null;
            }

            if (written[i] is >= '0' and <= '3' && i + 2 < written.Length)
            {
                bytes.Add((byte)(((written[i] - '0') << 6) | ((written[i + 1] - '0') << 3) | (written[i + 2] - '0')));
                i += 2;
                continue;
            }

            int escape = "abfnrtv\\\"'?".IndexOf(written[i]);
            if (escape < 0)
            {
                return null;
            }

            bytes.Add("\a\b\f\n\r\t\v\\\"'?"u8[escape]);
        }

        byte[] given = [.. bytes];
        return Utf8.IsValid(given) ? Encoding.UTF8.GetString(given) : null;
    }
}
