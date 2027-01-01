using Rilica.Cli.Toolchain.Types;
using Rilica.Compiler;

namespace Rilica.Cli.Toolchain;

/// <summary>An input of a command line of GNU ld.</summary>
/// <param name="Name">The path of a file, or what <c>-l</c> names.</param>
/// <param name="IsLibrary">Whether it is the name of a library that is to be found.</param>
/// <param name="WholeArchive">Whether every member is linked if it is an archive.</param>
internal readonly record struct GnuLdInput(string Name, bool IsLibrary, bool WholeArchive);

/// <summary>The command line of GNU ld and of lld's linker for ELF, as clang writes it for Linux.</summary>
/// <remarks>
/// <para>
/// It is a language of its own, and not that of wasm-ld (<see cref="LdCommand"/>), whose arguments of the same name mean
/// other things.
/// </para>
/// <para>
/// Every argument is one that is used, one that has no effect, since it is of what an ELF file has and an assembly has not, or
/// one that is refused, since the program would be another than the one that was asked for. One that is not known is refused
/// too: scripts that configure a build find out by that what a linker can do.
/// </para>
/// </remarks>
internal sealed class GnuLdArguments
{
    public string Output { get; private set; } = "a.out";
    public string? Sysroot { get; private set; }

    /// <summary>The directories of <c>-L</c>, which are searched for every library, also for one that is named before them.</summary>
    public List<string> LibraryDirectories { get; } = [];

    /// <summary>The files and the libraries in their order, which decides between archives that define the same.</summary>
    public List<GnuLdInput> Inputs { get; } = [];

    public bool IsShared { get; private set; }

    /// <summary>Whether an object is made of the inputs, and no program.</summary>
    public bool IsRelocatable { get; private set; }
    public string? Namespace { get; private set; }
    public string? AssemblyName { get; private set; }

    /// <summary>The functions that a library makes public, and files of their names. Where there is one, no other is.</summary>
    public List<string> Exports { get; } = [];
    public List<string> ExportFiles { get; } = [];

    /// <summary>The scripts that say which functions of a library are not public.</summary>
    public List<string> VersionScripts { get; } = [];

    /// <summary>The names of the archives whose functions a library does not make public, or <c>ALL</c>.</summary>
    public List<string> ExcludedLibraries { get; } = [];

    /// <summary>The headers from which the public functions of a library have types of C, and what clang is given to read them.</summary>
    public List<string> Headers { get; } = [];
    public List<string> HeaderFlags { get; } = [];

    /// <summary>The path of a description of such types that is there already.</summary>
    public string? Types { get; private set; }

    /// <summary>The functions that have no types of C.</summary>
    public List<string> Untyped { get; } = [];

    /// <summary>The clang that reads headers, which is the one that the build has.</summary>
    public string? Clang { get; private set; }

    public bool LinkTimeOptimization { get; private set; }
    public DebugInformation? Debug { get; private set; }

    /// <summary>Whether the linker is to say what it is, and whether that is all it is to do.</summary>
    public (bool IsAsked, bool IsAll) Version { get; private set; }

    public bool AsksForHelp { get; private set; }

    /// <summary>The arguments that change nothing here, as they were written.</summary>
    public List<string> WithoutEffect { get; } = [];

    private bool _wholeArchive;
    private readonly Stack<bool> _states = [];

    private enum Operand
    {
        None,

        /// <summary>After a <c>=</c>, or the next argument.</summary>
        Required,

        /// <summary>After a <c>=</c>, if there is one.</summary>
        Optional,
    }

    /// <param name="IsLetter">
    /// Whether it is one letter with one dash, whose value may follow at once (<c>-lm</c>).
    /// </param>
    private sealed record Option(Operand Operand, Action<GnuLdArguments, string?>? Apply, bool IsLetter = false);

    private const string OneDefinition = "every symbol has one definition", OnlySymbols = "the symbols of a file cannot be used without linking it";

    private static readonly Dictionary<string, Option> s_options = CreateOptions();

