using System.Globalization;
using System.Text;

namespace Rilica.Linker;

/// <summary>A member of an archive: its name and its content.</summary>
public sealed record ArchiveMember(string Name, ReadOnlyMemory<byte> Data);

/// <summary>
/// Reads <c>ar</c> archives of the GNU format as <c>llvm-ar</c> writes them, thin archives included: Kbuild makes thin
/// ones, whose members are the names of files beside the archive. Those of the BSD format are read too, which the
/// <c>ar</c> of macOS writes whatever the members are.
/// </summary>
public static class Archive
{
    private const string Magic = "!<arch>\n";
    private const string ThinMagic = "!<thin>\n";
    private const int HeaderSize = 60;

    /// <summary>What a member's name is in the BSD format when the member begins with it: the prefix, and the name's length.</summary>
    private const string BsdNamePrefix = "#1/";

    public static bool IsArchive(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && (data[..8].SequenceEqual("!<arch>\n"u8) || data[..8].SequenceEqual("!<thin>\n"u8));

    /// <summary>Reads the members of an archive, in the archive's order.</summary>
    /// <param name="path">The archive. The files of a thin archive are found relative to its directory.</param>
    public static List<ArchiveMember> Read(string path) => Read(File.ReadAllBytes(path), path);

    public static List<ArchiveMember> Read(ReadOnlyMemory<byte> archive, string path)
    {
        var data = archive.Span;
        if (!IsArchive(data))
        {
            throw new LinkException($"{path}: not an archive");
        }

        bool thin = data[..8].SequenceEqual("!<thin>\n"u8);
        string directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        var members = new List<ArchiveMember>();
        ReadOnlySpan<byte> longNames = default;

        int position = 8;
        while (position + HeaderSize <= data.Length)
        {
            var header = data.Slice(position, HeaderSize);
            if (header[58] != (byte)'`' || header[59] != (byte)'\n' ||
                !long.TryParse(Encoding.ASCII.GetString(header.Slice(48, 10)).Trim(' '), NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                throw new LinkException($"{path}: a member's header is damaged at offset {position}");
            }

            string name = Encoding.ASCII.GetString(header[..16]).TrimEnd(' ');
            int start = position;
            position += HeaderSize;

            // The symbol table and the table of long names are stored in a thin archive too
            bool isSpecial = name is "/" or "//" or "/SYM64/" || IsBsdSymbolTable(name);
            bool hasData = !thin || isSpecial;
            if (hasData && size > data.Length - position)
            {
                throw new LinkException($"{path}: the archive ends within the member at offset {start}");
            }

            ReadOnlyMemory<byte> content = hasData ? archive.Slice(position, checked((int)size)) : default;

            bool isBsdName = !thin && name.StartsWith(BsdNamePrefix, StringComparison.Ordinal);
            if (isBsdName)
            {
                (name, content) = TakeBsdName(name, content) ??
                    throw new LinkException($"{path}: a member's name is damaged at offset {start}");
                isSpecial = IsBsdSymbolTable(name);
            }

            if (name == "//")
            {
                longNames = content.Span;
            }
            else if (!isSpecial)
            {
                string memberName = isBsdName ? name : ResolveName(name, longNames, path);
                if (thin)
                {
                    string file = Path.IsPathRooted(memberName) ? memberName : Path.Combine(directory, memberName);
                    members.Add(new ArchiveMember(memberName, File.ReadAllBytes(file)));
                }
                else
                {
                    members.Add(new ArchiveMember(memberName, content));
                }
            }

            if (hasData)
            {
                // Members begin at even offsets
                position += checked((int)size);
                position += position & 1;
            }
        }

        return members;
    }

    /// <summary><c>__.SYMDEF</c>, <c>__.SYMDEF SORTED</c> and <c>__.SYMDEF_64</c>.</summary>
    private static bool IsBsdSymbolTable(string name) => name.StartsWith("__.SYMDEF", StringComparison.Ordinal);

    /// <summary>Takes the name from the beginning of a member: the name, and what the member is without it.</summary>
    private static (string Name, ReadOnlyMemory<byte> Content)? TakeBsdName(string name, ReadOnlyMemory<byte> content)
    {
        if (!int.TryParse(name.AsSpan(BsdNamePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
            length > content.Length)
        {
            return null;
        }

        // (filled up with zeros, for the content to be aligned)
        return (Encoding.UTF8.GetString(content.Span[..length].TrimEnd((byte)0)), content[length..]);
    }

    private static string ResolveName(string name, ReadOnlySpan<byte> longNames, string path)
    {
        // "/123": the name is at that offset of the table of long names, ended by "/\n"
        if (name.Length > 1 && name[0] == '/' && char.IsAsciiDigit(name[1]))
        {
            if (!int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int offset) || offset >= longNames.Length)
            {
                throw new LinkException($"{path}: a member's name is outside the table of names");
            }

            var rest = longNames[offset..];
            int end = rest.IndexOf((byte)'\n');
            if (end < 0)
            {
                end = rest.Length;
            }

            if (end > 0 && rest[end - 1] == (byte)'/')
            {
                end--;
            }

            return Encoding.UTF8.GetString(rest[..end]);
        }

        return name.EndsWith('/') ? name[..^1] : name;
    }
}

/// <summary>Thrown when a program cannot be linked.</summary>
public class LinkException(string message) : Exception(message)
{
    /// <summary>Whether all of it is of objects of machine code, so that the program might be linked without them.</summary>
    public bool IsOfMachineCode { get; init; }

    /// <summary>Whether it is that nothing defines what the program uses.</summary>
    public bool IsOfUndefinedSymbols { get; init; }
}
