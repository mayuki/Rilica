using System.Reflection.PortableExecutable;
using Rilica.AArch64;
using Rilica.Wasm;

namespace Rilica.Cli.Toolchain;

/// <summary>A file that a command line names as an input.</summary>
internal static class NamedInput
{
    /// <summary>Reads an input, and refuses one that no program can be linked with.</summary>
    /// <remarks>
    /// The link leaves such a file out with a warning, since archives have members of which nothing is needed. A file that is
    /// named is needed: what the program lacks without it would be told as symbols that nothing defines.
    /// </remarks>
    /// <exception cref="ToolchainException">There is no such file, or it is none to link.</exception>
    public static InputSource Read(string path, bool wholeArchive)
    {
        InputSource source;
        try
        {
            source = InputSource.Read(path, wholeArchive);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // (a thin archive has the names of its members alone)
            throw new ToolchainException(File.Exists(path)
                ? $"cannot open a member of the thin archive {path}: {e.Message}"
                : $"cannot open {path}: No such file or directory");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolchainException($"cannot open {path}: {e.Message}");
        }

        return !source.IsArchive && ProblemOf(source.Members[0].Data) is { } problem
            ? throw new ToolchainException($"{path}{problem}")
            : source;
    }

    /// <summary>Why a file cannot be linked, as a message goes on after its name; null for one that may be.</summary>
    private static string? ProblemOf(ReadOnlyMemory<byte> data)
    {
        if (IsDotnetAssembly(data))
        {
            return " is a .NET assembly and cannot be linked into a C program: give the library for the target as an archive (libNAME.a)";
        }

        if (WasmObjectReader.IsWasm(data.Span))
        {
            return $" is an object of WebAssembly: this linker is for {Sysroot.Target}";
        }

        if (ElfObject.Identify(data.Span) is { } identity)
        {
            return identity switch
            {
                { IsAArch64Object: true } => null,
                { Kind: ElfKind.Relocatable } => $" is {identity}: this linker is for {Sysroot.Target}",
                _ => $" is {identity}, which cannot be linked: give the library as an archive (libNAME.a)",
            };
        }

        return InputFiles.IsIR(data.Span) ? null : ": unknown file type";
    }

    /// <summary>Whether a file is an assembly of .NET, whatever its name is.</summary>
    public static bool IsDotnetAssembly(ReadOnlyMemory<byte> data)
    {
        if (!data.Span.StartsWith("MZ"u8))
        {
            return false;
        }

        try
        {
            using var image = new PEReader([.. data.Span]);
            return image.HasMetadata;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
