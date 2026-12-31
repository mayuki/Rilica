using System.Text;
using LLVMSharp.Interop;
using Rilica.IR;

namespace Rilica.Llvm;

/// <summary>
/// Reads the layouts of structures and unions out of the debug information of a module: the types that lead from its compile units (those
/// of variables, and those of casts) and from its functions (those of parameters and local variables).
/// </summary>
/// <remarks>
/// LLVM's C API gives the name, the size and the offset of a type, and of the rest only a node's operands. These are told apart by what they
/// are and never by their number, which is another in another version of LLVM.
/// </remarks>
internal sealed unsafe class RecordReader
{
    // The tags of DWARF
    private const ushort Member = 0x0d;
    private const ushort Structure = 0x13;
    private const ushort Typedef = 0x16;
    private const ushort Union = 0x17;
    private const ushort Const = 0x26;
    private const ushort Volatile = 0x35;
    private const ushort Restrict = 0x37;
    private const ushort Atomic = 0x47;

    /// <summary>How deep types can be in each other: no more than a compiler takes, so that nodes that lead back to themselves are no endless loop.</summary>
    private const int MostLevels = 256;

    private readonly LLVMOpaqueContext* _context;
    private readonly Dictionary<IntPtr, (long Size, List<RecordMember> Members)> _layouts = [];

    private RecordReader(LLVMOpaqueContext* context) => _context = context;

    /// <summary>The structures and unions of a module, or null if it has no debug information.</summary>
    public static List<RecordLayout>? Read(LLVMModuleRef module)
    {
        using var units = new MarshaledString("llvm.dbg.cu");
        uint count = LLVM.GetNamedMetadataNumOperands(module, units);
        if (count == 0)
        {
            return null;
        }

        var reader = new RecordReader(LLVM.GetModuleContext(module));
        var from = new Stack<IntPtr>();
        var values = new LLVMOpaqueValue*[count];
        fixed (LLVMOpaqueValue** to = values)
        {
            LLVM.GetNamedMetadataOperands(module, units, to);
        }

        foreach (var unit in values)
        {
            from.Push((IntPtr)LLVM.ValueAsMetadata(unit));
        }

        for (var function = LLVM.GetFirstFunction(module); function is not null; function = LLVM.GetNextFunction(function))
        {
            if (LLVM.GetSubprogram(function) is var subprogram && subprogram is not null)
            {
                from.Push((IntPtr)subprogram);
            }
        }

        return reader.Read(from);
    }

    private List<RecordLayout> Read(Stack<IntPtr> pending)
    {
        var records = new List<RecordLayout>();
        var seen = new HashSet<IntPtr>();
        while (pending.TryPop(out var next))
        {
            var node = (LLVMOpaqueMetadata*)next;
            if (!LeadsToTypes(KindOf(node)) || !seen.Add(next))
            {
                continue;
            }

            var operands = OperandsOf(node);
            bool isTypedef = KindOf(node) == LLVMMetadataKind.LLVMDIDerivedTypeMetadataKind && LLVM.GetDINodeTag(node) == Typedef;
            var type = isTypedef ? WithoutNames(node) : node;
            if (IsRecord(type) && NameOf(node) is { Length: > 0 } name && IsOfTheFile(node, operands))
            {
                var (size, members) = LayoutOf(type);
                records.Add(new RecordLayout(name, isTypedef, LLVM.GetDINodeTag(type) == Union, size, members));
            }

            foreach (var operand in operands)
            {
                pending.Push(operand);
            }
        }

        return records;
    }

    private static LLVMMetadataKind KindOf(LLVMOpaqueMetadata* node) => (LLVMMetadataKind)LLVM.GetMetadataKind(node);

    /// <summary>Whether types can be reached through a node of a kind: not all are nodes, and macros alone (-g3) can be more than the rest.</summary>
    private static bool LeadsToTypes(LLVMMetadataKind kind) => kind is
        LLVMMetadataKind.LLVMMDTupleMetadataKind or
        LLVMMetadataKind.LLVMDICompileUnitMetadataKind or
        LLVMMetadataKind.LLVMDICompositeTypeMetadataKind or
        LLVMMetadataKind.LLVMDIDerivedTypeMetadataKind or
        LLVMMetadataKind.LLVMDISubroutineTypeMetadataKind or
        LLVMMetadataKind.LLVMDISubprogramMetadataKind or
        LLVMMetadataKind.LLVMDILexicalBlockMetadataKind or
        LLVMMetadataKind.LLVMDILexicalBlockFileMetadataKind or
        LLVMMetadataKind.LLVMDIGlobalVariableExpressionMetadataKind or
        LLVMMetadataKind.LLVMDIGlobalVariableMetadataKind or
        LLVMMetadataKind.LLVMDILocalVariableMetadataKind;