    private static Dictionary<string, Option> CreateOptions()
    {
        var options = new Dictionary<string, Option>(StringComparer.Ordinal);
        void Flag(Action<GnuLdArguments, string?>? apply, params ReadOnlySpan<string> names) => Add(new Option(Operand.None, apply), names);
        void Value(Action<GnuLdArguments, string?>? apply, params ReadOnlySpan<string> names) => Add(new Option(Operand.Required, apply), names);
        void Optional(Action<GnuLdArguments, string?>? apply, params ReadOnlySpan<string> names) => Add(new Option(Operand.Optional, apply), names);
        void Letter(Action<GnuLdArguments, string?>? apply, params ReadOnlySpan<string> names) => Add(new Option(Operand.Required, apply, IsLetter: true), names);

        // LDFLAGS are of all links of a build: what only a library has is no error for a program
        void OfLibraries(Action<GnuLdArguments, string> apply, string name) => Value(
            (arguments, value) =>
            {
                apply(arguments, value!);
                arguments._ofLibraries.Add(arguments._written);
            },
            name);
        void Add(Option option, ReadOnlySpan<string> names)
        {
            foreach (string name in names)
            {
                options.Add(name, option);
            }
        }

        // ---- what is used ----
        Letter(static (arguments, value) => arguments.Output = NameOfOutput(value!), "o");
        Value(static (arguments, value) => arguments.Output = NameOfOutput(value!), "output");
        Value(static (arguments, value) => arguments.Sysroot = value, "sysroot");
        Letter(static (arguments, value) => arguments.LibraryDirectories.Add(value!), "L");
        Value(static (arguments, value) => arguments.LibraryDirectories.Add(value!), "library-path");
        Letter(static (arguments, value) => arguments.Inputs.Add(new GnuLdInput(value!, IsLibrary: true, arguments._wholeArchive)), "l");
        Value(static (arguments, value) => arguments.Inputs.Add(new GnuLdInput(value!, IsLibrary: true, arguments._wholeArchive)), "library");
        Flag(static (arguments, _) => arguments._wholeArchive = true, "whole-archive");
        Flag(static (arguments, _) => arguments._wholeArchive = false, "no-whole-archive");
        Flag(static (arguments, _) => arguments._states.Push(arguments._wholeArchive), "push-state");
        Flag(static (arguments, _) => arguments._wholeArchive = arguments._states.TryPop(out bool state)
            ? state
            : throw new ToolchainException("--pop-state without a --push-state before it"), "pop-state");
        Flag(static (arguments, _) => arguments.IsShared = true, "shared", "Bshareable");
        Flag(static (arguments, _) => arguments.IsRelocatable = true, "r", "relocatable", "i");
        Flag(static (arguments, _) => arguments.Version = (true, arguments.Version.IsAll), "v", "V");
        Flag(static (arguments, _) => arguments.Version = (true, true), "version");
        Flag(static (arguments, _) => arguments.AsksForHelp = true, "help");
        OfLibraries(static (arguments, value) => arguments.VersionScripts.Add(value), "version-script");
        OfLibraries(static (arguments, value) => arguments.ExcludedLibraries.AddRange(value.Split([',', ':'], StringSplitOptions.RemoveEmptyEntries)), "exclude-libs");
        Value(static (arguments, value) => arguments.AssemblyName = AssemblyNames.IsNameOfFile(value!)
            ? value
            : throw new ToolchainException($"--rilica-assembly-name takes a name, not '{value}'"), "rilica-assembly-name");
        Value(static (arguments, value) => arguments.Exports.Add(value!), "rilica-export");
        Value(static (arguments, value) => arguments.ExportFiles.Add(value!), "rilica-export-file");
        Value(static (arguments, value) => arguments.Namespace = AssemblyNames.ReadNamespace(value!)
            ?? throw new ToolchainException($"--rilica-namespace takes names of C# with dots between them, not '{value}'"), "rilica-namespace");
        OfLibraries(static (arguments, value) => arguments.Headers.Add(value), "rilica-header");
        OfLibraries(static (arguments, value) => arguments.HeaderFlags.Add(value), "rilica-header-flag");
        OfLibraries(static (arguments, value) => arguments.Types = value, "rilica-types");
        OfLibraries(static (arguments, value) => arguments.Untyped.Add(value), "rilica-untyped");
        Value(static (arguments, value) => arguments.Clang = value, "rilica-clang");
        Flag(static (arguments, _) => arguments.LinkTimeOptimization = true, "rilica-lto");
        Optional(
            static (arguments, value) =>
            {
                // (in the assembly unless told otherwise: a build knows nothing of a file beside it)
                arguments.Debug = CompileCommand.TryParseDebug(value ?? "embedded", out var debug)
                    ? debug
                    : throw new ToolchainException("--rilica-debug takes portable, embedded or none");
            },
            "rilica-debug");

        // ---- what is of an ELF file alone ----
        Flag(
            null,
            "EL", "eh-frame-hdr", "pie", "no-pie", "static", "Bstatic", "Bdynamic", "dn", "dy", "no-dynamic-linker", "as-needed", "no-as-needed",
            "start-group", "end-group", "(", ")", "gc-sections", "no-gc-sections", "s", "strip-all", "S", "strip-debug", "x", "discard-all",
            "X", "discard-locals", "enable-new-dtags", "disable-new-dtags", "Bsymbolic", "Bsymbolic-functions", "no-undefined",
            "undefined-version", "no-undefined-version", "allow-shlib-undefined", "no-allow-shlib-undefined", "E", "export-dynamic",
            "no-export-dynamic", "fatal-warnings", "no-fatal-warnings", "warn-common", "no-warnings", "w", "relax", "no-relax", "M", "print-map", "cref",
            "print-gc-sections", "no-print-gc-sections", "fix-cortex-a53-843419", "stats", "t", "trace");
        Value(
            null,
            "dynamic-linker", "hash-style", "plugin", "plugin-opt", "rpath", "rpath-link", "soname", "icf", "Map", "mllvm", "sort-section");
        Optional(null, "build-id", "color-diagnostics", "threads", "sort-common", "verbose");
        Letter(null, "O", "h");
        Letter(
            static (_, value) =>
            {
                if (value is not ("aarch64linux" or "aarch64elf"))
                {
                    throw new ToolchainException($"-m {value}: this linker is for {Toolchain.Sysroot.Target}");
                }
            },
            "m");
        Letter(
            static (arguments, value) =>
            {
                if (value == "muldefs")
                {
                    throw new ToolchainException($"-z muldefs is not supported: {OneDefinition}");
                }

                arguments.WithoutEffect.Add(arguments._written);
            },
            "z");
        Letter(
            static (arguments, value) =>
            {
                // (a directory is one of -rpath, as for lld, and as Makefiles write it)
                if (File.Exists(value))
                {
                    throw new ToolchainException($"-R {value} is not supported: {OnlySymbols}");
                }

                arguments.WithoutEffect.Add(arguments._written);
            },
            "R");

        // ---- what would make another program ----
        const string layout = "the layout of a .NET assembly cannot be chosen", start = "a program starts with the start file of the C library";
        const string form = "the form of an input is told by its content", unresolved = "a symbol that nothing defines is an error";
        Letter(Refuse(layout), "T");
        Value(Refuse(layout), "script", "Ttext", "Tdata", "Tbss", "image-base");
        Value(Refuse(), "defsym", "wrap", "undefined", "require-defined", "dynamic-list", "export-dynamic-symbol", "retain-symbols-file");
        Letter(Refuse(), "u");
        Value(Refuse(OnlySymbols), "just-symbols");
        Flag(Refuse(OneDefinition), "allow-multiple-definition");
        Flag(Refuse(unresolved), "noinhibit-exec", "warn-unresolved-symbols");
        Value(Refuse(unresolved), "unresolved-symbols");
        Letter(Refuse(start), "e");
        Value(Refuse(start), "entry");
        Letter(Refuse(form), "b");
        Value(Refuse(form), "format");
        return options;
    }

