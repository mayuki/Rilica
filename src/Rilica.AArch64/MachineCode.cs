using System.Buffers.Binary;

namespace Rilica.AArch64;

/// <summary>A part of a section that is all instructions or all data.</summary>
/// <param name="Start">The distance from the start of the section.</param>
/// <param name="End">The distance of what comes after it.</param>
public readonly record struct MachineCodeRange(int Start, int End, bool IsCode);

/// <summary>A section of instructions, which may have data between them (constants, tables of jumps).</summary>
public sealed class MachineCodeSection
{
    internal MachineCodeSection(ElfSection section, IReadOnlyList<MachineCodeRange> ranges)
    {
        Section = section;
        Ranges = ranges;
    }

    public ElfSection Section { get; }

    /// <summary>What is code in it and what is data, from its start to its end.</summary>
    public IReadOnlyList<MachineCodeRange> Ranges { get; }

    /// <summary>Whether there is code at an offset: neither data, nor the end of the section.</summary>
    public bool IsCodeAt(ulong offset)
    {
        int low = 0, high = Ranges.Count - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            var range = Ranges[middle];
            if (offset < (ulong)range.Start)
            {
                high = middle - 1;
            }
            else if (offset >= (ulong)range.End)
            {
                low = middle + 1;
            }
            else
            {
                return range.IsCode;
            }
        }

        return false;
    }

    /// <summary>The instructions with their offsets. (Fewer bytes than one takes, at the end of a range, are none.)</summary>
    public IEnumerable<(int Offset, A64Instruction Instruction)> Instructions
    {
        get
        {
            foreach (var range in Ranges)
            {
                if (range.IsCode)
                {
                    for (int offset = range.Start; offset <= range.End - A64Instruction.Size; offset += A64Instruction.Size)
                    {
                        yield return (offset, new A64Instruction(BinaryPrimitives.ReadUInt32LittleEndian(Section.Data.Span[offset..])));
                    }
                }
            }
        }
    }
}

/// <summary>The code of an object: its sections of instructions, and the functions that are named in them.</summary>
public sealed class MachineCode
{
    private MachineCode(ElfObject source, IReadOnlyList<MachineCodeSection> sections, IReadOnlyList<ElfSymbol> functions)
    {
        Object = source;
        Sections = sections;
        Functions = functions;
    }

    public ElfObject Object { get; }

    public IReadOnlyList<MachineCodeSection> Sections { get; }

    /// <summary>
    /// The places in code that another object can name, or that the assembly says are functions, in the order of the
    /// symbols. One with several names is there once, by the first of them.
    /// </summary>
    public IReadOnlyList<ElfSymbol> Functions { get; }

    /// <summary>Finds the code in an object.</summary>
    /// <exception cref="ElfException">Code is at a place where the processor takes no instruction from.</exception>
    public static MachineCode Of(ElfObject source)
    {
        var marks = new Dictionary<ElfSection, List<(int Offset, bool IsCode)>>();
        foreach (var symbol in source.Symbols)
        {
            if (symbol.Section is { IsCode: true } section && MarkOf(symbol) is { } isCode && symbol.Value < section.Size)
            {
                if (!marks.TryGetValue(section, out var ofSection))
                {
                    marks.Add(section, ofSection = []);
                }

                ofSection.Add(((int)symbol.Value, isCode));
            }
        }

        var sections = new Dictionary<ElfSection, MachineCodeSection>();
        foreach (var section in source.Sections)
        {
            if (section.IsCode && section.Size > 0)
            {
                sections.Add(section, new MachineCodeSection(section, RangesOf(section, marks.GetValueOrDefault(section) ?? [])));
            }
        }

        // (a table between the functions may have a name that says nothing of it)
        var places = new HashSet<(ElfSection, ulong)>();
        bool IsFunction(ElfSymbol symbol) =>
            (symbol.Type == ElfSymbolType.Function || symbol is { Type: ElfSymbolType.None, Binding: not ElfBinding.Local }) &&
            symbol.Section is not null && sections.TryGetValue(symbol.Section, out var section) && section.IsCodeAt(symbol.Value);
        return new MachineCode(source, [.. sections.Values], [.. source.Symbols.Where(symbol => IsFunction(symbol) && places.Add((symbol.Section!, symbol.Value)))]);
    }

    /// <summary>
    /// What a mapping symbol says of the bytes from it on: true for <c>$x</c> (instructions), false for <c>$d</c> (data),
    /// null for any other symbol. (A period and anything else may follow.)
    /// </summary>
    private static bool? MarkOf(ElfSymbol symbol)
    {
        if (symbol.Binding != ElfBinding.Local || symbol.Name is not ['$', char kind, .. string rest] || rest is not ("" or ['.', ..]))
        {
            return null;
        }

        return kind switch
        {
            'x' => true,
            'd' => false,
            _ => null,
        };
    }

    private static List<MachineCodeRange> RangesOf(ElfSection section, List<(int Offset, bool IsCode)> marks)
    {
        // What comes before the first mark is code, and so is all of a section without any. Of two marks at one place the
        // later counts (OrderBy keeps their order)
        var ranges = new List<MachineCodeRange>();
        int start = 0;
        bool isCode = true;
        foreach (var mark in marks.OrderBy(static mark => mark.Offset))
        {
            if (mark.IsCode != isCode)
            {
                Close(mark.Offset);
                (start, isCode) = mark;
            }
        }

        Close((int)section.Size);
        return ranges;

        void Close(int end)
        {
            if (isCode && start % A64Instruction.Size != 0)
            {
                throw new ElfException($"{section.Name} has instructions at the offset {start}, which is no multiple of {A64Instruction.Size}");
            }

            if (end > start)
            {
                ranges.Add(new MachineCodeRange(start, end, isCode));
            }
        }
    }
}
