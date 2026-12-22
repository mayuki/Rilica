using System.CommandLine;
using Microsoft.Extensions.Logging;
using Rilica.Cli;
using Rilica.Compiler;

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
var atomics = new Option<bool>("--atomics") { Description = "Several threads run the program at once: atomic operations are compiled as such" };
var baseAddress = new Option<long?>("--base") { Description = "The first address of the default layout (default: 65536)" };
var stackSize = new Option<long?>("--stack-size") { Description = "The size of the stack of the default layout (default: 1 MiB)" };
var verbose = new Option<bool>("--verbose", "-v") { Description = "Say what is done" };

var compile = new Command("compile", "Link modules of LLVM IR and compile them to an assembly")
{
    inputs, output, wholeArchives, script, exports, exportsIfDefined, exportAll, imports, assemblyName, @namespace, atomics, baseAddress, stackSize, verbose,
};
compile.SetAction(result =>
{
    using var logging = LoggerFactory.Create(builder => builder
        .AddSimpleConsole(console => { console.SingleLine = true; console.TimestampFormat = "HH:mm:ss "; })
        .SetMinimumLevel(result.GetValue(verbose) ? LogLevel.Information : LogLevel.Warning));
    var logger = logging.CreateLogger("rilica");

    var request = new LinkRequest
    {
        ScriptPath = result.GetValue(script),
        ExportAll = result.GetValue(exportAll),
        Base = result.GetValue(baseAddress),
        StackSize = result.GetValue(stackSize),
    };
    foreach (string archive in result.GetValue(wholeArchives) ?? [])
    {
        request.Inputs.Add(new LinkInput(archive, WholeArchive: true));
    }

    foreach (string input in result.GetValue(inputs) ?? [])
    {
        request.Inputs.Add(new LinkInput(input, WholeArchive: false));
    }

    request.Exports.AddRange(result.GetValue(exports) ?? []);
    request.ExportsIfDefined.AddRange(result.GetValue(exportsIfDefined) ?? []);

    string outputPath = result.GetRequiredValue(output);
    var options = new CompilerOptions
    {
        AssemblyName = result.GetValue(assemblyName) ?? Path.GetFileNameWithoutExtension(outputPath),
        Namespace = result.GetValue(@namespace),
        Atomics = result.GetValue(atomics),
    };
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

return root.Parse(args).Invoke();
