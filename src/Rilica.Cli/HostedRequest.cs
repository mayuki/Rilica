using Rilica.Compiler;
using Rilica.Linker;

namespace Rilica.Cli;

/// <summary>A program that an application is to run inside of its own process (<c>--hosted</c>).</summary>
/// <param name="hosted">The class by which it does.</param>
internal sealed class HostedRequest(HostedClass hosted)
{
    /// <summary>The class that a value of the option names (<c>NAMESPACE.CLASS</c>), or null where C# has no such name.</summary>
    public static HostedClass? ClassOf(string value) => value.Split('.').All(IsName) ? new HostedClass(value) : null;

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
}
