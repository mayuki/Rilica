using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Rilica.Compiler.Merging;

/// <summary>
/// Copies signatures of metadata (ECMA-335, II.23.2) with other tokens for the types in them: a type is named by its row
/// in the tables of the assembly that the signature is in, and has another row in another assembly.
/// </summary>
internal ref struct SignatureTokens
{
    private readonly Func<EntityHandle, EntityHandle> _map;
    private readonly BlobBuilder _output;
    private BlobReader _reader;

    private SignatureTokens(BlobReader reader, Func<EntityHandle, EntityHandle> map) => (_reader, _map, _output) = (reader, map, new BlobBuilder());

    /// <summary>The signature of a method, a field, a property, the locals of a method or the arguments of a generic method.</summary>
    public static byte[] Copy(BlobReader signature, Func<EntityHandle, EntityHandle> map)
    {
        var copy = new SignatureTokens(signature, map);
        copy.CopySignature();
        return copy.End();
    }

    /// <summary>The signature of a type specification, which is a type and nothing before it.</summary>
    public static byte[] CopyType(BlobReader signature, Func<EntityHandle, EntityHandle> map)
    {
        var copy = new SignatureTokens(signature, map);
        copy.CopyType();
        return copy.End();
    }

    private readonly byte[] End() => _reader.RemainingBytes == 0 ? _output.ToArray() : throw new BadImageFormatException("a signature is longer than what it says");

    private void CopySignature()
    {
        var header = _reader.ReadSignatureHeader();
        _output.WriteByte(header.RawValue);
        switch (header.Kind)
        {
            case SignatureKind.Field:
                CopyType();
                break;
            case SignatureKind.LocalVariables or SignatureKind.MethodSpecification:
                CopyTypes(CopyNumber());
                break;
            case SignatureKind.Method or SignatureKind.Property:
                if (header.IsGeneric)
                {
                    CopyNumber();
                }

                // What it returns, and its parameters
                CopyTypes(CopyNumber() + 1);
                break;
            default:
                throw new BadImageFormatException($"a signature of the kind {header.RawValue:x2} is not known");
        }
    }

    private void CopyTypes(int count)
    {
        for (int i = 0; i < count; i++)
        {
            CopyType();
        }
    }

    private void CopyType()
    {
        while (true)
        {
            byte code = _reader.ReadByte();
            _output.WriteByte(code);
            switch ((SignatureTypeCode)code)
            {
                // What says something of the type that follows
                case SignatureTypeCode.Pointer or SignatureTypeCode.ByReference or SignatureTypeCode.SZArray or SignatureTypeCode.Pinned or SignatureTypeCode.Sentinel:
                    continue;
                case SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier:
                    CopyToken();
                    continue;

                case (SignatureTypeCode)SignatureTypeKind.Class or (SignatureTypeCode)SignatureTypeKind.ValueType:
                    CopyToken();
                    return;
                case SignatureTypeCode.GenericTypeParameter or SignatureTypeCode.GenericMethodParameter:
                    CopyNumber();
                    return;
                case SignatureTypeCode.GenericTypeInstance:
                    _output.WriteByte(_reader.ReadByte());
                    CopyToken();
                    CopyTypes(CopyNumber());
                    return;
                case SignatureTypeCode.FunctionPointer:
                    CopySignature();
                    return;
                case SignatureTypeCode.Array:
                    CopyType();
                    CopyNumber();
                    for (int sizes = CopyNumber(); sizes > 0; sizes--)
                    {
                        CopyNumber();
                    }

                    for (int bounds = CopyNumber(); bounds > 0; bounds--)
                    {
                        _output.WriteCompressedSignedInteger(_reader.ReadCompressedSignedInteger());
                    }

                    return;

                case <= SignatureTypeCode.String or SignatureTypeCode.TypedReference or SignatureTypeCode.IntPtr or SignatureTypeCode.UIntPtr or SignatureTypeCode.Object:
                    return;
                default:
                    throw new BadImageFormatException($"a type of the kind {code:x2} is not known in a signature");
            }
        }
    }

    private void CopyToken() => _output.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(_map(_reader.ReadTypeHandle())));

    private int CopyNumber()
    {
        int number = _reader.ReadCompressedInteger();
        _output.WriteCompressedInteger(number);
        return number;
    }
}
