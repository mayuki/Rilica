namespace Rilica.AArch64;

/// <summary>
/// Reads the exception tables of machine code (the "LSDA" of the Itanium C++ ABI, in <c>.gcc_except_table</c>), which map
/// the calls of a function to its landing pads.
/// </summary>
internal static class ExceptionTable
{
    private const byte Omitted = 0xFF, UnsignedLeb128 = 0x01;
    private const int Alignment = 4;

    /// <summary>
    /// Whether every landing pad of a section has a filter without types and nothing else: no exception may pass its function
    /// (Rust's <c>extern "C"</c>, and <c>throw()</c> before C++17). Also false for a table of an unusual form.
    /// </summary>
    public static bool HasOnlyEmptyFilters(ElfSection section)
    {
        // (a relocation is the address of a type that a pad catches)
        if (section.Relocations.Count > 0)
        {
            return false;
        }

        // The section holds the tables of several functions in a row, without an index of where each one begins
        var data = section.Data.Span;
        for (int at = 0; at < data.Length; at = (at + Alignment - 1) & -Alignment)
        {
            if (!SkipTable(data, ref at))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SkipTable(ReadOnlySpan<byte> data, ref int at)
    {
        // A table without a type table has no filters either, so its pads are of another kind
        if (data[at..] is not [Omitted, not Omitted, ..])
        {
            return false;
        }

        at += 2;
        if (!TryRead(data, ref at, out int toLists))
        {
            return false;
        }

        long lists = (long)at + toLists;
        if (at >= data.Length || data[at++] != UnsignedLeb128 || !TryRead(data, ref at, out int size) || (long)at + size > lists || lists >= data.Length)
        {
            return false;
        }

        int actions = at + size;
        while (at < actions)
        {
            if (!TryRead(data, ref at, out _) || !TryRead(data, ref at, out _) || !TryRead(data, ref at, out int pad) || !TryRead(data, ref at, out int action) || at > actions)
            {
                return false;
            }

            // The filter at the start of the filter lists, with no further action
            const byte first = 0x7F;
            if (pad != 0 && (action == 0 || (long)actions + action >= lists || data[(actions + action - 1)..] is not [first, 0, ..]))
            {
                return false;
            }
        }

        // An empty filter: no exception may pass
        at = (int)lists + 1;
        return data[(int)lists] == 0;
    }

    /// <summary>Reads a ULEB128 number of up to 28 bits, which is enough for any table of a reasonable size.</summary>
    private static bool TryRead(ReadOnlySpan<byte> data, ref int at, out int value)
    {
        value = 0;
        for (int shift = 0; shift <= 21 && at < data.Length; shift += 7)
        {
            byte part = data[at++];
            value |= (part & 0x7F) << shift;
            if (part < 0x80)
            {
                return true;
            }
        }

        return false;
    }
}
