namespace Rilica.Cli.Toolchain;

/// <summary>A pattern of names as linkers have it: <c>*</c>, <c>?</c>, and <c>[...]</c> with ranges and, after <c>!</c> or <c>^</c>, what is not meant.</summary>
internal sealed class Glob
{
    /// <summary>What one character of a name may be. A run of any characters is null.</summary>
    private readonly List<Func<char, bool>?> _parts = [];

    /// <exception cref="ToolchainException">A <c>[</c> has no end.</exception>
    public Glob(string pattern)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            switch (c)
            {
                case '*':
                    _parts.Add(null);
                    break;
                case '?':
                    _parts.Add(static _ => true);
                    break;
                case '[':
                    // (a bracket that comes first is one of the characters, and not the end)
                    bool isNegated = i + 1 < pattern.Length && (pattern[i + 1] is '!' or '^');
                    int start = isNegated ? i + 2 : i + 1;
                    int end = start < pattern.Length ? pattern.IndexOf(']', start + 1) : -1;
                    if (end < 0)
                    {
                        throw new ToolchainException($"the pattern '{pattern}' has a [ without its ]");
                    }

                    var ranges = RangesOf(pattern[start..end]);
                    _parts.Add(character => ranges.Exists(range => character >= range.First && character <= range.Last) != isNegated);
                    i = end;
                    break;
                default:
                    _parts.Add(character => character == c);
                    break;
            }
        }
    }

    /// <summary>Whether a text is a pattern, and not the name that it matches alone.</summary>
    public static bool IsPattern(string text) => text.AsSpan().ContainsAny('*', '?', '[');

    private static List<(char First, char Last)> RangesOf(string characters)
    {
        var ranges = new List<(char, char)>();
        for (int i = 0; i < characters.Length; i++)
        {
            bool isRange = i + 2 < characters.Length && characters[i + 1] == '-';
            ranges.Add((characters[i], characters[isRange ? i + 2 : i]));
            i += isRange ? 2 : 0;
        }

        return ranges;
    }

    public bool Matches(string name)
    {
        // Where a part does not match, the last run of any characters takes one more
        int part = 0, position = 0, run = -1, runEnd = 0;
        while (position < name.Length)
        {
            if (part < _parts.Count && _parts[part] is null)
            {
                run = part++;
                runEnd = position;
            }
            else if (part < _parts.Count && _parts[part]!(name[position]))
            {
                part++;
                position++;
            }
            else if (run >= 0)
            {
                part = run + 1;
                position = ++runEnd;
            }
            else
            {
                return false;
            }
        }

        return _parts.Skip(part).All(static rest => rest is null);
    }
}
