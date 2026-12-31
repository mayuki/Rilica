using Microsoft.Extensions.Logging;
using Rilica.Compiler.Merging;

namespace Rilica.Compiler;

// The assembly that has in itself what it uses of others.
internal sealed partial class ModuleCompiler
{
    /// <summary>
    /// Whether the program has functions that its host is to give it by pointers: the class with these is seen by the host
    /// then, whatever else is not.
    /// </summary>
    private bool HasUnboundImports => Program.Imports.Any(import => !Options.ImportBindings.ContainsKey(import.ImportModule));

    /// <summary>
    /// The assemblies whose types are put into the program's: all that it uses with <see cref="CompilerOptions.StaticLink"/>, and
    /// for a program that an application runs the runtime alone. The parts of that belong to the compiler that made the code, and
    /// an application may have programs of several.
    /// </summary>
    private IEnumerable<ReferenceAssembly> LinkedAssemblies => IsHosted
        ? Options.References.Where(reference => reference.Name.Equals(Options.RuntimeAssemblyName, StringComparison.OrdinalIgnoreCase))
        : Options.StaticLink ? Options.References : [];

    /// <summary>Whether everything that the assembly is to have in itself is there.</summary>
    private void CheckStaticLink()
    {
        if (IsHosted && !LinkedAssemblies.Any())
        {
            throw new CompileException($"the assembly {Options.RuntimeAssemblyName} is not given to the compiler, and a program that an application runs is to have what it uses of it in its own assembly");
        }

        if (!Options.StaticLink)
        {
            if (Options.PublicTypes.Count > 0)
            {
                throw new CompileException($"{Options.PublicTypes[0]} is to stay public, but the types of other assemblies are put into the program's only by a static link");
            }

            return;
        }

        if (Options.Host == HostKind.Rulidot)
        {
            throw new CompileException("an assembly for Rulidot's host is not linked statically: what it uses is merged into it afterwards, with the parts that are Rulidot's");
        }

        var needed = Options.ImportBindings.Values.Append(Options.Start).Append(Options.Main).OfType<ImportBinding>().Select(static binding => binding.AssemblyName).Prepend(Options.RuntimeAssemblyName);
        foreach (string name in needed.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Options.References.Exists(reference => reference.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new CompileException($"the assembly {name} is not given to the compiler, and the program is to have what it uses of it in its own assembly");
            }
        }
    }

    /// <summary>Writes the assembly's file with what it uses of the references in it.</summary>
    private void WriteWithReferences(Stream output)
    {
        // The assembly as it is without them, which refers to them, is what the merge reads
        using var program = new MemoryStream();
        using var programSymbols = new MemoryStream();
        var symbols = _symbols is null ? null : _symbols with { Output = programSymbols };
        Writer.Write(program, symbols);
        if (_symbols is not null && symbols is not null)
        {
            (_symbols.Methods, _symbols.Points, _symbols.Documents) = (symbols.Methods, symbols.Points, symbols.Documents);
        }

        var summary = AssemblyMerger.Merge(
            program.ToArray(), symbols is null ? null : programSymbols.ToArray(), LinkedAssemblies, Options.PublicTypes, Carry(), output, _symbols);
        _logger.LogInformation(
            "Put {Types} types with {Methods} methods of {Assemblies} into the assembly, which refers to {References}",
            summary.Types, summary.Methods, string.Join(", ", LinkedAssemblies.Select(static reference => reference.Name)), string.Join(", ", summary.References));
    }
}
