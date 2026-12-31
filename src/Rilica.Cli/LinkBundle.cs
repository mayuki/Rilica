using System.Text;
using Rilica.AArch64;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Cli;

/// <summary>
/// A link kept for later: everything a link was given, in one file. It is what a kernel's build leaves as
/// <c>vmlinux</c>: the compiler is run on it afterwards, and again whenever the compiler changes, without the
/// kernel's build tree.
/// </summary>
/// <remarks>
/// The file is an <c>ar</c> archive, so that the tools a build runs over its linker's output can read it. Its first
/// member, <c>rilica.link</c>, lists the link's options and inputs; <c>rilica.symbols</c> has the addresses the link
/// gave, as <c>nm</c> prints them; <c>rilica.script</c> is the linker script; the others are the objects.
/// </remarks>
internal static class LinkBundle
{
    public const string ManifestName = "rilica.link", SymbolsName = "rilica.symbols", ScriptMemberName = "rilica.script";
    private const string Header = "rilica-link 1";

    /// <summary>True when a file is a bundle: an archive whose first member is the manifest.</summary>
    public static bool IsBundle(string path)
    {
        Span<byte> start = stackalloc byte[8 + 16];
        using var file = File.OpenRead(path);
        return file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length &&
            start[..8].SequenceEqual("!<arch>\n"u8) &&
            start[8..].StartsWith(Encoding.ASCII.GetBytes(ManifestName + "/"));
    }

    public static void Write(string path, LinkRequest request, LinkedProgram program)
    {
        var manifest = new StringBuilder();
        manifest.Append(Header).Append('\n');
        if (request.SharedMemory)
        {
            manifest.Append("shared-memory\n");
        }

        if (request.MaxMemory is { } most)
        {
            manifest.Append("max-memory ").Append(most).Append('\n');
        }

        if (request.ExportAll)
        {
            manifest.Append("export-all\n");
        }

        // (always one of the two: a bundle that says nothing is of a version that left the objects out)
        manifest.Append(request.MachineCode == MachineCodeMode.Lift ? "machine-code lift\n" : "machine-code skip\n");

        if (request.MissingMachineCode == MissingMachineCode.Trap)
        {
            manifest.Append("machine-code-missing trap\n");
        }

        foreach (string export in request.Exports)
        {
            manifest.Append("export ").Append(export).Append('\n');
        }

        foreach (string export in request.ExportsIfDefined)
        {
            manifest.Append("export-if-defined ").Append(export).Append('\n');
        }

        if (request.Script is not null)
        {
            manifest.Append("script ").Append(request.ScriptName).Append('\n');
        }

        var members = new List<(string Name, ReadOnlyMemory<byte> Data)>();
        foreach (var input in request.Inputs)
        {
            manifest.Append("input ").Append(input.IsArchive ? "archive " : "object ").Append(input.WholeArchive ? "whole " : "lazy ").Append(input.Path).Append('\n');
            foreach (var member in input.Members)
            {
                string name = $"{members.Count}.o";
                manifest.Append("member ").Append(name).Append(' ').Append(member.Name).Append('\n');
                members.Add((name, member.Data));
            }
        }

        using var output = File.Create(path);
        output.Write("!<arch>\n"u8);
        WriteMember(output, ManifestName, Encoding.UTF8.GetBytes(manifest.ToString()));
        WriteMember(output, SymbolsName, Encoding.UTF8.GetBytes(SymbolMap(program)));
        if (request.Script is not null)
        {
            WriteMember(output, ScriptMemberName, Encoding.UTF8.GetBytes(request.Script));
        }

        foreach (var (name, data) in members)
        {
            WriteMember(output, name, data.Span);
        }
    }

    internal static void WriteMember(Stream output, string name, ReadOnlySpan<byte> data)
    {
        // name/, modification time, owner, group, mode, size, end: 16 + 12 + 6 + 6 + 8 + 10 + 2 characters
        string header = $"{name + "/",-16}{"0",-12}{"0",-6}{"0",-6}{"644",-8}{data.Length,-10}`\n";
        output.Write(Encoding.ASCII.GetBytes(header));
        output.Write(data);
        if ((data.Length & 1) != 0)
        {
            output.WriteByte((byte)'\n');
        }
    }

