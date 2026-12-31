namespace Rilica.Cli.Toolchain;

/// <summary>What a command line of GNU ld links, found and read.</summary>
/// <param name="Sources">The inputs in their order, with the start file of the C library before them.</param>
/// <param name="HasStartFile">Whether the command line has the start file of a program.</param>
/// <param name="HasCLibrary">Whether it has the C library.</param>
internal sealed record GnuLdInputs(List<InputSource> Sources, bool HasStartFile, bool HasCLibrary)
{
    /// <summary>Finds and reads the inputs.</summary>
    /// <remarks>
    /// clang leaves the start files or <c>-lc</c> out where it is told to (<c>-nostdlib</c> and others): what is not on the
    /// command line is not added here.
    /// </remarks>
    /// <exception cref="ToolchainException">One is not there, or is nothing to link.</exception>
    public static GnuLdInputs Read(GnuLdArguments arguments, Sysroot sysroot)
    {
        var search = new LibrarySearch(arguments, sysroot);
        var inputs = new List<(string Path, bool WholeArchive)>();
        bool hasStartFile = false;
        foreach (var input in arguments.Inputs)
        {
            if (input.IsLibrary)
            {
                inputs.AddRange(search.Find(input.Name).Select(path => (path, input.WholeArchive)));
            }
            else if (KindOf(input.Name, sysroot) is { } kind)
            {
                hasStartFile |= kind == ToolchainFile.Start;
            }
            else
            {
                inputs.Add((input.Name, input.WholeArchive));
            }
        }

        var sources = new List<InputSource>();
        if (hasStartFile)
        {
            sources.Add(NamedInput.Read(sysroot.PathOf("crt1.o"), wholeArchive: false));
        }

        // An archive that is named again has nothing new, unless it is to be linked whole there
        var archives = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (path, wholeArchive) in inputs)
        {
            string file = RealPathOf(path);
            if (archives.TryGetValue(file, out int known))
            {
                if (wholeArchive)
                {
                    sources[known] = sources[known] with { WholeArchive = true };
                }

                continue;
            }

            var source = NamedInput.Read(path, wholeArchive);
            if (source.IsArchive)
            {
                archives.Add(file, sources.Count);
            }

            sources.Add(source);
        }

        return new GnuLdInputs(sources, hasStartFile, search.HasFoundCLibrary);
    }

    /// <summary>A file that the compiler's driver adds to a program's own.</summary>
    private enum ToolchainFile
    {
        /// <summary>What a program begins with, for which the sysroot has one.</summary>
        Start,

        /// <summary>One that has nothing for a program here: the ends of functions in machine code, or the compiler's own functions.</summary>
        None,
    }

    /// <summary>Which file of the compiler's or of the C library's an input is, or null for one of the user's.</summary>
    private static ToolchainFile? KindOf(string path, Sysroot sysroot)
    {
        string name = Path.GetFileName(path);
        if (new Glob("crtbegin*.o").Matches(name) || new Glob("crtend*.o").Matches(name) ||
            new Glob("clang_rt.crtbegin*.o").Matches(name) || new Glob("clang_rt.crtend*.o").Matches(name) ||
            new Glob("libclang_rt.*.a").Matches(name))
        {
            return ToolchainFile.None;
        }

        // By the names alone, a program's own start would go: clang gives the bare name only where the sysroot has no such file
        return name is "crt1.o" or "Scrt1.o" or "rcrt1.o" or "gcrt1.o" or "crti.o" or "crtn.o" &&
            ((path == name && !File.Exists(path)) || RealPathOf(Path.GetDirectoryName(Path.GetFullPath(path))!) == RealPathOf(Path.Combine(sysroot.Directory, "lib")))
            ? name is "crti.o" or "crtn.o" ? ToolchainFile.None : ToolchainFile.Start
            : null;
    }

    /// <summary>The path of a file or of a directory where it is, if the last part of a path is a symbolic link.</summary>
    private static string RealPathOf(string path)
    {
        path = Path.GetFullPath(path);
        try
        {
            FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return Path.TrimEndingDirectorySeparator(entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path);
        }
        catch (IOException)
        {
            return path; // (what is wrong with it is told when it is read)
        }
    }
}

/// <summary>Finds the archives that <c>-l</c> names.</summary>
internal sealed class LibrarySearch
{
    /// <summary>The libraries of musl that are in its <c>libc.a</c>.</summary>
    private static readonly string[] s_partsOfCLibrary = ["m", "pthread", "dl", "rt", "util", "resolv", "crypt", "xnet"];

    private readonly List<string> _directories;

    public LibrarySearch(GnuLdArguments arguments, Sysroot sysroot)
    {
        // (GNU ld has the sysroot in the place of a = there)
        _directories = [.. arguments.LibraryDirectories.Select(directory => directory is ['=', .. var rest] ? sysroot.Directory + rest : directory), Path.Combine(sysroot.Directory, "lib")];
    }

    /// <summary>Whether the C library was asked for, and found.</summary>
    public bool HasFoundCLibrary { get; private set; }

    /// <summary>The archives that take the place of a library: none for one that has nothing for a program here.</summary>
    /// <exception cref="ToolchainException">There is no such library, or none that can be linked.</exception>
    public IEnumerable<string> Find(string name)
    {
        // What the compiler has for processors that lack an instruction, and to unwind, Rilica has itself. (What it has not is
        // told as a symbol that nothing defines)
        if (name is "gcc" or "gcc_s" or "gcc_eh" or "compiler_rt" || name.StartsWith("clang_rt.", StringComparison.Ordinal))
        {
            return [];
        }

        // LLVM's library of C++ is what a program here is compiled against
        name = name == "stdc++" ? "c++" : name;
        if (PathOf(name, out string? shared) is { } path)
        {
            HasFoundCLibrary |= name == "c";
            return name == "c++" && PathOf("c++abi", out _) is { } abi ? [path, abi] : [path];
        }

        if (name is "atomic" or "unwind" or "ssp" or "ssp_nonshared")
        {
            return [];
        }

        // (a sysroot that is older than its empty archives)
        if (s_partsOfCLibrary.Contains(name) && PathOf("c", out _) is { } library)
        {
            HasFoundCLibrary = true;
            return [library];
        }

        if (shared is not null)
        {
            NamedInput.Read(shared, wholeArchive: false); // (which says what is wrong with it)
        }

        throw new ToolchainException($"unable to find library -l{name}");
    }

    /// <summary>Looks for a library in all directories.</summary>
    /// <param name="shared">The library as one that is linked when the program starts, where there is one.</param>
    private string? PathOf(string name, out string? shared)
    {
        shared = null;
        foreach (string directory in _directories)
        {
            string path = Path.Combine(directory, name is [':', .. var file] ? file : $"lib{name}.a");
            if (File.Exists(path))
            {
                return path;
            }

            path = Path.Combine(directory, $"lib{name}.so");
            shared ??= File.Exists(path) ? path : null;
        }

        return null;
    }
}
