using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>The addresses that machine code is given by the linker, and the constants beside it.</summary>
/// <remarks>
/// An address comes in parts: the start of its page (<c>adrp</c>) and the bits below, or 16 bits at a time. Together they
/// are one constant, which the compiler knows to be the address of a variable. Where a part is not followed by the other
/// of the same symbol, it is computed, which is right as well.
/// </remarks>
internal sealed partial class FunctionLifter
{
    private const uint PageMask = 0xFFF;

    /// <summary>What of an address a value has.</summary>
    /// <param name="Of">What the address is of.</param>
    /// <param name="Quarters">Which of its four parts of 16 bits are there, a bit for each; 0 for the start of the page.</param>
    /// <param name="Highest">The part above which there is nothing, as the relocation says; -1 where none has said so.</param>
    private readonly record struct PartOfAddress(Reference Of, int Quarters, int Highest);

    /// <summary>The relocation of the instruction, if it is of one of some types: it is taken into account then.</summary>
    private ElfRelocation? TakeRelocation(params ReadOnlySpan<ElfRelocationType> types)
    {
        if (_relocation is not { } relocation || !types.Contains(relocation.Type))
        {
            return null;
        }

        _relocation = null;
        return relocation;
    }

    /// <summary>An address as the number that a register has.</summary>
    private Value NumberOf(Reference? reference)
    {
        switch (reference)
        {
            case null:
                Missing("the address of something in machine code that is no part of the program (a section for a debugger or for unwinding)");
                return InstructionBuilder.Undefined(IRTypes.I64);
            case { Value: ConstantNull, Offset: var number }:
                return InstructionBuilder.Constant(IRTypes.I64, number);
            case { } address:
            {
                var start = _context.AddressOf(_source, address);
                _references[start] = address with { Offset = 0 };
                return IRTypes.Number(IRTypes.Place(start, address.Offset));
            }
        }
    }

    private Value NumberOf(ElfRelocation relocation) => NumberOf(_source.ReferenceOf(relocation));

    /// <summary><c>adr</c> and <c>adrp</c>.</summary>
    private void AddressFromHere(A64Instruction instruction)
    {
        if (instruction.op == 0)
        {
            Write(instruction.Rd, NumberOf(TakeRelocation(ElfRelocationType.ADR_PREL_LO21) is { } near
                ? _source.ReferenceOf(near)
                : _source.ReferenceFrom(_place, instruction.Distance)));
            return;
        }

        // The table of addresses that a linker makes (GOT) is not there: what is read from it is known at the load
        if (TakeRelocation(ElfRelocationType.ADR_GOT_PAGE) is not null)
        {
            Write(instruction.Rd, InstructionBuilder.Undefined(IRTypes.I64));
            return;
        }

        if (TakeRelocation(ElfRelocationType.ADR_PREL_PG_HI21, ElfRelocationType.ADR_PREL_PG_HI21_NC) is not { } relocation)
        {
            // (how far it is to another page nobody knows before the program is laid out)
            Missing(instruction);
            Write(instruction.Rd, InstructionBuilder.Undefined(IRTypes.I64));
            return;
        }

        var page = _build.And(NumberOf(relocation), InstructionBuilder.Constant(IRTypes.I64, ~(UInt128)PageMask));
        if (_source.ReferenceOf(relocation) is { } reference)
        {
            _parts[page] = new PartOfAddress(reference, Quarters: 0, Highest: -1);
        }

        Write(instruction.Rd, page);
    }

    /// <summary>Whether two addresses are of the same symbol, at whatever distance from it.</summary>
    private static bool AreOfOne(Reference one, Reference other) =>
        ReferenceEquals(one.Value, other.Value) && (!one.IsCode || one.Code == other.Code);

    /// <summary>
    /// Whether two places of the same symbol are in one page wherever the symbol is, which its alignment tells: they are if
    /// they are in one of the pieces of that size.
    /// </summary>
    private static bool AreInOnePage(Reference one, Reference other)
    {
        long size = Math.Min((one.Value as GlobalValue)?.Resolved is GlobalVariable { Align: var align } ? align : 1, PageMask + 1);
        return one.Offset == other.Offset || (one.Offset & -size) == (other.Offset & -size);
    }

