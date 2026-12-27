using System.Numerics;

namespace Rilica.AArch64;

/// <summary>
/// The table of the encodings and what is looked up in it. The data is written by <c>eng/aarch64/encodings.sh</c>
/// (<c>A64Encodings.g.cs</c>).
/// </summary>
internal static partial class A64Table
{
    private const int ColumnValue = 0, ColumnMask = 1, ColumnExclusions = 2, ColumnLayout = 3, ColumnRequirement = 4, Columns = 5;

    /// <summary>The bits by which encodings are kept apart before each is compared: the highest, where most of them differ.</summary>
    private const int KeyBits = 11, KeyShift = 32 - KeyBits;

    /// <summary>
    /// The encodings that words with a key can have, those with more fixed bits first: a hint that has a name is the
    /// instruction <c>hint</c> as well. They are found when the first word with that key comes. (Two threads may both
    /// find them, and find the same.)
    /// </summary>
    private static readonly A64Encoding[]?[] s_candidates = new A64Encoding[1 << KeyBits][];

    /// <summary>The number of encodings, <see cref="A64Encoding.None"/> not counted.</summary>
    public static int Count => Rows.Length / Columns;

    /// <summary>The encoding of a word, or <see cref="A64Encoding.None"/>.</summary>
    public static A64Encoding Find(uint word)
    {
        uint key = word >> KeyShift;
        foreach (var encoding in s_candidates[key] ??= FindCandidates(key))
        {
            if (IsOf(encoding, word))
            {
                return encoding;
            }
        }

        return A64Encoding.None;
    }

    public static string MnemonicOf(A64Encoding encoding)
    {
        // Arm's names begin with it
        string name = encoding.ToString();
        int end = name.IndexOf('_');
        return end < 0 ? "" : name[..end].ToLowerInvariant();
    }

    /// <summary>The group of an encoding, whose instructions have the same fields.</summary>
    public static A64Group GroupOf(A64Encoding encoding)
    {
        int found = FirstOfGroups.BinarySearch((ushort)encoding);
        return (A64Group)(found >= 0 ? found + 1 : ~found);
    }

    public static A64Requirement RequirementOf(A64Encoding encoding, uint word)
    {
        if (encoding == A64Encoding.None)
        {
            return A64Requirement.None;
        }

        foreach (var (some, mask, value, requirement) in RequirementsOfSome)
        {
            if (some == encoding && (word & mask) == value)
            {
                return Requirements[requirement];
            }
        }

        return Requirements[Column(encoding, ColumnRequirement)];
    }

    /// <summary>Where a field is in an encoding that has it.</summary>
    public static (int Start, int Width) PlaceOf(A64Encoding encoding, A64Field field)
    {
        if (encoding != A64Encoding.None)
        {
            foreach (var (name, start, width) in Layouts[Column(encoding, ColumnLayout)])
            {
                if (name == field)
                {
                    return (start, width);
                }
            }
        }

        throw new InvalidOperationException($"{encoding} has no field {field}");
    }

    /// <summary>Whether an encoding has a field, rather than bits that are the same in all of its words.</summary>
    internal static bool HasField(A64Encoding encoding, A64Field field)
    {
        foreach (var (name, _, _) in Layouts[Column(encoding, ColumnLayout)])
        {
            if (name == field)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The bits that are the same in every word of an encoding: which they are, and what they are.</summary>
    internal static (uint Mask, uint Value) FixedBitsOf(A64Encoding encoding) =>
        (Column(encoding, ColumnMask), Column(encoding, ColumnValue));

    private static uint Column(A64Encoding encoding, int column) => Rows[((int)encoding - 1) * Columns + column];

    private static bool IsOf(A64Encoding encoding, uint word)
    {
        if ((word & Column(encoding, ColumnMask)) != Column(encoding, ColumnValue))
        {
            return false;
        }

        foreach (var (mask, value) in Exclusions[Column(encoding, ColumnExclusions)])
        {
            if ((word & mask) == value)
            {
                return false;
            }
        }

        return true;
    }

    private static A64Encoding[] FindCandidates(uint key)
    {
        var candidates = new List<A64Encoding>();
        for (int i = 1; i <= Count; i++)
        {
            var (mask, value) = FixedBitsOf((A64Encoding)i);
            if (((value ^ (key << KeyShift)) & mask) >> KeyShift == 0)
            {
                candidates.Add((A64Encoding)i);
            }
        }

        // (OrderBy keeps those that are equal in their order)
        return [.. candidates.OrderByDescending(static encoding => BitOperations.PopCount(FixedBitsOf(encoding).Mask))];
    }
}
