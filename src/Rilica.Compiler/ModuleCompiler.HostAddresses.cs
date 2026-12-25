using System.Buffers.Binary;
using System.Reflection;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

// What the assembly of a program has around its functions where the program's pointers are addresses of the host.
internal sealed partial class ModuleCompiler
{
    // ---- Exports ----

    /// <summary>
    /// The signature of an export: its pointers are pointers, so that a caller passes one of its own as it is. The
    /// methods of the program itself have numbers of 64 bits, which the code computes with.
    /// </summary>
    private byte[] PointerSignature(FunctionType type)
    {
        var signature = Lower(type);
        var parameters = new List<SigType>(signature.Parameters.Length + 1);
        for (int i = 0; i < signature.Parameters.Length; i++)
        {
            parameters.Add(IsPointerParameter(type, i) ? s_pointer : Sig(signature.Parameters[i]));
        }

        if (HasStateArgument)
        {
            parameters.Add(StateSig);
        }

        return Signature.Method(ReturnsPointer(type) ? s_pointer : Sig(signature.Return), parameters);
    }

    private static readonly SigType s_pointer = SigType.Pointer(SigType.Void);

    /// <summary>Whether an argument of an export is a pointer (the address of a variadic function's further arguments is one).</summary>
    private bool IsPointerParameter(FunctionType type, int index)
    {
        var lowered = Lowered(type);
        return index < lowered.Params.Length ? lowered.Params[index] is PointerType : index == lowered.Params.Length && lowered.IsVarArg;
    }

    private bool ReturnsPointer(FunctionType type) => Lowered(type).Return is PointerType;

    /// <summary>
    /// An address that is made known to the host is one of the host only once the program's data has its place, so it
    /// is no constant and is asked for: of the state, where that is an object, as every export is.
    /// </summary>
    private MethodDef DefineAddressExport(AddressExport export)
    {
        var method = new MethodDef
        {
            Name = export.Name,
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = Signature.Method(s_pointer, HasStateArgument ? [StateSig] : []),
        };
        _addressExports.Add((export, method));
        return method;
    }

    private readonly List<(AddressExport Export, MethodDef Method)> _addressExports = [];

    private void EmitAddressExports()
    {
        foreach (var (export, method) in _addressExports)
        {
            var il = new ILBuilder();
            if (HasStateArgument)
            {
                il.LoadArgument(0);
                il.EmitToken(ILOpCode.Ldfld, MemoryField.Token, 1, 1);
            }
            else
            {
                il.EmitToken(ILOpCode.Ldsfld, MemoryField.Token, 0, 1);
            }

            il.LoadConstant(export.Address);
            il.Emit(ILOpCode.Conv_u);
            il.Emit(ILOpCode.Add);
            il.Emit(ILOpCode.Ret);
            method.Body = il.Assemble();
        }
    }

    // ---- The start ----

    /// <summary>
    /// The class that initializes a program whose state is in static fields: by its type initializer, which the runtime
    /// runs once, whichever thread is the first to call the class's one method, and which every other then waits for.
    /// </summary>
    private (MethodDef? Run, MethodDef? Initializer) DefineOnce()
    {
        // (without BeforeFieldInit: the initializer is run by the call, and not at any time before it)
        var type = Writer.DefineType(
            _namespace, "Start", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed, ObjectType);
        var initializer = new MethodDef
        {
            Name = ".cctor",
            Attributes = MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            Signature = Signature.Method(SigType.Void, []),
        };
        var run = new MethodDef
        {
            Name = "Run",
            Attributes = MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = Signature.Method(SigType.Void, []),
        };
        type.Methods.Add(initializer);
        type.Methods.Add(run);
        return (run, initializer);
    }

    /// <summary><c>Module.Base</c>: where the program's data is, and null before the program is initialized.</summary>
    private MethodDef AddBaseProperty(TypeDef module)
    {
        var getter = new MethodDef
        {
            Name = "get_Base",
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
            Signature = Signature.Method(s_pointer, []),
        };
        module.Methods.Add(getter);
        module.Properties.Add(new PropertyDef { Name = "Base", Signature = Signature.Property(s_pointer), Getter = getter });
        return getter;
    }

    private void EmitOnce(MethodDef run, MethodDef initialize, MethodDef baseGetter)
    {
        var il = new ILBuilder();
        il.Emit(ILOpCode.Ret);
        run.Body = il.Assemble();

        il = new ILBuilder();
        il.EmitToken(ILOpCode.Call, run.Token, 0, 0);
        il.Emit(ILOpCode.Ret);
        initialize.Body = il.Assemble();

        il = new ILBuilder();
        il.EmitToken(ILOpCode.Ldsfld, MemoryField.Token, 0, 1);
        il.Emit(ILOpCode.Ret);
        baseGetter.Body = il.Assemble();
    }

    /// <summary>Pushes the address of the program's data, which is made: the image, with its addresses relocated.</summary>
    private void EmitCreateImage(ILBuilder il, FieldDef image, int imageLength, FieldDef relocations)
    {
        long align = 1;
        foreach (var chunk in Program.Chunks)
        {
            align = Math.Max(align, chunk.Align);
        }

        il.EmitToken(ILOpCode.Ldsflda, image.Token, 0, 1);
        il.Emit(ILOpCode.Conv_u);
        il.LoadConstant((long)imageLength);
        il.EmitToken(ILOpCode.Ldsflda, relocations.Token, 0, 1);
        il.Emit(ILOpCode.Conv_u);
        il.LoadConstant(Program.Relocations.Count);
        il.LoadConstant(Program.MemoryEnd);
        il.LoadConstant(align);
        il.EmitToken(
            ILOpCode.Call,
            Ops("CreateImage", SigType.NativeInt, SigType.NativeInt, SigType.Int64, SigType.NativeInt, SigType.Int32, SigType.Int64, SigType.Int64),
            6,
            1);
    }

    /// <summary>The addresses of the words to relocate, 64 bits each, as the image has the addresses of its segments.</summary>
    private byte[] SerializeRelocations()
    {
        var bytes = new byte[8 * Program.Relocations.Count];
        for (int i = 0; i < Program.Relocations.Count; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8 * i), Program.Relocations[i]);
        }

        return bytes;
    }
}
