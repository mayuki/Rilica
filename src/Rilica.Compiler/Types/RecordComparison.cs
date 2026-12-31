using System.Text;
using Rilica.IR;

namespace Rilica.Compiler.Types;

/// <summary>
/// Compares the structures and unions of a description with those that the debug information of a program has. The IR itself has nothing
/// of them: a function gets a pointer.
/// </summary>
internal static class RecordComparison
{
    private const int NamesTold = 3;

    /// <summary>What makes a type another than every one that the program has under its names, or null if one of these is the same.</summary>
    /// <param name="layouts">
    /// The types that the files of the program have under the names, at least one. Each file can have another, which is its own.
    /// </param>
    /// <param name="description">What a message calls the description.</param>
    public static string? DifferenceOf(DescribedRecord record, IReadOnlyList<RecordLayout> layouts, string description)
    {
        var offsets = record.Fields.ToDictionary(static field => field.Name, static field => field.Offset, StringComparer.Ordinal);
        if (layouts.Any(layout => layout.Size == record.Size && Comparable(layout).ToHashSet().SetEquals(record.Fields.Select(static field => new RecordMember(field.Name, field.Offset)))))
        {
            return null;
        }

        var closest = layouts.MaxBy(layout => (Comparable(layout).Count(member => offsets.TryGetValue(member.Name, out long offset) && offset == member.Offset), layout.Size == record.Size))!;
        var members = Comparable(closest).ToList();
        var text = new StringBuilder();
        if (closest.Size != record.Size)
        {
            text.Append($"\n  its size is {record.Size} in {description}, and {closest.Size} in the program");
        }

        if (members.FirstOrDefault(member => offsets.TryGetValue(member.Name, out long offset) && offset != member.Offset) is { Name: not null } moved)
        {
            text.Append($"\n  '{moved.Name}' is at {offsets[moved.Name]} in {description}, and at {moved.Offset} in the program");
        }

        var names = members.Select(static member => member.Name).ToHashSet(StringComparer.Ordinal);
        AppendNames(description, offsets.Keys.Where(name => !names.Contains(name)));
        AppendNames("the program", names.Where(name => !offsets.ContainsKey(name)));
        return text.ToString();

        // (what has no type of C# is not among the fields)
        IEnumerable<RecordMember> Comparable(RecordLayout layout) => layout.Members.Where(member => !record.Omitted.ContainsKey(member.Name));

        void AppendNames(string whose, IEnumerable<string> only)
        {
            var all = only.ToList();
            if (all.Count > 0)
            {
                string more = all.Count > NamesTold ? $" and {all.Count - NamesTold} more" : "";
                text.Append($"\n  only {whose} has {string.Join(", ", all.Take(NamesTold).Select(static name => $"'{name}'"))}{more}");
            }
        }
    }
}
