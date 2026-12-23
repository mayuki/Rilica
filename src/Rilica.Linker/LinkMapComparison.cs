using System.Globalization;

namespace Rilica.Linker;

/// <summary>A line of a linker's map that has an address: a piece of data (a module's section) or a symbol in one.</summary>
public readonly record struct MapEntry(long Address, long Size, string Module, string Name);

/// <summary>
/// The data of a linker's map as it is read back from the file: <see cref="LinkMap"/>'s own, or wasm-ld's
/// (<c>-Map</c>), which has the same columns. What has no address there (the sections of a WebAssembly module, the
/// functions of its code) is not data and is left out.
/// </summary>
public sealed class ReadMap
{
    /// <summary>The pieces of data, in the order of the file: <see cref="MapEntry.Name"/> is the section.</summary>
    public List<MapEntry> Pieces { get; } = [];

    /// <summary>The symbols, in the order of the file, each with the module of the piece it is in.</summary>
    public List<MapEntry> Symbols { get; } = [];

    public static ReadMap Read(TextReader reader)
    {
        var map = new ReadMap();
        string? module = null;
        while (reader.ReadLine() is { } line)
        {
            // (the table of functions that follows the data in a map of Rilica's)
            if (line.TrimStart().StartsWith("Table Function", StringComparison.Ordinal))
            {
                break;
            }

            if (!TryReadLine(line, out long address, out long size, out int level, out string text))
            {
                continue;
            }

            if (level == 0)
            {
                // An output section: the pieces under it say where they are themselves
                module = null;
            }
            else if (level == 1 && text.EndsWith(')') && text.LastIndexOf(":(", StringComparison.Ordinal) is var at and > 0)
            {
                module = ModuleName(text[..at]);
                map.Pieces.Add(new MapEntry(address, size, module, text[(at + 2)..^1]));
            }
            else if (level == 2 && module is not null)
            {
                map.Symbols.Add(new MapEntry(address, size, module, text));
            }
        }

        return map;
    }

    /// <summary>
    /// An archive that is named by a path is known by its file's name: two builds of a program keep the archives
    /// they make in directories of their own.
    /// </summary>
    private static string ModuleName(string name)
    {
        int member = name.IndexOf('(');
        int directory = member < 0 ? -1 : name.LastIndexOf('/', member);
        return name.StartsWith('/') && directory >= 0 ? name[(directory + 1)..] : name;
    }

    /// <summary>Address, offset in the file, size, then the text, eight columns deeper for each level. False for a line without an address.</summary>
    private static bool TryReadLine(string line, out long address, out long size, out int level, out string text)
    {
        address = size = 0;
        level = 0;
        text = "";
        var rest = line.AsSpan();
        Span<Range> columns = stackalloc Range[4];
        if (rest.Split(columns, ' ', StringSplitOptions.RemoveEmptyEntries) < 4 ||
            !long.TryParse(rest[columns[0]], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address) ||
            !long.TryParse(rest[columns[2]], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out size))
        {
            return false;
        }

        // One space follows the size; what comes then is the indentation
        int start = columns[2].End.GetOffset(rest.Length) + 1;
        int first = start;
        while (first < rest.Length && rest[first] == ' ')
        {
            first++;
        }

        level = (first - start) / 8;
        text = rest[first..].TrimEnd().ToString();
        return text.Length > 0;
    }
}

/// <summary>
/// Two maps of one program, of two linkers: whether every piece of data and every symbol that both list is at the
/// same address. Pieces are known by their module and section, symbols by their module and name.
/// </summary>
public sealed class LinkMapComparison
{
    private const int Listed = 20;

    private readonly List<string> _piecesThatDiffer = [];
    private readonly List<string> _symbolsThatDiffer = [];

    public int PiecesInBoth { get; private set; }
    public int PiecesSame { get; private set; }
    public int PiecesElsewhere { get; private set; }
    public int PiecesOfAnotherSize { get; private set; }
    public List<MapEntry> PiecesOnlyHere { get; } = [];
    public List<MapEntry> PiecesOnlyThere { get; } = [];

    public int SymbolsInBoth { get; private set; }
    public int SymbolsSame { get; private set; }
    public int SymbolsElsewhere { get; private set; }
    public List<MapEntry> SymbolsOnlyHere { get; } = [];
    public List<MapEntry> SymbolsOnlyThere { get; } = [];

    /// <summary>
    /// Whether the two layouts are one: what both list is at the same address with the same size, and neither has a
    /// piece with a size that the other lacks. A piece without a size, and a name that only one of the linkers
    /// lists (a label of a file of assembly, a private name), take no place and are no difference.
    /// </summary>
    public bool Agrees =>
        PiecesElsewhere == 0 && PiecesOfAnotherSize == 0 && SymbolsElsewhere == 0 &&
        !PiecesOnlyHere.Exists(static piece => piece.Size > 0) && !PiecesOnlyThere.Exists(static piece => piece.Size > 0);

