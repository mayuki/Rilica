using System.Globalization;
using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// Writes what a link placed where, as a linker's map file: every output section of the script, under it every
/// piece of data with the module it came from, and under that the piece's symbols; then the table of functions.
/// The data's part has the columns of wasm-ld's map (<c>-Map</c>), so that the two can be compared line by line:
/// the same objects linked by both give the same lines, apart from the offsets in a file that only wasm-ld's has.
/// </summary>
public static class LinkMap
{
    public static void Write(LinkedProgram program, TextWriter writer)
    {
        writer.Write("    Addr      Off     Size Out     In      Symbol\n");
        var byOutput = program.Chunks.ToLookup(static chunk => chunk.Output, StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in program.OutputSections)
        {
            Line(writer, section.Address, section.Size, 0, section.Name);

            // A script may give two output sections one name: the chunks are listed under the first
            if (!written.Add(section.Name))
            {
                continue;
            }

            foreach (var chunk in byOutput[section.Name])
            {
                Line(writer, chunk.Address, chunk.Size, 1, $"{chunk.Module.Name}:({chunk.Section})");
                foreach (var member in chunk.Members)
                {
                    // A definition that lost to another of its name has its place, but the name is the other's
                    if (member.Variable.Resolved == member.Variable)
                    {
                        Line(writer, member.Address, member.Variable.ValueType.Size, 2, SymbolName(member.Variable));
                    }
                }
            }
        }

        writer.Write("\n   Table Function\n");
        for (int index = 1; index < program.Table.Count; index++)
        {
            if (program.Table[index] is not { } target)
            {
                continue;
            }

            string name = target switch
            {
                DefinedFunction defined => $"{defined.Function.Parent.Name}:({defined.Name})",
                ImportedFunction imported => $"<import>:({imported.ImportModule}.{imported.ImportName})",
                _ => "-",
            };
            writer.Write(string.Create(CultureInfo.InvariantCulture, $"{index,8} {name}\n"));
        }
    }

    /// <summary>The name a variable has in an object's symbol table: a private one has the assembler's prefix for local labels.</summary>
    public static string SymbolName(GlobalVariable variable) =>
        variable.Linkage == Linkage.Private ? ".L" + variable.Name : variable.Name ?? "";

    private static void Line(TextWriter writer, long address, long size, int level, string text)
    {
        writer.Write(string.Create(CultureInfo.InvariantCulture, $"{address,8:x} {"-",8} {size,8:x} "));
        writer.Write(new string(' ', 8 * level));
        writer.Write(text);
        writer.Write('\n');
    }
}
