using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using TypeReferenceHandle = System.Reflection.Metadata.TypeReferenceHandle;

namespace Rilica.Compiler;

// A program that an application runs and that is a process by itself as well. Its host is an assembly of its own, since the
// application has the types of that too; so that the program is one file all the same where nobody else brings the host, it has
// that file with it.
internal sealed partial class ModuleCompiler
{
    /// <summary>
    /// How much is tried to make them small, of 0 to 11. The highest makes them 7% smaller, and takes 1.2 s of every compilation for it
    /// where this takes 0.05.
    /// </summary>
    private const int CompressionQuality = 9;

    private TypeReferenceHandle CarriedAssembliesType => Writer.GetTypeReference(_runtime, "Rilica.Runtime", "CarriedAssemblies");

    /// <summary>What the program refers to: the host and what else its imports are bound to.</summary>
    private IEnumerable<string> NamesToCarry => Options.Hosted is { } hosted && Options.Main is not null
        ? Options.ImportBindings.Values.Select(static binding => binding.AssemblyName).Prepend(hosted.HostAssembly).Distinct(StringComparer.OrdinalIgnoreCase)
        : [];

    /// <summary>
    /// These with those of the references that they need themselves. (The runtime is one of them, beside the parts of it that are the
    /// program's.)
    /// </summary>
    private List<ReferenceAssembly> CarriedAssemblies
    {
        get
        {
            var carried = new List<ReferenceAssembly>();
            foreach (string name in NamesToCarry)
            {
                Add(name);
            }

            return carried;

            void Add(string name)
            {
                if (Options.References.Find(reference => reference.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } assembly && !carried.Contains(assembly))
                {
                    carried.Add(assembly);
                    using var file = new PEReader(assembly.Image);
                    var metadata = file.GetMetadataReader();
                    foreach (var reference in metadata.AssemblyReferences)
                    {
                        Add(metadata.GetString(metadata.GetAssemblyReference(reference).Name));
                    }
                }
            }
        }
    }

    private void CheckCarriedAssemblies()
    {
        if (NamesToCarry.FirstOrDefault(name => !Options.References.Exists(reference => reference.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) is { } missing)
        {
            throw new CompileException($"the assembly {missing} is not given to the compiler, and a program that is a process by itself is to have it with it");
        }
    }

    /// <summary>The resources that <c>Rilica.Runtime.CarriedAssemblies</c> finds the assemblies in.</summary>
    private List<(string Name, byte[] Content)> Carry()
    {
        var resources = CarriedAssemblies.ConvertAll(static assembly => (Name: $"{assembly.Name}.dll.br", Content: Compress(assembly.Image.AsSpan())));
        if (resources.Count > 0)
        {
            _logger.LogInformation("Put {Resources} into the assembly ({Bytes} bytes)", string.Join(", ", resources.Select(static resource => resource.Name)), resources.Sum(static resource => resource.Content.Length));

            // What is trimmed or compiled ahead has the host in it already, and finds no assembly while it runs
            string removals = string.Concat(resources.Select(static resource => $"<resource {new XAttribute("name", resource.Name)} action=\"remove\"/>"));
            var name = new XAttribute("fullname", Options.AssemblyName);
            resources.Add(("ILLink.Substitutions.xml", Encoding.UTF8.GetBytes($"<linker><assembly {name}>{removals}</assembly></linker>")));
        }

        return resources;
    }

    /// <summary>The number of bytes, and Brotli's of these.</summary>
    private static byte[] Compress(ReadOnlySpan<byte> image)
    {
        const int Window = 22;
        byte[] compressed = new byte[sizeof(int) + BrotliEncoder.GetMaxCompressedLength(image.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(compressed, image.Length);
        return BrotliEncoder.TryCompress(image, compressed.AsSpan(sizeof(int)), out int length, CompressionQuality, Window)
            ? compressed[..(sizeof(int) + length)]
            : throw new CompileException("the assemblies that the program is to have with it cannot be compressed");
    }
}
