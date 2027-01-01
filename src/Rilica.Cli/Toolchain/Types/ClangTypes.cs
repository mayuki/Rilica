namespace Rilica.Cli.Toolchain.Types;

/// <summary>The declarations of one run of clang. The numbers of the nodes are another run's no more, but names and order are the same.</summary>
internal sealed class ClangDeclarations
{
    /// <summary>A structure, a union, or an enumeration, wherever it is declared.</summary>
    /// <param name="Order">Its place among all of them.</param>
    /// <param name="Definition">The declaration that has its fields or enumerators, or null.</param>
    public sealed record Declared(int Order, AstNode First, AstNode? Definition);

    /// <summary>What a typedef calls a type that has no name: itself, or a pointer to it or an array of it, which <paramref name="Depth"/> of them lead to.</summary>
    public sealed record NamedBy(string Typedef, int Depth);

    public ClangDeclarations(IReadOnlyList<AstNode> nodes)
    {
        Nodes = nodes;
        foreach (var node in nodes)
        {
            Add(node);
            if (node is { Kind: "TypedefDecl", IsImplicit: false, Name: { } name } && !Probe.IsQuestion(name))
            {
                AddTypedef(name, node);
            }
        }
    }

    public IReadOnlyList<AstNode> Nodes { get; }

    /// <summary>Those that have a name after <c>struct</c>, <c>union</c> or <c>enum</c>, which is one name for one type.</summary>
    public OrderedDictionary<string, Declared> Tagged { get; } = new(StringComparer.Ordinal);

    /// <summary>Those that have none, by the numbers of their nodes.</summary>
    public OrderedDictionary<ulong, Declared> Unnamed { get; } = [];

    /// <summary>The first typedef of each type with a tag.</summary>
    public Dictionary<string, string> TypedefsOfTags { get; } = new(StringComparer.Ordinal);

    /// <summary>The first typedef that leads to each type without one.</summary>
    public Dictionary<ulong, NamedBy> TypedefsOfUnnamed { get; } = [];

    private void Add(AstNode node)
    {
        if (node.Kind is not ("RecordDecl" or "EnumDecl") || node.IsImplicit)
        {
            return;
        }

        bool isDefinition = node.IsDefinition || node.Inner.Any(static inner => inner.Kind == "EnumConstantDecl");
        int order = Tagged.Count + Unnamed.Count;
        if (string.IsNullOrEmpty(node.Name))
        {
            Unnamed[node.Id] = new Declared(order, node, node);
        }
        else if (!Tagged.TryGetValue(node.Name, out var declared))
        {
            Tagged[node.Name] = new Declared(order, node, isDefinition ? node : null);
        }
        else if (isDefinition)
        {
            Tagged[node.Name] = declared with { Definition = node };
        }

        // (a type that is declared in another is one of the whole file in C)
        foreach (var inner in node.Inner)
        {
            Add(inner);
        }
    }

    private void AddTypedef(string name, AstNode node)
    {
        // (const struct s is no name of the type itself, if there is one)
        var type = node.InnerTypes.LastOrDefault();
        int depth = 0;
        while (type is not null && ClangTypes.Strip(type, out bool isQualified) is { } stripped)
        {
            switch (stripped)
            {
                case { Kind: "RecordType" or "EnumType", Declaration: { Name: "" } declaration }:
                    // (what names the type itself is before what names a pointer to it, wherever it is)
                    if (!TypedefsOfUnnamed.TryGetValue(declaration.Id, out var other) || (other.Depth > 0 && depth == 0))
                    {
                        TypedefsOfUnnamed[declaration.Id] = new NamedBy(name, depth);
                    }

                    return;
                case { Kind: "RecordType" or "EnumType", Declaration: { } declaration } when depth == 0 && !isQualified:
                    TypedefsOfTags.TryAdd(declaration.Name, name);
                    return;
                case { Kind: "PointerType" or "ConstantArrayType" or "IncompleteArrayType" }:
                    type = stripped.InnerTypes.LastOrDefault();
                    depth++;
                    break;
                default:
                    return;
            }
        }
    }

    /// <summary>The fields of a structure or a union, among which are those of members without a name, as in C.</summary>
    public static List<(string Name, bool IsBitField)> FieldsOf(AstNode record)
    {
        var fields = new List<(string, bool)>();
        var bitFields = new HashSet<string>(StringComparer.Ordinal);
        AstNode? last = null;
        foreach (var node in record.Inner)
        {
            switch (node)
            {
                case { Kind: "RecordDecl" }:
                    last = node;
                    break;
                case { Kind: "FieldDecl", Name: { Length: > 0 } name }:
                    fields.Add((name, node.IsBitField));
                    break;
                case { Kind: "FieldDecl", IsImplicit: true } when last is not null:
                    bitFields.UnionWith(FieldsOf(last).Where(static field => field.IsBitField).Select(static field => field.Name));
                    break;
                case { Kind: "IndirectFieldDecl", Name: { Length: > 0 } name }:
                    fields.Add((name, bitFields.Contains(name)));
                    break;
            }
        }

        return fields;
    }
}

/// <summary>What clang's types are under the names that a program gives them.</summary>
internal static class ClangTypes
{
    /// <summary>
    /// The type that a name, a qualifier or an attribute stands for, or null for one that this clang does not describe. What is not known is
    /// taken for such a name if there is a type in it: later versions of clang add some (<c>PredefinedSugarType</c> in 22) and
    /// take others away (<c>ElaboratedType</c>).
    /// </summary>
    /// <param name="isQualified">Whether it was <c>const</c> or the like.</param>
    public static AstNode? Strip(AstNode type, out bool isQualified)
    {
        isQualified = false;
        while (!IsTypeItself(type.Kind))
        {
            isQualified |= type.Qualifiers is not null;
            if (type.InnerTypes.LastOrDefault() is not { } inner)
            {
                return null;
            }

            type = inner;
        }

        return type;
    }

    public static AstNode? Strip(AstNode type) => Strip(type, out _);

    /// <summary>The function that a type is or points to, or null. Its name is that of the last typedef on the way to it, if there is one.</summary>
    public static (AstNode Function, string? Typedef)? FunctionOf(AstNode type)
    {
        string? typedef = null;
        for (bool isPointer = false; ;)
        {
            switch (type)
            {
                case { Kind: "FunctionProtoType" or "FunctionNoProtoType" }:
                    return (type, typedef);
                case { Kind: "PointerType" } when !isPointer:
                    isPointer = true;
                    break;
                case { Kind: "TypedefType", Declaration.Name: { Length: > 0 } name }:
                    typedef = name;
                    break;
                default:
                    if (IsTypeItself(type.Kind))
                    {
                        return null;
                    }

                    break;
            }

            if (type.InnerTypes.LastOrDefault() is not { } inner)
            {
                return null;
            }

            type = inner;
        }
    }

    private static bool IsTypeItself(string kind) => kind is
        "BuiltinType" or "PointerType" or "RecordType" or "EnumType" or "ConstantArrayType" or "IncompleteArrayType" or "VariableArrayType" or
        "FunctionProtoType" or "FunctionNoProtoType" or "VectorType" or "ExtVectorType" or "ComplexType" or "BitIntType" or "BlockPointerType" or

        // (a value that is atomic is passed and laid out in a way of its own)
        "AtomicType" or

        // (what a parameter that is an array or a function is taken as: the first type in it is what the header has)
        "DecayedType" or "AdjustedType";
}
