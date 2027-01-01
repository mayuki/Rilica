using System.Reflection.Metadata;
using Rilica.Compiler.Emit;
using Rilica.Compiler.Types;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

// The structures and unions that a typed export takes or returns itself, and not a pointer to them. The IR has them as the convention of
// AArch64 passes them, which is all that it says of them, and the method of the export has the structure.
internal sealed partial class ModuleCompiler
{
    /// <summary>How the IR has a structure that a function takes or returns.</summary>
    private enum StructureForm
    {
        /// <summary>In a way that no structure of a description is known to have: one with a field of 128 bits, or a transparent union.</summary>
        Unknown,

        /// <summary>In another way than one of this size has.</summary>
        Contradiction,

        /// <summary>One to four floating-point numbers of the same type, whatever its size.</summary>
        FloatingPoints,

        /// <summary>Its bytes, in one or two integers of 8 bytes, or in pointers. A result of up to 8 bytes is an integer of just its size.</summary>
        Words,

        /// <summary>The address of a copy, or of where the result is to be.</summary>
        Address,
    }

    /// <summary>How the IR has a structure as an argument.</summary>
    private StructureForm FormOfArgument(IRType type, CType structure)
    {
        long size = _description!.SizeOf(structure);
        bool? agrees = type switch
        {
            ArrayType { Element: FloatType { Bits: 32 or 64 }, Count: >= 1 and <= 4 } => type.Size == size,
            IntType { Bits: 64 } or ArrayType { Element: IntType { Bits: 64 }, Count: 2 } => type.Size == (size + 7) / 8 * 8,

            // (one of pointers alone is pointers from clang 21 on, and a larger one the address of a copy. If the one of the program is larger
            // than that of the header, the address would be taken for the only field)
            IR.PointerType when size > 16 => true,
            IR.PointerType or ArrayType { Element: IR.PointerType, Count: 2 } => type.Size == size && IsOfPointers(structure),
            _ => null,
        };
        return agrees switch
        {
            null => StructureForm.Unknown,
            false => StructureForm.Contradiction,
            true when type is ArrayType { Element: FloatType } => StructureForm.FloatingPoints,
            true when type is IR.PointerType && size > 16 => StructureForm.Address,
            true => StructureForm.Words,
        };
    }

    /// <summary>Whether all fields that the description has of a type are pointers.</summary>
    private bool IsOfPointers(CType type) => type switch
    {
        CType.Pointer => true,
        CType.Array { Element: var element } => IsOfPointers(element),
        CType.Named { Name: var name } => _description!.Types[name] is DescribedRecord record && record.Fields.All(field => IsOfPointers(field.Type)),
        _ => false,
    };

    /// <summary>How the IR has a structure of a size as a result.</summary>
    private StructureForm FormOfResult(FunctionTarget target, long size)
    {
        var type = target.Type.Return;
        if (type is VoidType)
        {
            return ResultByAddress(target)?.Size == size ? StructureForm.Address : StructureForm.Contradiction;
        }

        if (type is IntType { Bits: <= 64 and var bits })
        {
            return bits == size * 8 ? StructureForm.Words : StructureForm.Contradiction;
        }

        if (type is ArrayType { Element: IntType { Bits: 64 }, Count: 2 })
        {
            return size is > 8 and <= 16 ? StructureForm.Words : StructureForm.Contradiction;
        }

        return type is not (StructType or ArrayType) || Aggregates.LeavesOf(type) is not { Count: >= 1 and <= 4 } leaves || !leaves.TrueForAll(static leaf => leaf.Type is FloatType { Bits: 32 or 64 })
            ? StructureForm.Unknown
            : leaves.Sum(static leaf => leaf.Type.Size) == size ? StructureForm.FloatingPoints : StructureForm.Contradiction;
    }

    /// <summary>The type of a result whose address a function has as its first parameter, which C does not have; or null.</summary>
    private static IRType? ResultByAddress(FunctionTarget target) =>
        target.Type is { Return: VoidType, Params: [IR.PointerType, ..] } &&
        (target is DefinedFunction defined ? defined.Function : ((ImportedFunction)target).Declaration).Arguments is [{ Attributes.StructReturnType: { } type }, ..] ? type : null;

    private bool IsStructure(CType type) => type is CType.Named { Name: var name } && _description!.Types[name] is DescribedRecord;

    /// <summary>Why a function keeps the types of the program, though the description has it and nothing contradicts it; or null.</summary>
    private string? ReasonForNoTypes(DescribedFunction function, FunctionTarget target)
    {
        if (StructureWithoutBytes(function) is { } none)
        {
            return $"it takes or returns '{none}', which has no bytes";
        }

        if (IsStructure(function.Returns) && FormOfResult(target, _description!.SizeOf(function.Returns)) == StructureForm.Unknown)
        {
            return $"its result is a structure as {target.Type.Return}";
        }

        int first = ResultByAddress(target) is null ? 0 : 1;
        for (int i = 0; i < function.Parameters.Count && first + i < target.Type.Params.Length; i++)
        {
            var (parameter, compiled) = (function.Parameters[i], target.Type.Params[first + i]);
            if (IsStructure(parameter.Type) && FormOfArgument(compiled, parameter.Type) == StructureForm.Unknown)
            {
                return $"its parameter '{parameter.Name}' is a structure as {compiled}";
            }
        }

        return null;
    }

