namespace Rilica.IR;

/// <summary>The kind of an <see cref="IRType"/>.</summary>
public enum TypeKind
{
    Void,
    Integer,
    Float,
    Pointer,
    Array,
    Struct,
    Vector,
    Function,
    Label,
    Metadata,
    Token,
    Unsupported,
}

/// <summary>
/// A type of the IR. A type carries its layout (size, store size, ABI alignment) as the module's data layout gives it,
/// so that nothing after the reader has to know the data layout.
/// </summary>
public abstract class IRType
{
    public abstract TypeKind Kind { get; }

    /// <summary>The size of an allocation of the type in bytes, padding to its alignment included.</summary>
    public long Size { get; init; }

    /// <summary>The number of bytes a store of the type writes.</summary>
    public long StoreSize { get; init; }

    /// <summary>The ABI alignment in bytes.</summary>
    public int Align { get; init; } = 1;

    public bool IsVoid => Kind == TypeKind.Void;
    public bool IsInteger => Kind == TypeKind.Integer;
    public bool IsPointer => Kind == TypeKind.Pointer;
    public bool IsFloat => Kind == TypeKind.Float;
    public bool IsAggregate => Kind is TypeKind.Struct or TypeKind.Array;

    /// <summary>The width in bits of an integer or of a pointer taken as an integer; 0 for other types.</summary>
    public int IntegerBits => this switch
    {
        IntType i => i.Bits,
        PointerType p => p.Bits,
        _ => 0,
    };
}

public sealed class VoidType : IRType
{
    public override TypeKind Kind => TypeKind.Void;
    public override string ToString() => "void";
}

public sealed class LabelType : IRType
{
    public override TypeKind Kind => TypeKind.Label;
    public override string ToString() => "label";
}

public sealed class MetadataType : IRType
{
    public override TypeKind Kind => TypeKind.Metadata;
    public override string ToString() => "metadata";
}

public sealed class TokenType : IRType
{
    public override TypeKind Kind => TypeKind.Token;
    public override string ToString() => "token";
}

/// <summary>An integer of any width (i1, i8, i24, i64, i128, ...).</summary>
public sealed class IntType : IRType
{
    public override TypeKind Kind => TypeKind.Integer;
    public required int Bits { get; init; }
    public override string ToString() => $"i{Bits}";
}

/// <summary>
/// A binary floating point number of IEEE 754: half (16 bits), float (32 bits), double (64 bits) or fp128 (128 bits).
/// </summary>
public sealed class FloatType : IRType
{
    public override TypeKind Kind => TypeKind.Float;
    public required int Bits { get; init; }
    public override string ToString() => Bits switch { 16 => "half", 32 => "float", 64 => "double", _ => $"fp{Bits}" };
}

/// <summary>An opaque pointer. Its width is that of the address space in the data layout.</summary>
public sealed class PointerType : IRType
{
    public override TypeKind Kind => TypeKind.Pointer;
    public int AddressSpace { get; init; }
    public required int Bits { get; init; }
    public override string ToString() => AddressSpace == 0 ? "ptr" : $"ptr addrspace({AddressSpace})";
}

public sealed class ArrayType : IRType
{
    public override TypeKind Kind => TypeKind.Array;
    public required IRType Element { get; init; }
    public required long Count { get; init; }
    public override string ToString() => $"[{Count} x {Element}]";
}

public sealed class StructType : IRType
{
    public override TypeKind Kind => TypeKind.Struct;
    public required IRType[] Elements { get; init; }

    /// <summary>The offset of each element in bytes.</summary>
    public required long[] Offsets { get; init; }

    public bool IsPacked { get; init; }
    public string? Name { get; init; }

    public override string ToString() => Name is { Length: > 0 } ? $"%{Name}" : "{ " + string.Join(", ", (object[])Elements) + " }";
}

public sealed class VectorType : IRType
{
    public override TypeKind Kind => TypeKind.Vector;
    public required IRType Element { get; init; }
    public required int Count { get; init; }
    public override string ToString() => $"<{Count} x {Element}>";
}

public sealed class FunctionType : IRType
{
    public override TypeKind Kind => TypeKind.Function;
    public required IRType Return { get; init; }
    public required IRType[] Params { get; init; }
    public bool IsVarArg { get; init; }

    public override string ToString() =>
        $"{Return} ({string.Join(", ", (object[])Params)}{(IsVarArg ? (Params.Length > 0 ? ", ..." : "...") : "")})";
}

/// <summary>A type the toolkit does not compile (x86_fp80, scalable vectors, target extension types...).</summary>
public sealed class UnsupportedType : IRType
{
    public override TypeKind Kind => TypeKind.Unsupported;
    public required string Description { get; init; }

    /// <summary>Whether it is or has a vector whose length is the processor's (<c>&lt;vscale x 4 x i32&gt;</c>), so that it has no size either.</summary>
    public bool IsScalable { get; init; }

    public override string ToString() => Description;
}
