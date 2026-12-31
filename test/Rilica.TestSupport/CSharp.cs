using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Rilica.TestSupport;

/// <summary>Compiles C# for the tests: a library of hooks for a kernel, or what uses a compiled program, as its author's build would make it.</summary>
public static class CSharp
{
    private static readonly Lazy<MetadataReference[]> s_framework = new(() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "System.Memory.dll" or "System.Collections.dll"
                or "System.Diagnostics.Process.dll" or "System.ComponentModel.Primitives.dll")
            .Select(static path => MetadataReference.CreateFromFile(path))]);

    /// <summary>The stand-in of the tests for the assembly that such a library is written against.</summary>
    public static byte[] KernelModulesApi { get; } = File.ReadAllBytes(typeof(global::Rulidot.Kernel.Modules.ModuleImports).Assembly.Location);

    /// <summary>Compiles a library against the framework, the stand-in for Rulidot.Kernel.Modules and what else is given.</summary>
    public static byte[] CompileLibrary(string assemblyName, string source, params byte[][] references)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            [.. s_framework.Value, MetadataReference.CreateFromImage(KernelModulesApi), .. references.Select(static image => MetadataReference.CreateFromImage(image))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                "the C# of a test does not compile:\n" + string.Join('\n', result.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error)));
        }

        return stream.ToArray();
    }
}