    /// <summary>The structure without fields, as GNU C has it, that a function takes or returns; or null. The IR has no parameter for it.</summary>
    private CType? StructureWithoutBytes(DescribedFunction function) =>
        function.Parameters.Select(static parameter => parameter.Type).Prepend(function.Returns).FirstOrDefault(type => IsStructure(type) && _description!.SizeOf(type) == 0);

    // ---- The methods ----

    /// <summary>
    /// Emits the method of an export that has the types of the description: it makes of its arguments what the program's function takes,
    /// and of what that returns the result.
    /// </summary>
    private void EmitTypedExport(FunctionExport export, DescribedFunction function, MethodDef method)
    {
        var type = export.Target.Type;
        var signature = Lower(type);
        var il = new ILBuilder();
        var locals = new List<SigType>();

        // (first, because localloc needs an evaluation stack without anything else)
        int area = function.IsVariadic ? EmitArea(il, method, function.Parameters.Count, AddLocal) : -1;
        var guard = BeginGuard(il, export.Target, locals);

        // A result of more than one value is written to memory, whose address is the first argument
        bool isStructure = IsStructure(function.Returns), isInMemory = isStructure && signature.Return == CilType.Void;
        long size = isStructure ? _description!.SizeOf(function.Returns) : 0;
        int result = isStructure ? AddLocal(Sig(function.Returns)) : -1, written = result, writtenAlign = 1, pushed = 0;
        if (isInMemory)
        {
            if (FormOfResult(export.Target, size) == StructureForm.Address)
            {
                (written, writtenAlign) = AlignOf(function.Returns) is > AlignOfLocals and var align ? (AddAlignedLocal(size, align), align) : (result, 1);
            }
            else if (size < 16)
            {
                // (all 16 bytes are written, of which the structure has fewer)
                written = AddLocal(SigType.ValueType(FrameType(16)));
            }

            EmitAddressOfLocal(il, written, writtenAlign);
            pushed++;
        }

        int first = ResultByAddress(export.Target) is null ? 0 : 1;
        for (int i = 0; i < function.Parameters.Count; i++)
        {
            pushed += EmitArgument(il, i, function.Parameters[i].Type, type.Params[first + i], AddAlignedLocal);
        }

        if (function.IsVariadic)
        {
            il.LoadLocal(area);
            pushed++;
        }

        int token = export.Target is DefinedFunction defined ? MethodToken(defined) : ImportToken((ImportedFunction)export.Target);
        il.EmitToken(ILOpCode.Call, token, pushed, signature.Return == CilType.Void ? 0 : 1);
        if (!isStructure)
        {
            EmitResult(il, function.Returns, AddLocal);
        }

        if (guard is { } begun)
        {
            EndGuard(il, begun);
        }

        if (isStructure)
        {
            if (!isInMemory)
            {
                EmitStructureOf(il, result, size, AlignOf(function.Returns), signature.Return, AddLocal(Sig(signature.Return)));
            }
            else if (written != result)
            {
                il.LoadLocalAddress(result);
                EmitAddressOfLocal(il, written, writtenAlign);
                il.LoadConstant((int)size);
                il.Unaligned(1);
                il.Emit(ILOpCode.Cpblk);
            }

            il.LoadLocal(result);
        }

        il.Emit(ILOpCode.Ret);
        method.LocalsSignature = locals.Count > 0 ? Signature.Locals(locals) : null;
        method.LocalCount = locals.Count;
        method.Body = il.Assemble();

        int AddLocal(SigType local)
        {
            locals.Add(local);
            return locals.Count - 1;
        }

        int AddAlignedLocal(long bytes, int align) => AddLocal(SigType.ValueType(FrameType(bytes + align - AlignOfLocals)));
    }

    /// <summary>What the JIT aligns the arguments and the local variables to that are structures.</summary>
    private const int AlignOfLocals = 8;

    /// <summary>Loads where a local is, or the first address in it with an alignment that the JIT does not give it.</summary>
    private static void EmitAddressOfLocal(ILBuilder il, int local, int align)
    {
        il.LoadLocalAddress(local);
        il.Emit(ILOpCode.Conv_u8);
        if (align > AlignOfLocals)
        {
            il.LoadConstant((long)align - 1);
            il.Emit(ILOpCode.Add);
            il.LoadConstant(-(long)align);
            il.Emit(ILOpCode.And);
        }
    }

    private int AlignOf(CType type) => type is CType.Named { Name: var name } && _description!.Types[name] is DescribedRecord record ? (int)record.Align : 1;

