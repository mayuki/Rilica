using System.Text;
using Rilica.Linker;

namespace Rilica.Cli;

/// <summary>What <c>ld -r</c> makes: several objects in one file, which a link takes as one, all or none.</summary>
/// <remarks>
/// The file is an <c>ar</c> archive whose first member, <c>rilica.object</c>, has the names of the others. The objects are not
/// linked into one module: some may be of machine code, and the C compiler, whose tools read the file too, can be older than
/// the LLVM here, which writes bitcode that they do not know.
/// </remarks>
internal static class JoinedObjects
{
    private const string ManifestName = "rilica.object", Header = "rilica-object 1";

    /// <summary>What such a file begins with.</summary>
    private static readonly byte[] s_start = Encoding.ASCII.GetBytes($"!<arch>\n{ManifestName}/");

    public static bool IsOne(ReadOnlySpan<byte> data) => data.StartsWith(s_start);

    public static void Write(string path, IEnumerable<InputMember> objects)
    {
        var members = objects.ToList();
        using var output = File.Create(path);
        output.Write("!<arch>\n"u8);
        LinkBundle.WriteMember(output, ManifestName, Encoding.UTF8.GetBytes(string.Concat(members.Select(static member => $"{member.Name}\n").Prepend($"{Header}\n"))));
        for (int i = 0; i < members.Count; i++)
        {
            LinkBundle.WriteMember(output, $"{i}.o", members[i].Data.Span);
        }
    }

    /// <summary>Reads the objects, with the names that they had.</summary>
    /// <exception cref="LinkException">Another version of Rilica has written the file.</exception>
    public static List<InputMember> Read(ReadOnlyMemory<byte> data, string path)
    {
        var members = Archive.Read(data, path);
        string[] lines = Encoding.UTF8.GetString(members[0].Data.Span).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines is [Header, .. var names] && names.Length == members.Count - 1
            ? [.. names.Zip(members.Skip(1), (name, member) => new InputMember(name, member.Data))]
            : throw new LinkException($"{path} was made by another version of `rilica ld.lld -r`: make it again");
    }
}