    /// <summary>
    /// Adds the bits of an address below its page. To the start of that page they give the address, also where the start
    /// was asked for with another distance from the symbol, if the page is the same.
    /// </summary>
    private Value AddLowPart(Value start, ElfRelocation relocation)
    {
        var number = NumberOf(relocation);
        return _source.ReferenceOf(relocation) is { } reference && _parts.TryGetValue(start, out var part) && part.Quarters == 0 &&
            AreOfOne(part.Of, reference) && AreInOnePage(part.Of, reference)
            ? number
            : _build.Add(start, _build.And(number, InstructionBuilder.Constant(IRTypes.I64, PageMask)));
    }

    /// <summary>
    /// A move of 16 bits of an address (<c>movz x0, #:abs_g1:symbol</c>). Returns false for one that has another relocation.
    /// </summary>
    private bool MoveOfAddress(A64Instruction instruction, ElfRelocation relocation, int by)
    {
        const uint zeroed = 2, kept = 3;
        (int Quarter, bool IsHighest)? part = relocation.Type switch
        {
            ElfRelocationType.MOVW_UABS_G0 => (0, true),
            ElfRelocationType.MOVW_UABS_G0_NC => (0, false),
            ElfRelocationType.MOVW_UABS_G1 => (1, true),
            ElfRelocationType.MOVW_UABS_G1_NC => (1, false),
            ElfRelocationType.MOVW_UABS_G2 => (2, true),
            ElfRelocationType.MOVW_UABS_G2_NC => (2, false),
            ElfRelocationType.MOVW_UABS_G3 => (3, true),
            _ => null,
        };
        if (part is not var (quarter, isHighest) || instruction.sf == 0 || instruction.opc is not (zeroed or kept) || by != quarter * 16)
        {
            return false;
        }

        _relocation = null;
        var mask = InstructionBuilder.Constant(IRTypes.I64, (UInt128)0xFFFF << by);
        var bits = _build.And(NumberOf(relocation), mask);
        if (_source.ReferenceOf(relocation) is not { } reference)
        {
            Write(instruction.Rd, bits);
            return true;
        }

        int quarters = 1 << quarter, highest = isHighest ? quarter : -1;
        var result = bits;
        if (instruction.opc == kept)
        {
            var before = Read64(instruction.Rd);
            result = _build.Or(_build.And(before, InstructionBuilder.Constant(IRTypes.I64, ~mask.Value)), bits);
            (quarters, highest) = _parts.TryGetValue(before, out var others) && others.Quarters != 0 && others.Of == reference
                ? (quarters | others.Quarters, Math.Max(highest, others.Highest))
                : (0, -1);
        }

        if (highest >= 0 && quarters == (1 << (highest + 1)) - 1)
        {
            result = NumberOf(relocation);
        }
        else if (quarters != 0)
        {
            _parts[result] = new PartOfAddress(reference, quarters, highest);
        }

        Write(instruction.Rd, result);
        return true;
    }

    /// <summary>A load of what is at a fixed distance: a constant, where nothing of the program writes there.</summary>
    private void LoadLiteral(A64Instruction instruction)
    {
        const uint prefetch = 3, signed = 2;
        bool isPrefetch = instruction.opc == prefetch && instruction.VR == 0;
        if (isPrefetch && !IsOfData(instruction.Rt))
        {
            _relocation = null;
            return;
        }

        var from = TakeRelocation(ElfRelocationType.LD_PREL_LO19) is { } relocation ? _source.ReferenceOf(relocation) : _source.ReferenceFrom(_place, instruction.Distance);
        if (isPrefetch)
        {
            if (from is not null)
            {
                Prefetch(instruction.Rt, _build.PointerTo(NumberOf(from), 0));
            }

            return;
        }

        if (instruction.VR != 0)
        {
            LoadVectorLiteral(instruction, from);
            return;
        }

        var type = instruction.opc == 1 ? IRTypes.I64 : IRTypes.I32;
        var value = from is { } place && _source.ConstantAt(place, type.Size) is var (number, address)
            ? address is { } known ? NumberOf(known) : InstructionBuilder.Constant(type, number)
            : _build.Load(type, _build.PointerTo(NumberOf(from), 0));
        Write(instruction.Rt, instruction.opc == signed ? _build.SignExtend(value, IRTypes.I64) : value);
    }
}
