namespace Rilica.Cli.Toolchain;

/// <summary>
/// The command line of a C compiler, of which only that is changed which would make something else than what can be linked:
/// the target, the form of the objects, and the linker. All else is clang's.
/// </summary>
internal sealed class CcArguments
{
    /// <summary>The arguments that take the next one as their value, which is no argument then whatever it looks like.</summary>
    private static readonly HashSet<string> s_withValue = new(StringComparer.Ordinal)
    {
        "-o", "-x", "-I", "-D", "-U", "-L", "-l", "-F", "-B", "-T", "-u", "-z", "-e", "-G", "-include", "-include-pch", "-imacros", "-isystem", "-isystem-after",
        "-iquote", "-idirafter", "-iprefix", "-iwithprefix", "-iwithprefixbefore", "-iwithsysroot", "-isysroot", "-iframework", "-ivfsoverlay", "-framework",
        "-MF", "-MT", "-MQ", "-MJ", "-Xlinker", "-Xclang", "-Xassembler", "-Xpreprocessor", "-Xanalyzer", "-mllvm", "-arch", "-rpath", "-Ttext", "-Tdata", "-Tbss",
        "-aux-info", "-dumpbase", "-dumpbase-ext", "-dumpdir", "-working-directory", "-serialize-diagnostics", "--param", "--output", "--language",
        "--include", "--imacros", "--include-directory", "--define-macro", "--undefine-macro", "--library-directory", "--serialize-diagnostics",
    };

    /// <summary>The arguments that make text of a source, or nothing, and no object.</summary>
    private static readonly HashSet<string> s_withoutObject = new(StringComparer.Ordinal)
    {
        "-E", "--preprocess", "-M", "--dependencies", "-MM", "--user-dependencies", "-S", "--assemble", "-fsyntax-only",
    };

    /// <summary>What clang is given of them.</summary>
    public List<string> Arguments { get; } = [];

    /// <summary>Whether an object or a program is made, and not text.</summary>
    public bool MakesObjects { get; private set; } = true;

    /// <summary>The sysroot that the user names, or null.</summary>
    public string? Sysroot { get; private set; }

    /// <summary>Whether the compiler is only asked for its linker.</summary>
    public bool AsksForLinker { get; private set; }

    /// <summary>The kinds of link-time optimization that are another here.</summary>
    public List<string> OtherLinkTimeOptimization { get; } = [];

    /// <summary>The arguments that ask for objects of machine code, which are not made.</summary>
    public List<string> MachineCode { get; } = [];

    /// <summary>Reads a command line.</summary>
    /// <param name="makeFile">
    /// Makes a response file with a content, for one that has something in it that clang is not given; null if it cannot.
    /// </param>
    /// <exception cref="ToolchainException">It is for another target.</exception>
    public static CcArguments Parse(IReadOnlyList<string> commandLine, Func<string, string?> makeFile)
    {
        var result = new CcArguments();

        // The words of the response files are read as if they were on the command line, each with the argument that it is of
        var words = commandLine.SelectMany(static (argument, i) => ResponseFile.Expand([argument]).Select(word => (Word: word, Argument: i))).ToList();
        var kept = new List<string>[commandLine.Count];
        foreach (ref var list in kept.AsSpan())
        {
            list = [];
        }

        bool[] isChanged = new bool[commandLine.Count];
        bool areOptions = true;
        for (int i = 0; i < words.Count; i++)
        {
            var (word, argument) = words[i];
            areOptions &= word != "--";
            string? next = i + 1 < words.Count ? words[i + 1].Word : null;
            int length = areOptions ? result.Read(word, next, out bool isKept) : Keep(out isKept);
            for (int end = Math.Min(i + length, words.Count); i < end; i++)
            {
                if (isKept)
                {
                    kept[words[i].Argument].Add(words[i].Word);
                }
                else
                {
                    isChanged[words[i].Argument] = true;
                }
            }

            i--;
        }

        for (int i = 0; i < commandLine.Count; i++)
        {
            if (!isChanged[i])
            {
                result.Arguments.Add(commandLine[i]);
            }
            else if (ResponseFile.IsOne(commandLine[i]) && makeFile(ResponseFile.Join(kept[i])) is { } file)
            {
                result.Arguments.Add("@" + file);
            }
            else
            {
                result.Arguments.AddRange(kept[i]);
            }
        }

        return result;
    }

    private static int Keep(out bool isKept)
    {
        isKept = true;
        return 1;
    }

    /// <summary>Reads one argument.</summary>
    /// <returns>Of how many words it is.</returns>
    private int Read(string word, string? next, out bool isKept)
    {
        isKept = false;
        switch (word)
        {
            case "-target" or "--target" when next is not null:
                CheckTarget(next);
                return 2;
            case ['-', '-', 't', 'a', 'r', 'g', 'e', 't', '=', .. var target]:
                CheckTarget(target);
                return 1;
            case "-flto=thin" or "-flto=auto" or "-flto=jobserver":
                OtherLinkTimeOptimization.Add(word);
                return 1;
            case "-no-pie":
                return 1; // (an assembly has no position either way, and clang 18 warns of it beside -static)
            case "-fno-lto" or "-ffat-lto-objects":
                MachineCode.Add(word);
                return 1;
            case "--sysroot=":
                return 1; // (of a variable that has no value: clang would take the headers of the host)
            case "--sysroot" when next is "":
                return 2;
            case "-mbig-endian" or "-EB":
                throw new ToolchainException($"this compiler is for {Toolchain.Sysroot.Target}, and has no {word}");
            case ['-', 'f', 'u', 's', 'e', '-', 'l', 'd', '=', ..] or ['-', '-', 'l', 'd', '-', 'p', 'a', 't', 'h', '=', ..]:
                return 1;
        }

        isKept = true;
        switch (word)
        {
            case "--sysroot" when next is not null:
                Sysroot = next;
                return 2;
            case ['-', '-', 's', 'y', 's', 'r', 'o', 'o', 't', '=', .. var sysroot]:
                Sysroot = sysroot;
                return 1;
            case "-print-prog-name=ld" or "--print-prog-name=ld":
                AsksForLinker = true;
                return 1;
        }

        MakesObjects &= !s_withoutObject.Contains(word);
        return s_withValue.Contains(word) ? 2 : 1;
    }

    private static void CheckTarget(string target)
    {
        string[] parts = target.Split('-');
        if (parts[0] is not ("aarch64" or "arm64") || !parts.Contains("linux") || parts[^1] != "musl")
        {
            throw new ToolchainException($"this compiler is for {Toolchain.Sysroot.Target}, not {target}");
        }
    }
}
