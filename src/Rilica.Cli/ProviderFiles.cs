using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Rilica.Compiler;
using Rilica.Compiler.Rulidot;

namespace Rilica.Cli;

/// <summary>The assemblies a command line gives as providers of a program's import modules (<c>--provider</c>).</summary>
internal static class ProviderFiles
{
    /// <summary>
    /// Reads the providers of the files in their order. A provider may open an object of a class of another assembly:
    /// that assembly is one of the files, or lies beside the provider's as <c>NAME.dll</c>. A module is answered once:
    /// a later file's provider takes the place of an earlier one's for the same module, which is how a kernel's own
    /// factory of its input driver follows the assembly that has the standard one.
    /// </summary>
    /// <exception cref="CompileException">A file is no assembly, names no provider, or names one that is not one.</exception>
    /// <exception cref="IOException">A file cannot be read.</exception>
    public static List<ImportProvider> Read(IReadOnlyList<string> paths)
    {
        var files = new List<(string Path, byte[] Image)>();
        var byName = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            byte[] image = File.ReadAllBytes(path);
            files.Add((path, image));
            if (NameOf(image) is { } name)
            {
                byName.TryAdd(name, image);
            }
        }

        var providers = new List<ImportProvider>();
        foreach (var (path, image) in files)
        {
            var found = ImportProvider.ReadAll(image, path, name => byName.TryGetValue(name, out byte[]? given) ? given : Beside(path, name));
            if (found.Count == 0)
            {
                throw new CompileException($"{path} names no provider of an import module (the assembly metadata {ImportProvider.MetadataKey})");
            }

            foreach (var provider in found)
            {
                int earlier = providers.FindIndex(other => other.Module == provider.Module);
                if (earlier < 0)
                {
                    providers.Add(provider);
                }
                else
                {
                    providers[earlier] = provider;
                }
            }
        }

        return providers;
    }

    /// <summary>The name of the assembly a file is, or null when it is none (which the provider's reader then says).</summary>
    private static string? NameOf(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image));
            if (!pe.HasMetadata)
            {
                return null;
            }

            var metadata = pe.GetMetadataReader();
            return metadata.IsAssembly ? metadata.GetString(metadata.GetAssemblyDefinition().Name) : null;
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static byte[]? Beside(string path, string name)
    {
        // (an assembly's name is no path: one with a separator in it is not looked for)
        if (name.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) >= 0)
        {
            return null;
        }

        string beside = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", name + ".dll");
        return File.Exists(beside) ? File.ReadAllBytes(beside) : null;
    }
}