    /// <summary>Loads an argument as what the program's function takes for it.</summary>
    /// <param name="addAlignedLocal">Makes a local that has so many bytes from an address with such an alignment on.</param>
    /// <returns>How many values that are.</returns>
    private int EmitArgument(ILBuilder il, int index, CType type, IRType compiled, Func<long, int, int> addAlignedLocal)
    {
        if (!IsStructure(type))
        {
            if (CallbackTypeOf(type) is { } callback)
            {
                il.LoadArgumentAddress(index);
                il.EmitToken(ILOpCode.Ldfld, _describedTypes[callback].Fields[0].Token, 1, 1);
                il.Emit(ILOpCode.Conv_u8);
                return 1;
            }

            il.LoadArgument(index);
            if (type is CType.Pointer)
            {
                il.Emit(ILOpCode.Conv_u8);
            }
            else if (type is CType.Basic { Type: BasicType.Bool })
            {
                // (a truth value of .NET may be any byte)
                il.LoadConstant(0);
                il.Emit(ILOpCode.Cgt_un);
            }

            return 1;
        }

        long size = _description!.SizeOf(type);
        int align = AlignOf(type);
        switch (FormOfArgument(compiled, type))
        {
            case StructureForm.FloatingPoints:
                var leaves = Aggregates.LeavesOf(compiled);
                foreach (var leaf in leaves)
                {
                    EmitAddress(leaf.Offset);
                    EmitAlignment(il, (int)leaf.Type.Size, align);
                    il.Emit(leaf.Type is FloatType { Bits: 32 } ? ILOpCode.Ldind_r4 : ILOpCode.Ldind_r8);
                }

                return leaves.Count;

            case StructureForm.Words:
                for (long word = 0; word < size; word += 8)
                {
                    // Only the bytes of the structure are read: behind it is what the caller has there
                    foreach (var (offset, length) in PartsOf(Math.Min(size - word, 8)))
                    {
                        EmitAddress(word + offset);
                        EmitAlignment(il, length, align);
                        il.Emit(length switch { 8 => ILOpCode.Ldind_i8, 4 => ILOpCode.Ldind_u4, 2 => ILOpCode.Ldind_u2, _ => ILOpCode.Ldind_u1 });
                        if (length < 8)
                        {
                            il.Emit(ILOpCode.Conv_u8);
                        }

                        if (offset > 0)
                        {
                            il.LoadConstant(offset * 8);
                            il.Emit(ILOpCode.Shl);
                            il.Emit(ILOpCode.Or);
                        }
                    }
                }

                return (int)((size + 7) / 8);

            default:
                if (align > AlignOfLocals)
                {
                    int copy = addAlignedLocal(size, align);
                    EmitAddressOfLocal(il, copy, align);
                    EmitAddress(0);
                    il.LoadConstant((int)size);
                    il.Emit(ILOpCode.Cpblk);
                    EmitAddressOfLocal(il, copy, align);
                    return 1;
                }

                // The argument is a copy already, which is the function's to change
                EmitAddress(0);
                il.Emit(ILOpCode.Conv_u8);
                return 1;
        }

        void EmitAddress(long offset)
        {
            il.LoadArgumentAddress(index);
            if (offset > 0)
            {
                il.LoadConstant((int)offset);
                il.Emit(ILOpCode.Add);
            }
        }
    }

    /// <summary>Stores a value, which is on the stack and has the bytes of a structure, in a local of that type.</summary>
    /// <param name="value">A local for the value.</param>
    private static void EmitStructureOf(ILBuilder il, int structure, long size, int align, CilType type, int value)
    {
        il.StoreLocal(value);
        foreach (var (offset, length) in PartsOf(size))
        {
            il.LoadLocalAddress(structure);
            if (offset > 0)
            {
                il.LoadConstant(offset);
                il.Emit(ILOpCode.Add);
            }

            il.LoadLocal(value);
            if (offset > 0)
            {
                il.LoadConstant(offset * 8);
                il.Emit(ILOpCode.Shr_un);
            }

            EmitAlignment(il, length, align);
            il.Emit((type, length) switch
            {
                (CilType.R4, _) => ILOpCode.Stind_r4,
                (CilType.R8, _) => ILOpCode.Stind_r8,
                (_, 8) => ILOpCode.Stind_i8,
                (_, 4) => ILOpCode.Stind_i4,
                (_, 2) => ILOpCode.Stind_i2,
                _ => ILOpCode.Stind_i1,
            });
        }
    }

    /// <summary>The numbers that so many bytes are, up to 8, with the largest first: each is where its size has it.</summary>
    private static IEnumerable<(int Offset, int Length)> PartsOf(long bytes)
    {
        int offset = 0;
        for (int length = 8; length > 0; length /= 2)
        {
            if ((bytes & length) != 0)
            {
                yield return (offset, length);
                offset += length;
            }
        }
    }

    private static void EmitAlignment(ILBuilder il, int length, int align)
    {
        if (align < length)
        {
            il.Unaligned(align);
        }
    }
}
