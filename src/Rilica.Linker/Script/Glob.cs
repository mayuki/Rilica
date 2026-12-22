namespace Rilica.Linker.Script;

/// <summary>
/// Matches a name against a pattern of a linker script: <c>*</c>, <c>?</c> and character classes with ranges
/// (<c>.data.[0-9a-zA-Z_]*</c>), a class negated by a leading <c>!</c> or <c>^</c>.
/// </summary>
public static class Glob
{
    public static bool IsMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> name)
    {
        // Iterative matching with one point to come back to: the last star
        int p = 0, n = 0;
        int starPattern = -1, starName = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                starPattern = ++p;
                starName = n;
                continue;
            }

            if (p < pattern.Length && MatchOne(pattern, ref p, name[n]))
            {
                n++;
                continue;
            }

            if (starPattern < 0)
            {
                return false;
            }

            // Let the star take one more character
            p = starPattern;
            n = ++starName;
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    /// <summary>Matches one character at <paramref name="p"/> and moves past what matched it.</summary>
    private static bool MatchOne(ReadOnlySpan<char> pattern, ref int p, char c)
    {
        char first = pattern[p];
        if (first == '?')
        {
            p++;
            return true;
        }

        if (first == '\\' && p + 1 < pattern.Length)
        {
            if (pattern[p + 1] != c)
            {
                return false;
            }

            p += 2;
            return true;
        }

        if (first != '[')
        {
            if (first != c)
            {
                return false;
            }

            p++;
            return true;
        }

        int close = pattern[(p + 1)..].IndexOf(']');
        if (close < 0)
        {
            // An opening bracket alone is a character like any other
            if (c != '[')
            {
                return false;
            }

            p++;
            return true;
        }

        ReadOnlySpan<char> set = pattern.Slice(p + 1, close);
        bool negated = set.Length > 0 && set[0] is '!' or '^';
        if (negated)
        {
            set = set[1..];
        }

        bool found = false;
        for (int i = 0; i < set.Length; i++)
        {
            if (i + 2 < set.Length && set[i + 1] == '-')
            {
                found |= c >= set[i] && c <= set[i + 2];
                i += 2;
            }
            else
            {
                found |= c == set[i];
            }
        }

        if (found == negated)
        {
            return false;
        }

        p += close + 2;
        return true;
    }
}