    private static string NameOfOutput(string value) =>
        value.Length > 0 ? value : throw new ToolchainException("cannot open an output file without a name: No such file or directory");

    private static Action<GnuLdArguments, string?> Refuse(string? reason = null) => (arguments, _) =>
        throw new ToolchainException($"{arguments._written} is not supported{(reason is null ? "" : $": {reason}")}");

    /// <summary>The argument that is being read, for messages.</summary>
    private string _written = "";

    /// <summary>The arguments that say which functions are public and what types they have, of which a program has none.</summary>
    private readonly List<string> _ofLibraries = [];

    /// <summary>Reads a command line.</summary>
    /// <exception cref="ToolchainException">It has something that is not known, or that cannot be done.</exception>
    public static GnuLdArguments Parse(IEnumerable<string> commandLine)
    {
        var result = new GnuLdArguments();
        var words = ResponseFile.Expand(commandLine);
        for (int i = 0; i < words.Count; i++)
        {
            string word = words[i];
            if (word.Length == 0)
            {
                throw new ToolchainException("cannot open an input without a name: No such file or directory");
            }

            if (word is not ['-', _, ..])
            {
                result.Inputs.Add(new GnuLdInput(word, IsLibrary: false, result._wholeArchive));
                continue;
            }

            var (option, value) = Find(word) ?? throw new ToolchainException($"unknown argument '{word}'");
            result._written = word;
            if (option.Operand == Operand.None && value is not null)
            {
                throw new ToolchainException($"{word}: this argument takes no value");
            }

            if (option.Operand == Operand.Required && value is null)
            {
                value = ++i < words.Count ? words[i] : throw new ToolchainException($"{word}: missing argument");
                result._written = $"{word} {value}";
            }

            option.Apply?.Invoke(result, value);
            if (option.Apply is null)
            {
                result.WithoutEffect.Add(result._written);
            }
        }

        if (!result.IsShared)
        {
            result.WithoutEffect.AddRange(result._ofLibraries);
        }

        return result;
    }

