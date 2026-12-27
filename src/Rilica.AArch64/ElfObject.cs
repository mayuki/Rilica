using System.Buffers.Binary;
using System.Text;

namespace Rilica.AArch64;

/// <summary>A section of an object.</summary>
public sealed class ElfSection
{
    internal ElfSection()
    {
    }

    public required int Index { get; init; }

    public required string Name { get; init; }

    public required ElfSectionType Type { get; init; }

    public required ElfSectionFlags Flags { get; init; }

    /// <summary>The bytes in the file: none for one that is all zeros (<see cref="ElfSectionType.NoBits"/>).</summary>
    public required ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>The size in memory.</summary>
    public required ulong Size { get; init; }

    /// <summary>The alignment in memory, a power of two.</summary>
    public required ulong Alignment { get; init; }

    /// <summary>The size of an element where the section is a table; 0 otherwise.</summary>
    public required ulong ElementSize { get; init; }

    /// <summary>Another section it has to do with, by its number, and something more; the type says what they are.</summary>
    public required uint Link { get; init; }

    /// <inheritdoc cref="Link"/>
    public required uint Info { get; init; }

    /// <summary>What is to be written into it when the places of everything are known, in the order of the file.</summary>
    public IReadOnlyList<ElfRelocation> Relocations { get; internal set; } = [];

    public bool IsCode => Type == ElfSectionType.ProgBits && (Flags & ElfSectionFlags.Execute) != 0;

    public override string ToString() => Name;
}

/// <summary>A symbol of an object.</summary>
/// <param name="Name">The name; empty for that of a section.</param>
/// <param name="Section">The section it is in, for the place <see cref="ElfSymbolPlace.Section"/> only.</param>
/// <param name="Value">What it is depends on the place.</param>
/// <param name="Size">The size of what it names; 0 where that is not said.</param>
public sealed record ElfSymbol(
    string Name,
    ElfBinding Binding,
    ElfSymbolType Type,
    ElfVisibility Visibility,
    ElfSymbolPlace Place,
    ElfSection? Section,
    ulong Value,
    ulong Size);

/// <summary>A place in a section that depends on where a symbol is.</summary>
/// <param name="Offset">The distance from the start of the section that has it.</param>
/// <param name="Symbol">The symbol; null for a relocation that names none.</param>
/// <param name="Addend">What is added to the symbol's address.</param>
public readonly record struct ElfRelocation(ulong Offset, ElfRelocationType Type, ElfSymbol? Symbol, long Addend);

/// <summary>
/// An ELF object of AArch64 as an assembler or a compiler writes it: its sections, its symbols and its relocations.
/// </summary>
/// <remarks>
/// Only what is damaged is an error here. What is unusual is given back as it is, with the numbers that the file has:
/// whoever uses the object knows whether that matters.
/// </remarks>
public sealed class ElfObject
{
    private const int HeaderSize = 64, SectionHeaderSize = 64, SymbolSize = 24, RelocationSize = 24;
    private const int SectionIndexUndefined = 0, SectionIndexReserved = 0xFF00, SectionIndexAbsolute = 0xFFF1, SectionIndexCommon = 0xFFF2, SectionIndexElsewhere = 0xFFFF;

    private ElfObject(IReadOnlyList<ElfSection> sections, IReadOnlyList<ElfSymbol> symbols)
    {
        Sections = sections;
        Symbols = symbols;
    }

    /// <summary>The sections by their numbers; the first is none.</summary>
    public IReadOnlyList<ElfSection> Sections { get; }

    /// <summary>The symbols by their numbers; the first is none.</summary>
    public IReadOnlyList<ElfSymbol> Symbols { get; }

    public static bool IsElf(ReadOnlySpan<byte> data) => data is [0x7F, (byte)'E', (byte)'L', (byte)'F', ..];