    /// <summary>Whether a type is one of the file, and not of a function, a namespace or a class of C++: no header of C has one of the others.</summary>
    private static bool IsOfTheFile(LLVMOpaqueMetadata* type, List<IntPtr> operands)
    {
        bool isComposite = KindOf(type) == LLVMMetadataKind.LLVMDICompositeTypeMetadataKind;
        return !operands.Exists(operand =>
            KindOf((LLVMOpaqueMetadata*)operand) switch
            {
                LLVMMetadataKind.LLVMDISubprogramMetadataKind or
                LLVMMetadataKind.LLVMDILexicalBlockMetadataKind or
                LLVMMetadataKind.LLVMDILexicalBlockFileMetadataKind or
                LLVMMetadataKind.LLVMDINamespaceMetadataKind => true,

                // (a typedef has one that it names)
                LLVMMetadataKind.LLVMDICompositeTypeMetadataKind => isComposite,
                _ => false,
            });
    }

    /// <summary>Whether a type is a structure or a union that the unit defines.</summary>
    private static bool IsRecord(LLVMOpaqueMetadata* type) =>
        type is not null && KindOf(type) == LLVMMetadataKind.LLVMDICompositeTypeMetadataKind && LLVM.GetDINodeTag(type) is Structure or Union &&
        (LLVM.DITypeGetFlags(type) & LLVMDIFlags.LLVMDIFlagFwdDecl) == 0;

    /// <summary>What a type is without its typedefs and qualifiers, or null.</summary>
    private LLVMOpaqueMetadata* WithoutNames(LLVMOpaqueMetadata* type)
    {
        for (int i = 0; type is not null && i < MostLevels; i++)
        {
            if (KindOf(type) != LLVMMetadataKind.LLVMDIDerivedTypeMetadataKind || LLVM.GetDINodeTag(type) is not (Typedef or Const or Volatile or Restrict or Atomic))
            {
                return type;
            }

            // (that of a file is in no other type, so that the one operand that is a type is what it names)
            type = TypeIn(OperandsOf(type), owner: null);
        }

        return null;
    }

    private static LLVMOpaqueMetadata* TypeIn(List<IntPtr> operands, LLVMOpaqueMetadata* owner)
    {
        foreach (var operand in operands)
        {
            if (operand != (IntPtr)owner && KindOf((LLVMOpaqueMetadata*)operand) is
                LLVMMetadataKind.LLVMDICompositeTypeMetadataKind or
                LLVMMetadataKind.LLVMDIDerivedTypeMetadataKind or
                LLVMMetadataKind.LLVMDIBasicTypeMetadataKind or
                LLVMMetadataKind.LLVMDISubroutineTypeMetadataKind)
            {
                return (LLVMOpaqueMetadata*)operand;
            }
        }

        return null;
    }

    private (long Size, List<RecordMember> Members) LayoutOf(LLVMOpaqueMetadata* record)
    {
        if (!_layouts.TryGetValue((IntPtr)record, out var layout))
        {
            var members = new List<RecordMember>();
            AddMembers(record, 0, members, 0);
            _layouts[(IntPtr)record] = layout = (InBytes(LLVM.DITypeGetSizeInBits(record)), members);
        }

        return layout;
    }

    private static long InBytes(ulong bits) => (long)(bits / 8);

    private void AddMembers(LLVMOpaqueMetadata* record, long at, List<RecordMember> members, int level)
    {
        // The list of the members is the tuple that has some: another can be there for attributes
        foreach (var tuple in OperandsOf(record).Where(static operand => KindOf((LLVMOpaqueMetadata*)operand) == LLVMMetadataKind.LLVMMDTupleMetadataKind))
        {
            foreach (var operand in OperandsOf((LLVMOpaqueMetadata*)tuple))
            {
                var member = (LLVMOpaqueMetadata*)operand;
                if (KindOf(member) != LLVMMetadataKind.LLVMDIDerivedTypeMetadataKind || LLVM.GetDINodeTag(member) != Member ||
                    (LLVM.DITypeGetFlags(member) & LLVMDIFlags.LLVMDIFlagBitField) != 0)
                {
                    continue;
                }

                long offset = at + InBytes(LLVM.DITypeGetOffsetInBits(member));
                if (NameOf(member) is { Length: > 0 } name)
                {
                    members.Add(new RecordMember(name, offset));
                }
                else if (WithoutNames(TypeIn(OperandsOf(member), owner: record)) is var inner && IsRecord(inner) && level < MostLevels)
                {
                    AddMembers(inner, offset, members, level + 1);
                }
            }
        }
    }

    private static string NameOf(LLVMOpaqueMetadata* type)
    {
        nuint length;
        sbyte* name = LLVM.DITypeGetName(type, &length);
        return name is null ? "" : new string(name, 0, (int)length, Encoding.UTF8);
    }

    private List<IntPtr> OperandsOf(LLVMOpaqueMetadata* node)
    {
        var value = LLVM.MetadataAsValue(_context, node);
        int count = (int)LLVM.GetMDNodeNumOperands(value);
        var operands = new List<IntPtr>(count);
        var values = new LLVMOpaqueValue*[count];
        fixed (LLVMOpaqueValue** to = values)
        {
            if (count > 0)
            {
                LLVM.GetMDNodeOperands(value, to);
            }
        }

        foreach (var operand in values)
        {
            if (operand is not null && LLVM.ValueAsMetadata(operand) is var metadata && metadata is not null)
            {
                operands.Add((IntPtr)metadata);
            }
        }

        return operands;
    }
}
