using System.Globalization;
using System.Text;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>
/// Asks clang for the values of macros, in runs of their own: a text that is no expression is an error, which is to have no effect on the
/// questions about the types, and <see cref="Probe"/> takes macros away that these need.
/// </summary>
internal static class MacroProbe
{
    private const string Value = "value_", Type = "type_", End = "end";

    /// <summary>What clang says of a macro.</summary>
    /// <param name="Number">Its value, if it is an integer.</param>
    /// <param name="Expression">What it stands for, with the type of that beside it; null if it is no expression.</param>
    public sealed record Answer(string Name, Int128? Number, AstNode? Expression);

    /// <summary>Asks for the values of macros.</summary>
    /// <param name="headers">The C that includes the headers.</param>
    /// <param name="limit">
    /// What clang may take for them. Most of these texts were never meant to be expressions, and clang does not end for all of them, or a
    /// short one stands for very much.
    /// </param>
    /// <exception cref="ToolchainException">There is no answer.</exception>
    public static async Task<List<Answer>> AskAsync(ClangProcess clang, string headers, IReadOnlyList<string> macros, ClangProcess.Limit limit)
    {
        var asked = new List<string>(macros);
        while (asked.Count > 0)
        {
            // (each question has a line, by which an error is one of a macro)
            var text = new StringBuilder(headers).Append("#undef enum\n#undef typedef\n");
            int first = headers.Count(static c => c == '\n') + 3;
            for (int i = 0; i < asked.Count; i++)
            {
                text.Append(CultureInfo.InvariantCulture, $"enum {{ {Probe.Prefix}{Value}{i} = ({asked[i]}) }};\ntypedef __typeof__(({asked[i]})) {Probe.Prefix}{Type}{i};\n");
            }

            text.Append(CultureInfo.InvariantCulture, $"enum {{ {Probe.Prefix}{End} = 1 }};\n");
            var result = await clang.Describe(text.ToString(), Probe.Prefix, limit);
            var answers = ClangAst.ReadSeveral(result.Output.Span).Where(static node => node.Name is not null).ToLookup(static node => node.Name![Probe.Prefix.Length..], StringComparer.Ordinal);

            // A macro can take all that follows into its question, by way of another one (#define BEGIN { and #define START BEGIN). It is the last
            // one that is there itself. It has an error, but so has every string
            int missing = Enumerable.Range(0, asked.Count + 1).FirstOrDefault(i => !answers.Contains(i == asked.Count ? End : $"{Value}{i}"), -1);
            if (missing >= 0)
            {
                asked.RemoveAt(Math.Max(missing - 1, 0));
                continue;
            }

            var wrong = new HashSet<int>();
            foreach (string error in result.Errors)
            {
                int line = LineOf(error);
                if (line < first)
                {
                    throw new ToolchainException($"clang cannot read the macros of the headers: {error}");
                }

                wrong.Add(line - first);
            }

            // (a number can be there in spite of an error: clang adds the parenthesis that `( 1` has not)
            return
            [
                .. asked.Select((name, i) => new Answer(
                    name,
                    wrong.Contains(2 * i) || wrong.Contains((2 * i) + 1) ? null : answers[$"{Value}{i}"].Select(Probe.ValueOf).FirstOrDefault(static value => value is not null),
                    wrong.Contains((2 * i) + 1) ? null : answers[$"{Type}{i}"].FirstOrDefault()?.InnerTypes.LastOrDefault())),
            ];
        }

        return [];
    }

    /// <summary>The line of the questions that an error is of, or 0 for one of a file.</summary>
    private static int LineOf(string error)
    {
        const string Questions = "<stdin>:";
        int end = error.StartsWith(Questions, StringComparison.Ordinal) ? error.IndexOf(':', Questions.Length) : -1;
        return end > 0 && int.TryParse(error.AsSpan()[Questions.Length..end], NumberStyles.None, CultureInfo.InvariantCulture, out int line) ? line : 0;
    }
}
