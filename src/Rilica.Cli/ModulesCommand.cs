using Rilica.Compiler;
using Rilica.Compiler.Rulidot;

namespace Rilica.Cli;

/// <summary>
/// <c>rilica modules</c>: makes of libraries of C# what links them into a kernel for Rulidot's host. The libraries
/// have hooks of the kernel's initialization and files of procfs (<c>[KernelInit]</c>, <c>[ProcFile]</c>) and may
/// have the kernel's input driver (<c>[KernelInput]</c>), as Rulidot's own module linker takes them.
/// </summary>
internal static class ModulesCommand
{
    /// <summary>The provider of the hooks, which <c>rilica compile</c> takes with <c>--provider</c>.</summary>
    public const string HooksFile = KernelModules.HooksAssemblyName + ".dll";

    /// <summary>The factory of the libraries' input driver, a provider that follows the one of the standard driver.</summary>
    public const string InputFile = KernelModules.InputAssemblyName + ".dll";

    /// <summary>The hooks for the C of the kernel's side: <c>eng/kernel/rulidot/hooks.c</c> is compiled after it.</summary>
    public const string HookListFile = "hooks.h";

    /// <summary>
    /// Writes into a directory what the libraries have: of hooks <see cref="HooksFile"/> and
    /// <see cref="HookListFile"/>, of an input driver <see cref="InputFile"/>. What the libraries do not have is not
    /// there afterwards, so that a build can go by which files there are.
    /// </summary>
    /// <param name="libraries">The libraries' assemblies.</param>
    /// <param name="api">The assembly the libraries are written against (Rulidot.Kernel.Modules.dll).</param>
    /// <param name="output">The directory to write into.</param>
    /// <param name="log">Where what was found is said.</param>
    public static int Run(IReadOnlyList<string> libraries, string api, string output, TextWriter log)
    {
        if (libraries.Count == 0)
        {
            Console.Error.WriteLine("rilica: error: no libraries");
            return 2;
        }

        try
        {
            var modules = KernelModules.Read(
                KernelModuleApi.Read(File.ReadAllBytes(api), api),
                [.. libraries.Select(static library => (library, File.ReadAllBytes(library)))]);

            Directory.CreateDirectory(output);
            Write(Path.Combine(output, HooksFile), modules.WriteHooksProvider());
            Write(Path.Combine(output, HookListFile), modules.WriteHookList() is { } list ? System.Text.Encoding.UTF8.GetBytes(list) : null);
            Write(Path.Combine(output, InputFile), modules.WriteInputProvider());

            if (modules.Hooks.Count > 0)
            {
                log.WriteLine($"{HooksFile}, {HookListFile}: {modules.Hooks.Count} {(modules.Hooks.Count == 1 ? "hook" : "hooks")}, each writing up to {modules.Api.HookCapacity} bytes");
                foreach (var hook in modules.Hooks)
                {
                    string what = hook.FileName is null ? "at the initialization" : "/proc/" + hook.FileName;
                    log.WriteLine($"  {hook.Number,3}  {what}: {hook} ({hook.Library})");
                }
            }

            if (modules.InputDriver is { } driver)
            {
                log.WriteLine($"{InputFile}: the input driver {driver.TypeName} ({driver.Library})");
            }

            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CompileException)
        {
            Console.Error.WriteLine($"rilica: error: {e.Message}");
            return 1;
        }
    }

    private static void Write(string path, byte[]? content)
    {
        if (content is null)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllBytes(path, content);
        }
    }
}
