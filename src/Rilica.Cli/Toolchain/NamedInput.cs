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

        if (source is { IsArchive: false, Members: [var single] } && ProblemOf(single.Data) is { } problem)
        {
            throw new ToolchainException($"{path}{problem}");
        }

        // (of a whole archive every object is named. Others may have objects for more than one processor)
        if (wholeArchive && source.IsArchive && source.Members.Find(static member => ElfObject.Identify(member.Data.Span) is { IsAArch64Object: false }) is { } other)
        {
            throw new ToolchainException($"{other.Name}{ProblemOf(other.Data)}");
        }

        // (the link leaves them out one by one, and what the program lacks without them would be told as undefined symbols)
        if (source.IsArchive && source.Members.Count > 0 &&
            source.Members.TrueForAll(static member => ElfObject.Identify(member.Data.Span) is { IsAArch64Object: false }))
        {
            throw new ToolchainException($"{path} has no object for {Sysroot.Target}: {source.Members[0].Name}{ProblemOf(source.Members[0].Data)}");
        }

        // (a table of symbols by the name that Apple's tools give it, and no object. An archive can be empty by right: on macOS, that of
        // LLVM's ar has a table too, whose name is __.SYMDEF alone)
        if (source is { IsArchive: true, Members: [] } && source.ArchiveData.Span.IndexOf("__.SYMDEF SORTED"u8) >= 0)
        {
            throw new ToolchainException(
                $"{path} is empty: the ar and the libtool of macOS leave out objects that are not for macOS. Make it with the ar of `rilica env` or `rilica make`, or with llvm-ar");
        }

        return source;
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

        // (before IR is looked for, whose text may begin in any way)
        return
            Launcher.IsOne(data.Span) ? " is a script that starts a program which rilica made, and no object" :
            IsLinkerScript(data.Span) ? " is a linker script, which cannot be linked: give the libraries that it names as archives (libNAME.a)" :
            InputFiles.IsIR(data.Span) ? null :
            ": unknown file type";
    }

    /// <summary>
    /// Whether a file is a script that stands for a library, as the <c>libc.so</c> of glibc's development files. The linkers for
    /// ELF take every text for one: here it is what such a file has in it.
    /// </summary>
    private static bool IsLinkerScript(ReadOnlySpan<byte> data)
    {
        var text = data.TrimStart(" \t\r\n"u8);
        return text.StartsWith("GROUP"u8) || text.StartsWith("INPUT"u8) || text.StartsWith("OUTPUT_FORMAT"u8) || text.StartsWith("SECTIONS"u8) ||
            (text.StartsWith("/*"u8) && (text.IndexOf("GROUP"u8) >= 0 || text.IndexOf("INPUT"u8) >= 0));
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
