using System.CommandLine;
using Microsoft.Extensions.Logging;
using Rilica.Cli;
using Rilica.Compiler;

// The linker as a build calls it has the command line of wasm-ld, which is not this tool's own
if (args.Length > 0 && args[0] == "ld")
{
    return LdCommand.Run(args[1..]);
}

var root = new RootCommand("Rilica: LLVM IR to CIL");

// ---- inspect ----
var inspectInputs = new Argument<string[]>("inputs") { Description = "Bitcode files, IR as text, or archives of them", Arity = ArgumentArity.OneOrMore };
var inspect = new Command("inspect", "Count what the IR of a program is made of") { inspectInputs };
inspect.SetAction(result => InspectCommand.Run(result.GetRequiredValue(inspectInputs), Console.Out));
root.Add(inspect);

// ---- compile ----
var inputs = new Argument<string[]>("inputs") { Description = "Bitcode files, IR as text, or archives of them (of an archive, the members that are needed)", Arity = ArgumentArity.ZeroOrMore };
var output = new Option<string>("--output", "-o") { Description = "The assembly to write", Required = true };
var wholeArchives = new Option<string[]>("--whole-archive") { Description = "An archive whose members are all linked" };
var script = new Option<string?>("--script", "-T") { Description = "A linker script that lays the data out" };
var exports = new Option<string[]>("--export") { Description = "A symbol to make known to the host" };
var exportsIfDefined = new Option<string[]>("--export-if-defined") { Description = "A symbol to make known to the host if the program defines it" };
var exportAll = new Option<bool>("--export-all") { Description = "Make every function that is not local to its module known to the host" };
var imports = new Option<string[]>("--import") { Description = "MODULE=TYPE,ASSEMBLY: the functions of an import module are static methods of a type" };
var assemblyName = new Option<string?>("--assembly-name") { Description = "The name of the assembly (default: the output file's name)" };
var @namespace = new Option<string?>("--namespace") { Description = "The namespace of the generated types (default: the assembly's name)" };
var stateMode = new Option<string?>("--state") { Description = "static (default): the program's state is in static fields; instance: in an object that every function takes last, so that several instances run on one memory" };
var atomics = new Option<bool>("--atomics") { Description = "Several threads run the program at once: atomic operations are compiled as such" };
var baseAddress = new Option<long?>("--base") { Description = "The first address of the default layout (default: 65536)" };
var stackSize = new Option<long?>("--stack-size") { Description = "The size of the stack of the default layout (default: 1 MiB)" };
var verbose = new Option<bool>("--verbose", "-v") { Description = "Say what is done" };

var compile = new Command("compile", "Link modules of LLVM IR and compile them to an assembly")
{
    inputs, output, wholeArchives, script, exports, exportsIfDefined, exportAll, imports, assemblyName, @namespace, stateMode, atomics, baseAddress, stackSize, verbose,
};
compile.SetAction(result =>
{
    using var logging = LoggerFactory.Create(builder => builder
        .AddSimpleConsole(console => { console.SingleLine = true; console.TimestampFormat = "HH:mm:ss "; })
        .SetMinimumLevel(result.GetValue(verbose) ? LogLevel.Information : LogLevel.Warning));
    var logger = logging.CreateLogger("rilica");

    string[] inputPaths = result.GetValue(inputs) ?? [];
    string[] wholePaths = result.GetValue(wholeArchives) ?? [];
    LinkRequest request;
    bool isBundle = inputPaths.Length == 1 && wholePaths.Length == 0 && File.Exists(inputPaths[0]) && LinkBundle.IsBundle(inputPaths[0]);
    try
    {
        if (isBundle)
        {
            // A link that a build kept: its own inputs, script and exports
            request = LinkBundle.Read(inputPaths[0]);
        }
        else
        {
            request = new LinkRequest();
            foreach (string archive in wholePaths)
            {
                request.Inputs.Add(InputSource.Read(archive, wholeArchive: true));
            }

            foreach (string input in inputPaths)
            {
                request.Inputs.Add(InputSource.Read(input, wholeArchive: false));
            }

            if (result.GetValue(script) is { } scriptPath)
            {
                request.Script = File.ReadAllText(scriptPath);
                request.ScriptName = scriptPath;
            }
        }
    }
    catch (Exception e) when (e is IOException or Rilica.Linker.LinkException)
    {
        Console.Error.WriteLine($"rilica: error: {e.Message}");
        return 1;
    }

    if (request.Inputs.Count == 0)
    {
        Console.Error.WriteLine("rilica: error: no input files");
        return 2;
    }

    request.ExportAll |= result.GetValue(exportAll);
    request.Base = result.GetValue(baseAddress);
    request.StackSize = result.GetValue(stackSize);
    request.Exports.AddRange(result.GetValue(exports) ?? []);
    request.ExportsIfDefined.AddRange(result.GetValue(exportsIfDefined) ?? []);

    string outputPath = result.GetRequiredValue(output);
    var options = new CompilerOptions
    {
        AssemblyName = result.GetValue(assemblyName) ?? Path.GetFileNameWithoutExtension(outputPath),
        Namespace = result.GetValue(@namespace),
        Atomics = result.GetValue(atomics) || request.SharedMemory,
    };
    switch (result.GetValue(stateMode))
    {
        case null or "static":
            break;
        case "instance":
            options.StateMode = StateMode.Instance;
            break;
        default:
            Console.Error.WriteLine("rilica: error: --state takes static or instance");
            return 2;
    }

    foreach (string binding in result.GetValue(imports) ?? [])
    {
        // MODULE=TYPE,ASSEMBLY
        int equals = binding.IndexOf('='), comma = binding.LastIndexOf(',');
        if (equals <= 0 || comma <= equals)
        {
            Console.Error.WriteLine($"rilica: error: --import takes MODULE=TYPE,ASSEMBLY, not '{binding}'");
            return 2;
        }

        options.ImportBindings[binding[..equals]] = new ImportBinding(binding[(comma + 1)..].Trim(), binding[(equals + 1)..comma].Trim());
    }

    return CompileCommand.Run(request, options, outputPath, logger);
});
root.Add(compile);

// ---- nm ----
var nmInput = new Argument<string>("bundle") { Description = "A link bundle (what `rilica ld` wrote)" };
var nm = new Command("nm", "Print the symbols of a link bundle with their addresses, as nm -n does") { nmInput };
nm.SetAction(result =>
{
    Console.Out.Write(LinkBundle.ReadSymbols(result.GetRequiredValue(nmInput)));
    return 0;
});
root.Add(nm);

return root.Parse(args).Invoke();