    public static LinkMapComparison Compare(ReadMap here, ReadMap there)
    {
        var comparison = new LinkMapComparison();

        var (pieces, onlyHere, onlyThere) = Pair(here.Pieces, there.Pieces);
        comparison.PiecesOnlyHere.AddRange(onlyHere);
        comparison.PiecesOnlyThere.AddRange(onlyThere);
        comparison.PiecesInBoth = pieces.Count;
        foreach (var (ours, theirs) in pieces)
        {
            if (ours.Size != theirs.Size)
            {
                comparison.PiecesOfAnotherSize++;
                comparison._piecesThatDiffer.Add($"{ours.Module}:({ours.Name}): {ours.Size:x} bytes here, {theirs.Size:x} there");
            }
            else if (ours.Address != theirs.Address)
            {
                comparison.PiecesElsewhere++;
                comparison._piecesThatDiffer.Add($"{ours.Module}:({ours.Name}): {ours.Address:x} here, {theirs.Address:x} there");
            }
            else
            {
                comparison.PiecesSame++;
            }
        }

        var (symbols, symbolsOnlyHere, symbolsOnlyThere) = Pair(here.Symbols, there.Symbols);
        comparison.SymbolsOnlyHere.AddRange(symbolsOnlyHere);
        comparison.SymbolsOnlyThere.AddRange(symbolsOnlyThere);
        comparison.SymbolsInBoth = symbols.Count;
        foreach (var (ours, theirs) in symbols)
        {
            if (ours.Address != theirs.Address)
            {
                comparison.SymbolsElsewhere++;
                comparison._symbolsThatDiffer.Add($"{ours.Name} of {ours.Module}: {ours.Address:x} here, {theirs.Address:x} there");
            }
            else
            {
                comparison.SymbolsSame++;
            }
        }

        return comparison;
    }

    /// <summary>
    /// The entries of two maps that are of one module and one name, in the order of the first map; a module that has
    /// several of a name has them paired in their order.
    /// </summary>
    private static (List<(MapEntry Here, MapEntry There)> Both, List<MapEntry> OnlyHere, List<MapEntry> OnlyThere) Pair(
        List<MapEntry> here, List<MapEntry> there)
    {
        var others = new Dictionary<(string, string), Queue<MapEntry>>();
        foreach (var entry in there)
        {
            if (!others.TryGetValue((entry.Module, entry.Name), out var queue))
            {
                others[(entry.Module, entry.Name)] = queue = new Queue<MapEntry>();
            }

            queue.Enqueue(entry);
        }

        var both = new List<(MapEntry, MapEntry)>();
        var onlyHere = new List<MapEntry>();
        foreach (var entry in here)
        {
            if (others.TryGetValue((entry.Module, entry.Name), out var queue) && queue.TryDequeue(out var other))
            {
                both.Add((entry, other));
            }
            else
            {
                onlyHere.Add(entry);
            }
        }

        // What is left, in the order of the second map
        var left = new HashSet<MapEntry>(others.Values.SelectMany(static queue => queue));
        return (both, onlyHere, [.. there.Where(left.Contains)]);
    }

    public void Write(TextWriter writer)
    {
        writer.Write(string.Create(
            CultureInfo.InvariantCulture,
            $"pieces of data in both: {PiecesInBoth}; at the same address with the same size: {PiecesSame}, at another address: {PiecesElsewhere}, of another size: {PiecesOfAnotherSize}\n"));
        List(writer, _piecesThatDiffer);
        Only(writer, "only here", PiecesOnlyHere);
        Only(writer, "only there", PiecesOnlyThere);

        writer.Write(string.Create(
            CultureInfo.InvariantCulture,
            $"symbols in both: {SymbolsInBoth}; at the same address: {SymbolsSame}, at another: {SymbolsElsewhere}\n"));
        List(writer, _symbolsThatDiffer);
        Only(writer, "only here", SymbolsOnlyHere);
        Only(writer, "only there", SymbolsOnlyThere);
        writer.Write(Agrees ? "the two layouts are the same\n" : "the two layouts differ\n");
    }

    private static void Only(TextWriter writer, string where, List<MapEntry> entries)
    {
        writer.Write(string.Create(CultureInfo.InvariantCulture, $"  {where}: {entries.Count}\n"));
        List(writer, [.. entries.Select(static entry => $"{entry.Module}:({entry.Name}) at {entry.Address:x}, {entry.Size:x} bytes")]);
    }

    private static void List(TextWriter writer, List<string> lines)
    {
        foreach (string line in lines.Take(Listed))
        {
            writer.Write($"    {line}\n");
        }

        if (lines.Count > Listed)
        {
            writer.Write(string.Create(CultureInfo.InvariantCulture, $"    ... and {lines.Count - Listed} more\n"));
        }
    }
}
