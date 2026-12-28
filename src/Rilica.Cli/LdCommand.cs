using System.Reflection;
using Microsoft.Extensions.Logging;
using Rilica.AArch64;
using Rilica.Compiler;
using Rilica.Linker;
using Rilica.Linker.Script;

namespace Rilica.Cli;

/// <summary>
/// The linker as a build of a kernel calls it: with the command line of <c>wasm-ld</c>, which Kbuild's toolchain
/// wrapper already makes of <c>ld.lld</c>'s. A relocatable link (<c>-r</c>) writes an object with nothing in it,
/// which is all the build's later steps ask of <c>vmlinux.o</c>; the final link links, so that what a link
/// reports (an undefined symbol, a section the script does not place) stops the build, and writes a bundle of its
/// inputs that <c>rilica compile</c> makes the assembly of.
/// </summary>
internal static class LdCommand
{
    /// <summary>The options of wasm-ld that change nothing of what this linker does, with whether a value follows.</summary>
    private static readonly Dictionary<string, bool> s_ignored = new(StringComparer.Ordinal)
    {
        ["--no-entry"] = false, ["--import-memory"] = false, ["--import-table"] = false, ["--export-table"] = false,
        ["--growable-table"] = false, ["--import-undefined"] = false, ["--allow-undefined"] = false,
        ["--no-gc-sections"] = false, ["-no-gc-sections"] = false, ["--gc-sections"] = false,
        ["--no-merge-data-segments"] = false, ["--merge-data-segments"] = false, ["--strip-debug"] = false, ["-S"] = false,
        ["--strip-all"] = false, ["-s"] = false, ["--start-group"] = false, ["--end-group"] = false,
        ["--fatal-warnings"] = false, ["--no-fatal-warnings"] = false, ["--stack-first"] = false, ["--no-stack-first"] = false,
        ["--emit-relocs"] = false, ["--no-demangle"] = false, ["--demangle"] = false, ["--verbose"] = false,
        ["--entry"] = true, ["-e"] = true, ["-z"] = true, ["-O"] = true, ["-L"] = true,
    };

    private static readonly string[] s_ignoredPrefixes =
    [
        "--initial-memory=", "--error-limit=", "--global-base=", "--entry=", "--features=", "--build-id",
        "--thinlto-", "--lto-", "-O", "--compress-relocations", "--table-base=", "--page-size=",
    ];

    public static int Run(string[] arguments)
    {
        try
        {
            return RunCore(arguments);
        }
        catch (Exception e) when (e is LinkException or ScriptException or Llvm.ModuleLoadException or Wasm.WasmObjectException or IOException)
        {
            Console.Error.WriteLine($"rilica ld: error: {e.Message}");
            return 1;
        }
    }