    /// <summary>Tells what an ELF file is, of any machine; null when it ends before it says so.</summary>
    public static ElfIdentity? Identify(ReadOnlySpan<byte> data)
    {
        const int needed = 20;
        if (!IsElf(data) || data.Length < needed)
        {
            return null;
        }

        bool isLittleEndian = data[5] == 1;
        ushort Read(ReadOnlySpan<byte> bytes) => isLittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);
        return new ElfIdentity(data[4] == 2, isLittleEndian, (ElfKind)Read(data[16..]), Read(data[18..]));
    }

    /// <summary>Reads an object.</summary>
    /// <exception cref="ElfException">It is damaged, or <see cref="ElfIdentity.IsAArch64Object"/> is false of it.</exception>
    public static ElfObject Read(ReadOnlyMemory<byte> data)
    {
        if (Identify(data.Span) is not { } identity)
        {
            throw new ElfException("the file is no ELF file, or ends in its header");
        }

        if (!identity.IsAArch64Object)
        {
            throw new ElfException($"the file is {identity}, not an object for AArch64");
        }

        var sections = ReadSections(data);
        var symbols = ReadSymbols(sections);
        ReadRelocations(sections, symbols);
        return new ElfObject(sections, symbols);
    }

    private static ElfSection[] ReadSections(ReadOnlyMemory<byte> file)
    {
        var header = Slice(file, 0, HeaderSize, "the header").Span;
        ulong tableOffset = BinaryPrimitives.ReadUInt64LittleEndian(header[0x28..]);
        int headerSize = BinaryPrimitives.ReadUInt16LittleEndian(header[0x3A..]);
        ulong count = BinaryPrimitives.ReadUInt16LittleEndian(header[0x3C..]);
        uint namesIndex = BinaryPrimitives.ReadUInt16LittleEndian(header[0x3E..]);
        if (tableOffset == 0)
        {
            return count == 0 ? [] : throw new ElfException($"the object says that it has {count} sections, and not where their table is");
        }

        if (headerSize != SectionHeaderSize)
        {
            throw new ElfException($"a section's header has {headerSize} bytes, not {SectionHeaderSize}");
        }

        // Numbers that are too large for the header are in the first section's, which is no section
        var first = Slice(file, tableOffset, SectionHeaderSize, "the table of sections").Span;
        if (count == 0)
        {
            count = BinaryPrimitives.ReadUInt64LittleEndian(first[0x20..]);
        }

        if (namesIndex == SectionIndexElsewhere)
        {
            namesIndex = BinaryPrimitives.ReadUInt32LittleEndian(first[0x28..]);
        }

        if (count > (ulong)file.Length / SectionHeaderSize)
        {
            throw new ElfException($"the object has fewer than the {count} sections that it says it has");
        }

        var table = Slice(file, tableOffset, count * SectionHeaderSize, "the table of sections");
        if (namesIndex >= count)
        {
            throw new ElfException($"the names of the sections are in section {namesIndex}, and there are {count}");
        }

        var names = DataOf(file, table, (int)namesIndex);
        var sections = new ElfSection[count];
        for (int i = 0; i < sections.Length; i++)
        {
            var section = HeaderOf(table, i);
            ulong alignment = Math.Max(BinaryPrimitives.ReadUInt64LittleEndian(section[0x30..]), 1);
            if (!ulong.IsPow2(alignment))
            {
                throw new ElfException($"section {i} is aligned to {alignment} bytes, which is no power of two");
            }

            sections[i] = new ElfSection
            {
                Index = i,
                Name = ReadName(names.Span, BinaryPrimitives.ReadUInt32LittleEndian(section)),
                Type = TypeOf(section),
                Flags = (ElfSectionFlags)BinaryPrimitives.ReadUInt64LittleEndian(section[0x08..]),
                Data = DataOf(file, table, i),
                Size = SizeOf(section),
                Alignment = alignment,
                ElementSize = BinaryPrimitives.ReadUInt64LittleEndian(section[0x38..]),
                Link = BinaryPrimitives.ReadUInt32LittleEndian(section[0x28..]),
                Info = BinaryPrimitives.ReadUInt32LittleEndian(section[0x2C..]),
            };
        }

        return sections;
    }

    private static ReadOnlySpan<byte> HeaderOf(ReadOnlyMemory<byte> table, int section) =>
        table.Span.Slice(section * SectionHeaderSize, SectionHeaderSize);

    private static ElfSectionType TypeOf(ReadOnlySpan<byte> header) => (ElfSectionType)BinaryPrimitives.ReadUInt32LittleEndian(header[0x04..]);

    private static ulong SizeOf(ReadOnlySpan<byte> header) => BinaryPrimitives.ReadUInt64LittleEndian(header[0x20..]);

    private static ReadOnlyMemory<byte> DataOf(ReadOnlyMemory<byte> file, ReadOnlyMemory<byte> table, int section)
    {
        // (the first section, which is none, has numbers of the header in place of a size)
        var header = HeaderOf(table, section);
        return TypeOf(header) is ElfSectionType.Null or ElfSectionType.NoBits
            ? default
            : Slice(file, BinaryPrimitives.ReadUInt64LittleEndian(header[0x18..]), SizeOf(header), $"section {section}");
    }

    private static ElfSymbol[] ReadSymbols(ElfSection[] sections)
    {
        var table = OnlyOne(sections, ElfSectionType.SymbolTable);
        if (table is null)
        {
            return [];
        }

        var elsewhere = OnlyOne(sections, ElfSectionType.SymbolSectionIndices);
        var names = SectionAt(sections, table.Link, "the names of the symbols").Data.Span;
        var data = table.Data.Span;
        var symbols = new ElfSymbol[CountOf(table, SymbolSize)];
        for (int i = 0; i < symbols.Length; i++)
        {
            var entry = data.Slice(i * SymbolSize, SymbolSize);
            byte info = entry[4];
            uint index = BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]);
            var place = index switch
            {
                SectionIndexUndefined => ElfSymbolPlace.Undefined,
                SectionIndexAbsolute => ElfSymbolPlace.Absolute,
                SectionIndexCommon => ElfSymbolPlace.Common,
                SectionIndexElsewhere or < SectionIndexReserved => ElfSymbolPlace.Section,
                _ => throw new ElfException($"symbol {i} is in section {index:X4}, a number that has no meaning here"),
            };
            if (index == SectionIndexElsewhere)
            {
                index = BinaryPrimitives.ReadUInt32LittleEndian(
                    Slice(elsewhere?.Data ?? default, (ulong)i * sizeof(uint), sizeof(uint), $"the number of symbol {i}'s section").Span);
            }

            symbols[i] = new ElfSymbol(
                ReadName(names, BinaryPrimitives.ReadUInt32LittleEndian(entry)),
                (ElfBinding)(info >> 4),
                (ElfSymbolType)(info & 0xF),
                (ElfVisibility)(entry[5] & 3),
                place,
                place == ElfSymbolPlace.Section ? SectionAt(sections, index, $"symbol {i}") : null,
                BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]),
                BinaryPrimitives.ReadUInt64LittleEndian(entry[16..]));
        }

        return symbols;
    }

    private static void ReadRelocations(ElfSection[] sections, ElfSymbol[] symbols)
    {
        // (a section may have several tables)
        var ofSections = new Dictionary<ElfSection, List<ElfRelocation>>();
        foreach (var table in sections)
        {
            if (table.Type is ElfSectionType.Relocations or ElfSectionType.CompactRelocations)
            {
                // (Those without addends have them in the bits that are to be filled in, which no tool does for AArch64; the
                // compact ones are LLVM's, and only written when asked for. Not to notice either would lose addresses)
                throw new ElfException($"{table.Name} has relocations of a form that is not read ({table.Type})");
            }

            if (table.Type != ElfSectionType.RelocationsWithAddends)
            {
                continue;
            }

            var target = SectionAt(sections, table.Info, table.Name);
            if (SectionAt(sections, table.Link, table.Name) is var symbolTable && symbolTable.Type != ElfSectionType.SymbolTable && symbols.Length > 0)
            {
                throw new ElfException($"{table.Name} has its symbols from {symbolTable.Name}, which is no table of symbols");
            }

            if (!ofSections.TryGetValue(target, out var relocations))
            {
                ofSections.Add(target, relocations = []);
            }

            var data = table.Data.Span;
            int count = CountOf(table, RelocationSize);
            for (int i = 0; i < count; i++)
            {
                var entry = data.Slice(i * RelocationSize, RelocationSize);
                ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(entry);
                ulong info = BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]);
                ulong symbol = info >> 32;
                if (offset >= target.Size || symbol >= (ulong)symbols.Length && symbol != 0)
                {
                    throw new ElfException($"relocation {i} of {target.Name} is for the offset {offset} and symbol {symbol}, which there is not");
                }

                relocations.Add(new ElfRelocation(
                    offset,
                    (ElfRelocationType)(uint)info,
                    symbol == 0 ? null : symbols[symbol],
                    BinaryPrimitives.ReadInt64LittleEndian(entry[16..])));
            }
        }

        foreach (var (section, relocations) in ofSections)
        {
            section.Relocations = relocations;
        }
    }

    private static ElfSection? OnlyOne(ElfSection[] sections, ElfSectionType type)
    {
        ElfSection? found = null;
        foreach (var section in sections)
        {
            if (section.Type == type)
            {
                found = found is null ? section : throw new ElfException($"{found.Name} and {section.Name} are both of the type {type}, of which there is to be one");
            }
        }

        return found;
    }

    private static ElfSection SectionAt(ElfSection[] sections, uint index, string of) =>
        index < sections.Length ? sections[index] : throw new ElfException($"{of}: there is no section {index}");

    private static int CountOf(ElfSection table, int elementSize) =>
        table.ElementSize == (ulong)elementSize && table.Data.Length % elementSize == 0
            ? table.Data.Length / elementSize
            : throw new ElfException($"{table.Name} has {table.Data.Length} bytes in elements of {table.ElementSize}, which are to be of {elementSize}");

    private static string ReadName(ReadOnlySpan<byte> names, uint offset)
    {
        if (offset == 0)
        {
            return "";
        }

        if (offset >= names.Length || names[(int)offset..].IndexOf((byte)0) is var length && length < 0)
        {
            throw new ElfException($"a name at the offset {offset} is outside the table of names");
        }

        return Encoding.UTF8.GetString(names.Slice((int)offset, length));
    }

    private static ReadOnlyMemory<byte> Slice(ReadOnlyMemory<byte> data, ulong offset, ulong size, string what) =>
        offset <= (ulong)data.Length && size <= (ulong)data.Length - offset
            ? data.Slice((int)offset, (int)size)
            : throw new ElfException($"{what} is past the end of the file");
}