    /// <summary>Has what the settings of the output say, where the command line does not.</summary>
    public void Take(TargetSettings settings)
    {
        AssemblyName ??= settings.AssemblyName;
        Namespace ??= settings.Namespace;
        LinkTimeOptimization |= settings.LinkTimeOptimization ?? false;
        Debug ??= settings.Debug;
        if (Exports.Count + ExportFiles.Count == 0)
        {
            Exports.AddRange(settings.Exports);
        }

        if (Headers.Count == 0 && Types is null)
        {
            if (settings.Headers.Count > 0 && HeaderFlags.Count > 0)
            {
                throw new ToolchainException($"--rilica-header-flag is for --rilica-header: for the headers of {settings.File} there is headerFlags");
            }

            // (all paths are from the file that has them, also those within the flags)
            _directoryOfHeaders = Path.GetDirectoryName(settings.File);
            Headers.AddRange(settings.Headers);
            HeaderFlags.AddRange(settings.HeaderFlags);
            Types = settings.Types;
        }

        Untyped.AddRange(settings.Untyped);
    }

    private string? _directoryOfHeaders;

    /// <summary>From where the public functions of a library have types of C, or null if they have those of the program.</summary>
    /// <exception cref="ToolchainException">The arguments contradict each other.</exception>
    public LibraryTypes? TypesOfLibrary()
    {
        const string header = "--rilica-header", flag = "--rilica-header-flag", types = "--rilica-types", untyped = "--rilica-untyped";
        string? problem =
            Headers.Count > 0 && Types is not null ? $"{types} names the types that are made of headers, and {header} the headers: only one of them can be" :
            Headers.Count == 0 && HeaderFlags.Count > 0 ? $"{flag} is for {header}: there is no header to read" :
            Headers.Count == 0 && Types is null && Untyped.Count > 0 ? $"{untyped} is for {header} or {types}: without them, every function has the types of the program" :
            null;
        return
            problem is not null ? throw new ToolchainException(problem) :
            Headers.Count == 0 && Types is null ? null :
            new LibraryTypes
            {
                Headers = Headers,
                HeaderFlags = HeaderFlags,
                File = Types,
                Directory = _directoryOfHeaders ?? Directory.GetCurrentDirectory(),
                Ways = new(
                    _directoryOfHeaders is null ? "-Wl,--rilica-header-flag=-DNAME" : "headerFlags in rilica.json", "untyped in rilica.json (or -Wl,--rilica-untyped=NAME)",
                    "namespace in rilica.json (or -Wl,--rilica-namespace=NAME)", _directoryOfHeaders is null ? types : "types in rilica.json"),
            };
    }

    /// <summary>The option that a word is, with the value that is in it.</summary>
    private static (Option Option, string? Value)? Find(string word)
    {
        bool hasTwoDashes = word.StartsWith("--", StringComparison.Ordinal);
        string text = word[(hasTwoDashes ? 2 : 1)..];
        int equals = text.IndexOf('=');
        string name = equals < 0 ? text : text[..equals];

        // A long name has one dash or two. One with an o at its beginning has two: -omagic is -o magic
        if ((hasTwoDashes || name.Length > 1 && name[0] != 'o') && s_options.TryGetValue(name, out var option) && !IsOfOneDash(name, option))
        {
            return (option, equals < 0 ? null : text[(equals + 1)..]);
        }

        return !hasTwoDashes && text.Length > 0 && s_options.TryGetValue(text[..1], out option) && (text.Length == 1 || option.IsLetter)
            ? (option, text.Length > 1 ? text[1..] : null)
            : null;
    }

    private static bool IsOfOneDash(string name, Option option) => option.IsLetter || name.Length == 1;
}