    private static int RunCore(string[] arguments)
    {
        var request = new LinkRequest();
        var paths = new List<(string Path, bool Whole)>();
        string? output = null, scriptPath = null, mapPath = null;
        bool relocatable = false, version = false, wholeArchive = false;

        for (int i = 0; i < arguments.Length; i++)
        {
            string argument = arguments[i];
            string Value() => i + 1 < arguments.Length ? arguments[++i] : throw new LinkException($"{argument}: a value is missing");

            // (an option of this tool's own, with its value after it or after an equals sign)
            bool IsOption(string name, out string value)
            {
                value = argument == name ? Value() : argument.StartsWith(name + "=", StringComparison.Ordinal) ? argument[(name.Length + 1)..] : "";
                return value.Length > 0;
            }

            switch (argument)
            {
                case "-v" or "--version" or "-V":
                    version = true;
                    break;
                case "-r" or "--relocatable":
                    relocatable = true;
                    break;
                case "-o" or "--output":
                    output = Value();
                    break;
                case "-m":
                    Value();
                    break;
                case "-T" or "--script":
                    scriptPath = Value();
                    break;
                case "-Map" or "--Map":
                    mapPath = Value();
                    break;
                case "--whole-archive":
                    wholeArchive = true;
                    break;
                case "--no-whole-archive":
                    wholeArchive = false;
                    break;
                case "--export":
                    request.Exports.Add(Value());
                    break;
                case "--export-if-defined":
                    request.ExportsIfDefined.Add(Value());
                    break;
                case "--export-all" or "--export-dynamic":
                    request.ExportAll = true;
                    break;
                case "--shared-memory":
                    request.SharedMemory = true;
                    break;

                case var _ when IsOption("--machine-code", out string mode):
                    request.MachineCode = LinkRequest.TryParse(mode, out MachineCodeMode machineCode)
                        ? machineCode
                        : throw new LinkException($"--machine-code takes lift or skip, not '{mode}'");
                    break;
                case var _ when IsOption("--machine-code-missing", out string missing):
                    request.MissingMachineCode = LinkRequest.TryParse(missing, out MissingMachineCode missingMachineCode)
                        ? missingMachineCode
                        : throw new LinkException($"--machine-code-missing takes error or trap, not '{missing}'");
                    break;

                case var _ when argument.StartsWith("--script=", StringComparison.Ordinal):
                    scriptPath = argument["--script=".Length..];
                    break;
                case var _ when argument.StartsWith("-T", StringComparison.Ordinal) && argument.Length > 2:
                    scriptPath = argument[2..];
                    break;
                case var _ when argument.StartsWith("-Map=", StringComparison.Ordinal) || argument.StartsWith("--Map=", StringComparison.Ordinal):
                    mapPath = argument[(argument.IndexOf('=') + 1)..];
                    break;
                case var _ when argument.StartsWith("--max-memory=", StringComparison.Ordinal):
                    request.MaxMemory = long.TryParse(argument["--max-memory=".Length..], out long most) && most > 0
                        ? most
                        : throw new LinkException($"{argument}: a number of bytes is expected");
                    break;
                case var _ when argument.StartsWith("--export=", StringComparison.Ordinal):
                    request.Exports.Add(argument["--export=".Length..]);
                    break;
                case var _ when argument.StartsWith("--export-if-defined=", StringComparison.Ordinal):
                    request.ExportsIfDefined.Add(argument["--export-if-defined=".Length..]);
                    break;
                case var _ when argument.StartsWith("-m", StringComparison.Ordinal) && argument.Length > 2:
                    break;
                case var _ when argument.StartsWith("-o", StringComparison.Ordinal) && argument.Length > 2 && argument[1] == 'o' && !argument.StartsWith("--", StringComparison.Ordinal):
                    output = argument[2..];
                    break;

                case var _ when s_ignored.TryGetValue(argument, out bool takesValue):
                    if (takesValue)
                    {
                        Value();
                    }

                    break;
                case var _ when s_ignoredPrefixes.Any(prefix => argument.StartsWith(prefix, StringComparison.Ordinal)):
                    break;

                case var _ when argument.StartsWith('-'):
                    // As wasm-ld does: a build probes for an option by whether the linker takes it
                    Console.Error.WriteLine($"rilica ld: error: unknown argument: {argument}");
                    return 1;

                default:
                    paths.Add((argument, wholeArchive));
                    break;
            }
        }

        if (version)
        {
            Console.WriteLine(VersionLine());
            if (paths.Count == 0)
            {
                return 0;
            }
        }

        if (output is null)
        {
            throw new LinkException("no output file (-o)");
        }

        if (relocatable)
        {
            // An empty WebAssembly object: the kernel's modpost and nm take it, and nothing is linked from it
            File.WriteAllBytes(output, [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
            return 0;
        }

        // A build names an archive of a group twice, to resolve what its members need of each other
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, whole) in paths)
        {
            if (seen.Add(Path.GetFullPath(path)))
            {
                request.Inputs.Add(InputSource.Read(path, whole));
            }
        }

        if (scriptPath is not null)
        {
            request.Script = File.ReadAllText(scriptPath);
            request.ScriptName = scriptPath;
        }

        bool verbose = Environment.GetEnvironmentVariable("RILICA_VERBOSE") is { Length: > 0 };
        using var logging = LoggerFactory.Create(builder => builder
            .AddSimpleConsole(console => console.SingleLine = true)
            .SetMinimumLevel(verbose ? LogLevel.Information : LogLevel.Warning));
        LinkedProgram program;
        try
        {
            program = request.Link(logging.CreateLogger("rilica ld"));
        }
        catch (LinkException e) when (request.AdviceFor(e) is { } advice)
        {
            Console.Error.WriteLine($"rilica ld: error: {e.Message}\nrilica ld: note: {advice}");
            return 1;
        }

        LinkBundle.Write(output, request, program);
        if (mapPath is not null)
        {
            MapCommand.WriteMap(program, mapPath);
        }

        return 0;
    }

    /// <summary>
    /// What a build reads the linker's kind and version from. Kbuild knows GNU ld and LLD; this says LLD, of the
    /// version of the LLVM that reads the bitcode, after its own name.
    /// </summary>
    public static string VersionLine()
    {
        string version = typeof(LdCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
        int plus = version.IndexOf('+');
        return $"Rilica {(plus < 0 ? version : version[..plus])} LLD {Llvm.ModuleLoader.LlvmVersion} (compatible with wasm-ld)";
    }
}
