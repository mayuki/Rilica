using Rilica.Compiler;
using Rilica.Linker;

namespace Rilica.Cli;

/// <summary>
/// A program that is to start by itself (<c>--executable</c>): what the command line does not say of it follows from
/// what the program is for, which is known once its modules are read.
/// </summary>
/// <param name="host">The type that runs the program (<c>--main</c>), or null for that of Rilica's own host.</param>
/// <param name="addressModel">What a pointer of the program is (<c>--address-model</c>), or null for the default.</param>
/// <param name="machineCpu">What is added to the processor that the program finds, or taken from it (<c>--machine-cpu</c>), or null.</param>
/// <param name="isForItselfAlone">Whether no application is to run it as well, although it is a program that one could run.</param>
internal sealed class ExecutableRequest(ImportBinding? host, AddressModel? addressModel, string? machineCpu = null, bool isForItselfAlone = false)
{
    /// <summary>The setting of a process that <c>Rilica.Runtime.MachineCpu</c> reads.</summary>
    private const string MachineCpuSetting = "Rilica.MachineCpu";

    /// <summary>The stack of a program with a memory of its own: what Linux gives a process, and C programs are written for.</summary>
    private const long StackSize = 8 << 20;

    /// <summary>
    /// What <c>dotnet NAME.dll</c> reads to run the assembly. The assembly is for the runtime that Rilica's are, and runs on
    /// later ones; it makes little garbage and formats nothing for a language, so that it starts without the threads
    /// and the tables for these.
    /// </summary>
    private string RuntimeConfiguration =>
        $$"""
        {
          "runtimeOptions": {
            "tfm": "net10.0",
            "rollForward": "Major",
            "framework": {
              "name": "Microsoft.NETCore.App",
              "version": "10.0.0"
            },
            "configProperties": {
              "System.GC.Concurrent": false,
              "System.Globalization.Invariant": true{{(machineCpu is null ? "" : $",\n      \"{MachineCpuSetting}\": \"{machineCpu}\"")}}
            }
          }
        }

        """;

    /// <summary>Whether a value of <c>--machine-cpu</c> is one: names of instructions, each with what is done with them.</summary>
    public static bool IsMachineCpu(string value) => value.Split(',').All(static part => part is ['+' or '-', .. "crypto" or "aes" or "sha2"]);

    /// <summary>The host of the programs of a target that Rilica has: its assembly, the types, and the module of the imports.</summary>
    private static (string Assembly, string ImportModule, string Imports) HostOf(ProgramTarget target) => target == ProgramTarget.AArch64Linux
        ? ("Rilica.LinuxSyscalls", "env", "SyscallImports")
        : ("Rilica.Wasi", "wasi_snapshot_preview1", "WasiSnapshotPreview1");

    /// <summary>Fills in what the command line does not say.</summary>
    public void Complete(ProgramTarget target, LinkRequest request, CompilerOptions options)
    {
        // (first what a class for applications differs in, unless the command line has completed one already)
        if (options.Hosted is null && target == ProgramTarget.AArch64Linux && !isForItselfAlone && host is null && addressModel != AddressModel.Isolated &&
            HostedRequest.DefaultClassOf(options) is { } hosted)
        {
            // (the namespace is that of the class now, and not of what nobody sees)
            options.Namespace = null;
            new HostedRequest(hosted).Complete(target, request, options);
        }

        var (assembly, module, imports) = HostOf(target);
        options.Main = host ?? new ImportBinding(assembly, $"{assembly}.ProgramStart");
        options.ImportBindings.TryAdd(module, new ImportBinding(assembly, $"{assembly}.{imports}"));

        // (a program without it is told so by the compiler, which says what it is to be linked with)
        request.ExportsIfDefined.Add(ProgramTargets.StartOf(target));

        // Nobody but the program is in its process: its pointers may be addresses of it, which is faster
        request.AddressModel = addressModel ?? (target == ProgramTarget.AArch64Linux ? AddressModel.Host : AddressModel.Isolated);
        if (request.AddressModel == AddressModel.Isolated && request.Script is null)
        {
            request.StackSize ??= StackSize;
        }

        // (one that an application runs as well shares its host with that, and has it with it: HostedRequest)
        options.StaticLink = options.Hosted is null;
        AddReferences(options, [options.RuntimeAssemblyName, assembly]);
    }

    /// <summary>
    /// Adds the assemblies that are named and not given: those beside an assembly that is given, which are the ones that
    /// this was built with, or else those beside the tool.
    /// </summary>
    internal static void AddReferences(CompilerOptions options, IEnumerable<string> names)
    {
        string[] directories = [.. options.References.Select(static reference => Path.GetDirectoryName(reference.Path) ?? ""), AppContext.BaseDirectory];
        foreach (string name in names.Where(name => !options.References.Exists(reference => reference.Name == name)))
        {
            // (one that is nowhere is missed by the compiler, if the program needs it)
            if (directories.Select(directory => Path.Combine(directory, name + ".dll")).FirstOrDefault(File.Exists) is { } path)
            {
                options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(path), path));
            }
        }
    }

    /// <summary>Writes what the runtime reads beside the program's assembly.</summary>
    /// <param name="assembly">The path of the assembly.</param>
    public string WriteRuntimeConfiguration(string assembly)
    {
        string path = Path.ChangeExtension(assembly, ".runtimeconfig.json");
        File.WriteAllText(path, RuntimeConfiguration);
        return path;
    }
}
