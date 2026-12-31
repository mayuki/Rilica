using Rilica.Cli.Toolchain;
using Rilica.Compiler;
using Rilica.Linker;

namespace Rilica.Cli;

/// <summary>A program that an application is to run inside of its own process (<c>--hosted</c>).</summary>
/// <param name="hosted">The class by which it does.</param>
internal sealed class HostedRequest(HostedClass hosted)
{
    /// <summary>The class that a value of the option names (<c>NAMESPACE.CLASS</c>), or null where C# has no such name.</summary>
    public static HostedClass? ClassOf(string value) => value.Split('.').All(IsName) ? new HostedClass(value) : null;

    /// <summary>
    /// The class of a program that the command line names none for: the name of its assembly, in the namespace that the command line
    /// names. It is null for a name of Rilica's own, whose types a class of that name would hide.
    /// </summary>
    public static HostedClass? DefaultClassOf(CompilerOptions options)
    {
        string name = AssemblyNames.NamespaceOf(options.AssemblyName);
        name = options.Namespace is { } @namespace ? $"{@namespace}.{name[(name.LastIndexOf('.') + 1)..]}" : name;
        return name.Split('.')[0] == "Rilica" ? null : new HostedClass(name);
    }

    private static bool IsName(string name) =>
        name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(static c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>Fills in what follows from that.</summary>
    /// <exception cref="CompileException">The program is for another target.</exception>
    public void Complete(ProgramTarget target, LinkRequest request, CompilerOptions options)
    {
        if (target != ProgramTarget.AArch64Linux)
        {
            throw new CompileException("--hosted is for a program of Linux on AArch64: one of WebAssembly has no host that an application can run it by");
        }

        options.Hosted = hosted;
        options.StateMode = StateMode.Instance;
        options.ImportBindings.TryAdd("env", hosted.Imports);

        // (a program without it is told so by the compiler, which says what it is to be linked with)
        request.ExportsIfDefined.Add(ProgramTargets.StartOf(target));
        request.AddressModel = AddressModel.Host;
        ExecutableRequest.AddReferences(options, [options.RuntimeAssemblyName, hosted.HostAssembly]);
    }

    /// <summary>Sees to it that the assembly has not the name of one that it needs beside it.</summary>
    /// <param name="output">The path of the assembly.</param>
    public void Check(CompilerOptions options, string output)
    {
        if (Path.GetFileNameWithoutExtension(output) is var name &&
            (name.Equals(options.RuntimeAssemblyName, StringComparison.OrdinalIgnoreCase) || name.Equals(hosted.HostAssembly, StringComparison.OrdinalIgnoreCase)))
        {
            throw new CompileException($"{output} is the name of an assembly that a program made by --hosted needs beside it: give it another name");
        }
    }

    /// <summary>Copies the assemblies that the class needs beside it, where a project that refers to it finds them.</summary>
    /// <param name="output">The path of the assembly.</param>
    /// <returns>The paths of the copies.</returns>
    public List<string> CopyReferences(CompilerOptions options, string output)
    {
        var copies = new List<string>();
        foreach (var reference in options.References.Where(reference => reference.Name == options.RuntimeAssemblyName || reference.Name == hosted.HostAssembly))
        {
            string copy = Path.Combine(Path.GetDirectoryName(output) ?? "", reference.Name + ".dll");
            if (Path.GetFullPath(copy) != Path.GetFullPath(reference.Path))
            {
                File.Copy(reference.Path, copy, overwrite: true);
                copies.Add(copy);
            }
        }

        return copies;
    }
}
