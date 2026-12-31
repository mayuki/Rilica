using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Rilica.Compiler.Emit;

/// <summary>A type as a signature of metadata names it.</summary>
internal sealed class SigType
{
    private readonly byte _code;
    private readonly EntityHandle _type;
    private readonly SigType? _element;
    private readonly SigType[]? _arguments;
    private readonly int _index;
    private readonly byte[]? _method;

    private readonly bool _isValueType;

    private SigType(
        byte code, EntityHandle type = default, SigType? element = null, SigType[]? arguments = null, int index = 0, bool isValueType = false, byte[]? method = null)
    {
        _code = code;
        _type = type;
        _element = element;
        _arguments = arguments;
        _index = index;
        _method = method;
        _isValueType = isValueType;
    }

    public static readonly SigType Void = new(0x01);
    public static readonly SigType Boolean = new(0x02);
    public static readonly SigType Int8 = new(0x04);
    public static readonly SigType UInt8 = new(0x05);
    public static readonly SigType Int16 = new(0x06);
    public static readonly SigType UInt16 = new(0x07);
    public static readonly SigType Int32 = new(0x08);
    public static readonly SigType UInt32 = new(0x09);
    public static readonly SigType Int64 = new(0x0A);
    public static readonly SigType UInt64 = new(0x0B);
    public static readonly SigType Single = new(0x0C);
    public static readonly SigType Double = new(0x0D);
    public static readonly SigType String = new(0x0E);
    public static readonly SigType NativeInt = new(0x18);
    public static readonly SigType Object = new(0x1C);

    public static SigType ValueType(EntityHandle type) => new(0x11, type);

    public static SigType Class(EntityHandle type) => new(0x12, type);

    public static SigType Pointer(SigType element) => new(0x0F, element: element);

    public static SigType ByRef(SigType element) => new(0x10, element: element);

    /// <summary>The address of a static method, by the method's signature (<c>delegate*&lt;void*, void&gt;</c>).</summary>
    public static SigType FunctionPointer(byte[] method) => new(0x1B, method: method);

    /// <summary>An array of one dimension that starts at 0 (<c>T[]</c>).</summary>
    public static SigType Array(SigType element) => new(0x1D, element: element);

    /// <summary>A class that is a generic type with its arguments (<c>Func&lt;long, int&gt;</c>).</summary>
    public static SigType Generic(EntityHandle definition, params SigType[] arguments) => new(0x15, definition, arguments: arguments);

    /// <summary>A value type that is a generic type with its arguments (<c>Span&lt;byte&gt;</c>).</summary>
    public static SigType GenericValueType(EntityHandle definition, params SigType[] arguments) =>
        new(0x15, definition, arguments: arguments, isValueType: true);

    /// <summary>The n-th type parameter of the generic type a member belongs to, in the member's own signature.</summary>
    public static SigType TypeParameter(int index) => new(0x13, index: index);

    /// <summary>The n-th type parameter of a generic method, in the method's own signature.</summary>
    public static SigType MethodParameter(int index) => new(0x1E, index: index);

    /// <summary>Whether it is a generic value type with its arguments, as vectors are.</summary>
    public bool IsGenericValueType => _isValueType && _arguments is not null;

    public void Write(List<byte> signature)
    {
        signature.Add(_code);
        if (_code is 0x11 or 0x12)
        {
            Signature.WriteCompressed(signature, CodedIndex.TypeDefOrRefOrSpec(_type));
        }
        else if (_code == 0x15)
        {
            signature.Add((byte)(_isValueType ? 0x11 : 0x12));
            Signature.WriteCompressed(signature, CodedIndex.TypeDefOrRefOrSpec(_type));
            Signature.WriteCompressed(signature, _arguments!.Length);
            foreach (var argument in _arguments)
            {
                argument.Write(signature);
            }
        }
        else if (_code is 0x13 or 0x1E)
        {
            Signature.WriteCompressed(signature, _index);
        }
        else if (_method is not null)
        {
            signature.AddRange(_method);
        }
        else if (_element is not null)
        {
            _element.Write(signature);
        }
    }
}

/// <summary>Writes the signatures of methods, fields and local variables (ECMA-335, II.23.2).</summary>
internal static class Signature
{
    /// <summary>The signature of a static method, or of an instance method when <paramref name="hasThis"/>.</summary>
    /// <param name="typeParameters">The number of type parameters of a generic method.</param>
    public static byte[] Method(SigType returns, IReadOnlyList<SigType> parameters, bool hasThis = false, int typeParameters = 0)
    {
        var signature = new List<byte>(parameters.Count + 4) { (byte)((hasThis ? 0x20 : 0x00) | (typeParameters > 0 ? 0x10 : 0x00)) };
        if (typeParameters > 0)
        {
            WriteCompressed(signature, typeParameters);
        }

        WriteCompressed(signature, parameters.Count);
        returns.Write(signature);
        foreach (var parameter in parameters)
        {
            parameter.Write(signature);
        }

        return [.. signature];
    }

    /// <summary>The types a generic method is called with (a method specification).</summary>
    public static byte[] MethodArguments(IReadOnlyList<SigType> arguments)
    {
        var signature = new List<byte>(arguments.Count + 2) { 0x0A };
        WriteCompressed(signature, arguments.Count);
        foreach (var argument in arguments)
        {
            argument.Write(signature);
        }

        return [.. signature];
    }

    /// <summary>The signature of a type specification: a type that only a signature can name.</summary>
    public static byte[] Type(SigType type)
    {
        var signature = new List<byte>(8);
        type.Write(signature);
        return [.. signature];
    }

    /// <summary>The signature of a static property that takes no index.</summary>
    public static byte[] Property(SigType type)
    {
        var signature = new List<byte>(4) { 0x08, 0x00 };
        type.Write(signature);
        return [.. signature];
    }

    public static byte[] Field(SigType type)
    {
        var signature = new List<byte>(4) { 0x06 };
        type.Write(signature);
        return [.. signature];
    }

    public static byte[] Locals(IReadOnlyList<SigType> types)
    {
        var signature = new List<byte>(types.Count + 4) { 0x07 };
        WriteCompressed(signature, types.Count);
        foreach (var type in types)
        {
            type.Write(signature);
        }

        return [.. signature];
    }

    public static void WriteCompressed(List<byte> signature, int value)
    {
        if (value < 0x80)
        {
            signature.Add((byte)value);
        }
        else if (value < 0x4000)
        {
            signature.Add((byte)(0x80 | (value >> 8)));
            signature.Add((byte)value);
        }
        else
        {
            signature.Add((byte)(0xC0 | (value >> 24)));
            signature.Add((byte)(value >> 16));
            signature.Add((byte)(value >> 8));
            signature.Add((byte)value);
        }
    }
}
