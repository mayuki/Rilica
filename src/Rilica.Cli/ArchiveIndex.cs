using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Rilica.Linker;
using Rilica.Llvm;
using Candidate = Rilica.Linker.Linker.ArchiveCandidate;

namespace Rilica.Cli;

/// <summary>An optional index made at sysroot build time. Member identity is its position, so names can repeat.</summary>
internal sealed record ArchiveIndex(string TargetTriple, List<Candidate> Members)
{
    public int LoadedCount => Members.Count(static member => member.IsLoaded);

    private const string Suffix = ".rilica-index";
    // Change this when the format, the bitcode reader or the linker's definition rules change.
    private const string Format = "Rilica-archive-v1-linux-lift";
    private const int MaxBytes = 16 * 1024 * 1024;
    private const int DigestBytes = SHA256.HashSizeInBytes;

    private static bool CanIndex(InputSource source) =>
        !source.WholeArchive && !source.ArchiveData.IsEmpty && source.Members.Count > 0 &&
        source.Members.TrueForAll(static member => ModuleLoader.IsBitcode(member.Data.Span));

    public static void Create(string path)
    {
        var source = InputSource.Read(path, wholeArchive: false);
        if (!CanIndex(source))
        {
            throw new LinkException("expected a non-empty regular archive containing only bitcode");
        }

        var assembly = new AssemblyOptions(Compiler.Compiler.IsCompiled, HasModuleLevel: true);
        var modules = InputFiles.Load([source], machineCode: MachineCodeMode.Lift, assembly: assembly)[0].Modules;
        if (modules.Count != source.Members.Count || modules.Any(static m => ProgramTargets.Of(m.TargetTriple) != ProgramTarget.AArch64Linux))
        {
            throw new LinkException("all members must target AArch64 Linux");
        }

        // The archive digest detects stale entries. The footer checks the metadata before decoding strings.
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true);
        writer.Write(Format);
        writer.Write(SHA256.HashData(source.ArchiveData.Span));
        writer.Write(modules[0].TargetTriple);
        writer.Write(modules.Count);
        foreach (var module in modules)
        {
            var member = new Candidate(module);
            writer.Write((int?)member.Model ?? -1);
            var definitions = member.Definitions.ToArray();
            writer.Write(definitions.Length);
            foreach (string name in definitions)
            {
                writer.Write(name);
            }
        }

        if (data.Length + DigestBytes > MaxBytes)
        {
            throw new LinkException("the index would exceed 16 MiB");
        }

        writer.Write(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
        string destination = path + Suffix;
        string temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, data.GetBuffer().AsSpan(0, (int)data.Length));
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static InputSource TryAttach(InputSource source, AssemblyOptions assembly, bool withRecords, ILogger logger)
    {
        string path = source.Path + Suffix;
        if (source.WholeArchive || source.ArchiveData.IsEmpty || !File.Exists(path) || !CanIndex(source))
        {
            return source;
        }

        try
        {
            using var file = File.OpenRead(path);
            long size = file.Length;
            if (size is <= DigestBytes or > MaxBytes)
            {
                throw new InvalidDataException("invalid size");
            }

            byte[] data = new byte[(int)size];
            file.ReadExactly(data);
            int length = data.Length - DigestBytes;
            if (!data.AsSpan(length).SequenceEqual(SHA256.HashData(data.AsSpan(0, length))))
            {
                throw new InvalidDataException("checksum mismatch");
            }

            using var stream = new MemoryStream(data, 0, length, writable: false);
            using var reader = new BinaryReader(stream);
            if (reader.ReadString() != Format ||
                !reader.ReadBytes(DigestBytes).AsSpan().SequenceEqual(SHA256.HashData(source.ArchiveData.Span)))
            {
                throw new InvalidDataException("version or archive mismatch");
            }

            string triple = reader.ReadString();
            if (ProgramTargets.Of(triple) != ProgramTarget.AArch64Linux || reader.ReadInt32() != source.Members.Count)
            {
                throw new InvalidDataException("target or member count mismatch");
            }

            var candidates = new List<Candidate>(source.Members.Count);
            foreach (var member in source.Members)
            {
                int model = reader.ReadInt32();
                int count = reader.ReadInt32();
                if ((model != -1 && !Enum.IsDefined((AddressModel)model)) || count < 0 || count > stream.Length - stream.Position)
                {
                    throw new InvalidDataException("invalid member");
                }

                var names = new List<string>();
                for (int i = 0; i < count; i++)
                {
                    names.Add(reader.ReadString());
                }

                candidates.Add(new Candidate(model == -1 ? null : (AddressModel)model, names,
                    () => InputFiles.ReadIR(member, assembly, withRecords)));
            }

            if (stream.Position != stream.Length)
            {
                throw new InvalidDataException("unexpected trailing data");
            }

            return source with { Index = new ArchiveIndex(triple, candidates) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException)
        {
            logger.LogInformation("Ignoring {Index}: {Reason}", path, e.Message);
            return source;
        }
    }
}