    public static LinkRequest Read(string path)
    {
        var members = Archive.Read(path).ToDictionary(static m => m.Name, static m => m.Data, StringComparer.Ordinal);
        string[] lines = Encoding.UTF8.GetString(members[ManifestName].Span).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || lines[0] != Header)
        {
            throw new LinkException($"{path}: a link bundle of a version this tool does not read ('{(lines.Length > 0 ? lines[0] : "")}')");
        }

        var request = new LinkRequest { MachineCode = MachineCodeMode.Skip };
        InputSource? input = null;
        foreach (string line in lines.Skip(1))
        {
            string[] words = line.Split(' ', 2);
            string rest = words.Length > 1 ? words[1] : "";
            switch (words[0])
            {
                case "shared-memory":
                    request.SharedMemory = true;
                    break;
                case "max-memory":
                    request.MaxMemory = long.Parse(rest, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "export-all":
                    request.ExportAll = true;
                    break;
                case "machine-code" when LinkRequest.TryParse(rest, out MachineCodeMode mode):
                    request.MachineCode = mode;
                    break;
                case "machine-code-missing" when LinkRequest.TryParse(rest, out MissingMachineCode missing):
                    request.MissingMachineCode = missing;
                    break;
                case "export":
                    request.Exports.Add(rest);
                    break;
                case "export-if-defined":
                    request.ExportsIfDefined.Add(rest);
                    break;
                case "script":
                    request.ScriptName = rest;
                    request.Script = Encoding.UTF8.GetString(members[ScriptMemberName].Span);
                    break;
                case "input":
                {
                    string[] parts = rest.Split(' ', 3);
                    input = new InputSource(parts[2], parts[0] == "archive", parts[1] == "whole", []);
                    request.Inputs.Add(input);
                    break;
                }

                case "member":
                {
                    string[] parts = rest.Split(' ', 2);
                    input!.Members.Add(new InputMember(parts[1], members[parts[0]]));
                    break;
                }

                default:
                    throw new LinkException($"{path}: the link bundle has a line this tool does not know: '{line}'");
            }
        }

        return request;
    }

    /// <summary>The symbol map of a bundle, as its text.</summary>
    public static string ReadSymbols(string path) =>
        Encoding.UTF8.GetString(Archive.Read(path).First(static m => m.Name == SymbolsName).Data.Span);

    /// <summary>
    /// The symbols of a linked program as <c>nm -n</c> prints them: an address, a letter for the kind, the name. Data
    /// has its address; a function has its number in the table of functions, or 0 when its address is not taken.
    /// </summary>
    public static string SymbolMap(LinkedProgram program)
    {
        var symbols = new List<(long Address, char Kind, string Name)>();
        foreach (var (name, address) in program.ScriptSymbols)
        {
            symbols.Add((address, 'A', name));
        }

        foreach (var (name, number) in program.FunctionSectionBounds)
        {
            symbols.Add((number, 'T', name));
        }

        foreach (var (name, definition) in program.Definitions)
        {
            switch (definition)
            {
                case GlobalVariable variable when program.TryGetSymbolAddress(name, out long address):
                    symbols.Add((address, variable.IsConstant ? 'R' : variable.Initializer is ConstantZero ? 'B' : 'D', name));
                    break;
                case Function function when program.ResolveFunction(function) is { } target:
                    symbols.Add((target.TableIndex, 'T', name));
                    break;
                case GlobalAlias when program.TryGetSymbolAddress(name, out long address):
                    symbols.Add((address, 'D', name));
                    break;
            }
        }

        symbols.Sort(static (a, b) => a.Address != b.Address ? a.Address.CompareTo(b.Address) : string.CompareOrdinal(a.Name, b.Name));
        var text = new StringBuilder();
        foreach (var (address, kind, name) in symbols)
        {
            text.Append(address.ToString("x16")).Append(' ').Append(kind).Append(' ').Append(name).Append('\n');
        }

        return text.ToString();
    }
}
