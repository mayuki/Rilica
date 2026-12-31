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
    /// <param name="types">The description, which has the sizes of the types of the fields.</param>
    public static string? DifferenceOf(DescribedRecord record, IReadOnlyList<RecordLayout> layouts, TypeDescription types)
    {
        var fields = record.Fields.ToDictionary(static field => field.Name, field => new RecordMember(field.Name, field.Offset, types.SizeOf(field.Type)), StringComparer.Ordinal);
        if (layouts.Any(layout => layout.IsUnion == record.IsUnion && layout.Size == record.Size && Comparable(layout).ToHashSet().SetEquals(fields.Values)))
        {
            return null;
        }

        var closest = layouts.MaxBy(layout => (layout.IsUnion == record.IsUnion, Comparable(layout).Count(member => fields.TryGetValue(member.Name, out var field) && field == member), layout.Size == record.Size))!;
        var members = Comparable(closest).ToList();
        var text = new StringBuilder();
        if (closest.IsUnion != record.IsUnion)
        {
            text.Append($"\n  it is a {(record.IsUnion ? "union" : "structure")} in {types.Name}, and a {(closest.IsUnion ? "union" : "structure")} in the program");
        }

        if (closest.Size != record.Size)
        {
            text.Append($"\n  its size is {record.Size} in {types.Name}, and {closest.Size} in the program");
        }

        if (members.FirstOrDefault(member => fields.TryGetValue(member.Name, out var field) && field.Offset != member.Offset) is { Name: not null } moved)
        {
            text.Append($"\n  '{moved.Name}' is at {fields[moved.Name].Offset} in {types.Name}, and at {moved.Offset} in the program");
        }

        if (members.FirstOrDefault(member => fields.TryGetValue(member.Name, out var field) && field.Size != member.Size) is { Name: not null } resized)
        {
            text.Append($"\n  the size of '{resized.Name}' is {fields[resized.Name].Size} in {types.Name}, and {resized.Size} in the program");
        }

        var names = members.Select(static member => member.Name).ToHashSet(StringComparer.Ordinal);
        AppendNames(types.Name, fields.Keys.Where(name => !names.Contains(name)));
        AppendNames("the program", names.Where(name => !fields.ContainsKey(name)));
        if (closest.Place is { } place)
        {
            // (it can be one that has nothing but the name in common with that of the header, whose own files have no debug information)
            text.Append($"\n  the program has it in {place}");
        }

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
