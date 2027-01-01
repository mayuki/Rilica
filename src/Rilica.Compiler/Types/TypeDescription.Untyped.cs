namespace Rilica.Compiler.Types;

public sealed partial record TypeDescription
{
    /// <summary>
    /// The description in which structures and unions are types without fields and without a size, as those that a header only names. What
    /// has one itself, and not a pointer to it, goes with it: the functions that take or return one, and the fields of other structures. Of a
    /// type of functions, the type stays, of which nothing else is known then.
    /// </summary>
    internal TypeDescription WithoutFieldsOf(IReadOnlySet<string> names)
    {
        var hidden = Types.Where(type => type.Value is DescribedRecord && names.Contains(type.Key)).Select(static type => type.Key).ToHashSet(StringComparer.Ordinal);
        if (hidden.Count == 0)
        {
            return this;
        }

        var types = new OrderedDictionary<string, DescribedType>(StringComparer.Ordinal);
        foreach (var (name, type) in Types)
        {
            types.Add(name, type switch
            {
                DescribedRecord when hidden.Contains(name) => new DescribedOpaque { Tag = type.Tag, Typedef = type.Typedef },
                DescribedRecord record when record.Fields.Any(field => Hidden(field.Type) is not null) => record with
                {
                    Fields = [.. record.Fields.Where(field => Hidden(field.Type) is null)],
                    Omitted = record.Omitted
                        .Concat(record.Fields.Where(field => Hidden(field.Type) is not null).Select(field => KeyValuePair.Create(field.Name, $"it is of '{Hidden(field.Type)}', {Why}")))
                        .ToDictionary(StringComparer.Ordinal),
                },
                DescribedFunctionType { Returns: { } returns } function when function.Parameters.Prepend(returns).Select(Hidden).FirstOrDefault(static of => of is not null) is { } missing =>
                    new DescribedFunctionType(null, []) { Typedef = type.Typedef, Problem = ProblemOfUser(missing) },
                _ => type,
            });
        }

        var functions = new OrderedDictionary<string, DescribedFunction>(StringComparer.Ordinal);
        var skipped = new OrderedDictionary<string, string>(Skipped, StringComparer.Ordinal);
        foreach (var (name, function) in Functions)
        {
            if (function.Parameters.Select(static parameter => parameter.Type).Prepend(function.Returns).Select(Hidden).FirstOrDefault(static type => type is not null) is { } type)
            {
                skipped.Add(name, ProblemOfUser(type));
            }
            else
            {
                functions.Add(name, function);
            }
        }

        return this with { Types = types, Functions = functions, Skipped = skipped };

        static string ProblemOfUser(string type) => $"it takes or returns '{type}', {Why}";

        string? Hidden(CType type) => type switch
        {
            CType.Array { Element: var element } => Hidden(element),
            CType.Named { Name: var name } when hidden.Contains(name) => name,
            _ => null,
        };
    }

    private const string Why = "which has no fields, as was asked for";
}
