using Rilica.Cli.Toolchain.Types;
using Rilica.Compiler;
using Rilica.Compiler.Types;
using Rilica.Linker;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// A library of C for programs of .NET: its pointers are theirs, it starts by itself, and it is one file. What a command
/// line of <c>rilica compile</c> says for that, and what the command says of itself.
/// </summary>
internal static class LibraryRequest
{
    private const string Host = "Rilica.LinuxSyscalls";
    private static readonly ImportBinding s_start = new(Host, $"{Host}.LibraryStart"), s_imports = new(Host, $"{Host}.SyscallImports");

    /// <summary>The module of the imports: what the C library asks of the host, and what nothing defines.</summary>
    private const string ImportModule = "env";

    /// <summary>Fills in how the library is linked and compiled.</summary>
    /// <param name="isStarted">Whether the start of a library is among the inputs, as it is for one with a C library.</param>
    public static void Complete(LinkRequest request, CompilerOptions options, bool isStarted)
    {
        request.AddressModel = AddressModel.Host;
        request.UseArchiveIndexes = true;
        if (isStarted)
        {
            options.Start = s_start;
            request.ExportsIfDefined.Add(ProgramTargets.StartOfLibrary);
        }

        // (also without a C library: a function that nothing defines is an import, and an error only where the type that
        // answers the imports is known)
        options.ImportBindings.TryAdd(ImportModule, s_imports);
        options.StaticLink = true;
        ExecutableRequest.AddReferences(options, [Host, options.RuntimeAssemblyName]);
    }

    /// <summary>Gives the functions of the library the types of C.</summary>
    /// <param name="types">From where they are.</param>
    /// <param name="description">What was read there.</param>
    /// <param name="untyped">The functions that have none.</param>
    public static void GiveTypes(LinkRequest request, CompilerOptions options, LibraryTypes types, TypeDescription description, IEnumerable<string> untyped)
    {
        request.Types = types;
        options.Types = description;
        options.Untyped.UnionWith(untyped);
    }

    /// <summary>The options of <c>rilica compile</c> that say the same.</summary>
    /// <param name="pathOfTypes">The path of the description of the types, or null if the functions have none of C.</param>
    public static IEnumerable<string> OptionsOf(CompilerOptions options, string? pathOfTypes)
    {
        yield return "--address-model";
        yield return "host";
        if (options.Start is { } start)
        {
            yield return "--start";
            yield return $"{start.TypeName},{start.AssemblyName}";
        }

        yield return "--import";
        yield return $"{ImportModule}={s_imports.TypeName},{s_imports.AssemblyName}";
        foreach (var reference in options.References)
        {
            yield return "--reference";
            yield return reference.Path;
        }

        yield return "--static-link";
        if (pathOfTypes is not null)
        {
            yield return "--types";
            yield return pathOfTypes;
        }

        foreach (string name in options.Untyped)
        {
            yield return "--untyped";
            yield return name;
        }
    }
}
