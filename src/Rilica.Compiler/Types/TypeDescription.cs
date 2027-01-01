namespace Rilica.Compiler.Types;

/// <summary>
/// What the headers of a C library say of its functions and types, as facts of C: names, types, sizes and offsets. The compiler
/// gives the exports of a program their types by it (<see cref="CompilerOptions.Types"/>), and knows of C no more than this.
/// </summary>
/// <remarks>The order of the entries is that of the declarations. The same description is always written as the same bytes.</remarks>
public sealed partial record TypeDescription
{
    /// <summary>The version of the format that is read and written.</summary>
    public const int Schema = 1;

    /// <summary>What a message calls the description: the name of its file, or of the headers it was read from.</summary>
    public string Name { get; init; } = "the type description";

    /// <summary>The triple of the target that the types are for.</summary>
    public required string Target { get; init; }

    public required DescribedAbi Abi { get; init; }

    /// <summary>How the description was made, for whoever makes it again, or null. It has no effect on an assembly, and <see cref="Read"/> leaves it out.</summary>
    public DescribedSource? Source { get; init; }

    /// <summary>The functions by the names of their symbols.</summary>
    public IReadOnlyDictionary<string, DescribedFunction> Functions { get; init; } = new Dictionary<string, DescribedFunction>();

    /// <summary>The types of the variables by the names of their symbols.</summary>
    public IReadOnlyDictionary<string, CType> Variables { get; init; } = new Dictionary<string, CType>();

    /// <summary>The structures, unions, enumerations, and types of functions by their names, which are also those they have in C#.</summary>
    public IReadOnlyDictionary<string, DescribedType> Types { get; init; } = new Dictionary<string, DescribedType>();

    public IReadOnlyDictionary<string, DescribedConstant> Constants { get; init; } = new Dictionary<string, DescribedConstant>();

    /// <summary>The functions whose types cannot be described, each with the reason.</summary>
    public IReadOnlyDictionary<string, string> Skipped { get; init; } = new Dictionary<string, string>();
}

/// <summary>What the C compiler said of the target.</summary>
/// <param name="Pointer">The size of a pointer in bytes.</param>
/// <param name="Long">The size of a <c>long</c> in bytes.</param>
/// <param name="CharIsSigned">Whether a plain <c>char</c> has a sign.</param>
public sealed record DescribedAbi(int Pointer, int Long, bool CharIsSigned);

/// <summary>What a description was made from.</summary>
/// <param name="Headers">The headers as they were given.</param>
/// <param name="Flags">The options of the C compiler that were given with them.</param>
/// <param name="Clang">The version of the C compiler.</param>
/// <param name="Files">The files of the library that were read, by paths that say nothing of where they were.</param>
public sealed record DescribedSource(
    IReadOnlyList<string> Headers, IReadOnlyList<string> Flags, string? Clang, IReadOnlyList<DescribedSourceFile> Files)
{
    /// <summary>The library whose link has written the file, and writes it again, or null for a file that is somebody's own.</summary>
    public string? Library { get; init; }
}

/// <param name="Hash">The SHA-256 of the content, or null for a file that is not there: <c>#line</c> can name any.</param>
public sealed record DescribedSourceFile(string Path, string? Hash);

/// <summary>A function as its prototype declares it.</summary>
/// <param name="IsVariadic">Whether it takes further arguments, which <paramref name="Parameters"/> does not have.</param>
public sealed record DescribedFunction(CType Returns, IReadOnlyList<DescribedParameter> Parameters, bool IsVariadic = false);

/// <param name="Declared">The type as the header has it (<c>const Bytef *</c>), for messages.</param>
public sealed record DescribedParameter(string Name, CType Type, string? Declared = null);

public abstract record DescribedType
{
    /// <summary>The name after <c>struct</c>, <c>union</c> or <c>enum</c>, if it has one.</summary>
    public string? Tag { get; init; }

    /// <summary>The first typedef that names the type itself, if there is one.</summary>
    public string? Typedef { get; init; }
}

/// <summary>A structure or a union with its layout.</summary>
/// <param name="Omitted">The fields that cannot be described, each with the reason. The size and the other offsets are right without them.</param>
public sealed record DescribedRecord(
    bool IsUnion, long Size, long Align, IReadOnlyList<DescribedField> Fields, IReadOnlyDictionary<string, string> Omitted) : DescribedType;

public sealed record DescribedField(string Name, long Offset, CType Type);

/// <param name="Type">The integer that a value of the type is.</param>
/// <param name="Members">The enumerators with their values.</param>
public sealed record DescribedEnum(BasicType Type, IReadOnlyDictionary<string, Int128> Members) : DescribedType;

/// <summary>A type that the headers name and do not define.</summary>
public sealed record DescribedOpaque : DescribedType;

/// <summary>
/// A type of functions, of which there are only pointers. Its name is that of a typedef of the type itself or of a pointer to it: C has both
/// (<c>typedef int compare(void)</c>, <c>typedef int (*compare)(void)</c>), and one never has the name of the other.
/// </summary>
/// <param name="Returns">The result, or null where the type cannot be described.</param>
/// <param name="Parameters">The types of the parameters, which have no names here.</param>
/// <param name="IsVariadic">Whether it takes further arguments, which <paramref name="Parameters"/> does not have.</param>
public sealed record DescribedFunctionType(CType? Returns, IReadOnlyList<CType> Parameters, bool IsVariadic = false) : DescribedType
{
    /// <summary>Why the type cannot be described, or null. There are pointers to it all the same.</summary>
    public string? Problem { get; init; }
}

/// <summary>A constant.</summary>
/// <param name="Value">An <see cref="int"/>, <see cref="uint"/>, <see cref="long"/>, <see cref="ulong"/>, <see cref="double"/> or <see cref="string"/>.</param>
public sealed record DescribedConstant(object Value);
