using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Rilica.Runtime;

/// <summary>
/// What a program has its host by where no assembly of the host is beside it: compressed files that are resources of the
/// program's assembly. It is for the code that <c>rilica compile --executable --hosted</c> makes, and nothing for others to use.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class CarriedAssemblies
{
    /// <summary>
    /// Has the runtime find them. It asks only for what it finds nowhere else: an assembly of the host's that is beside the program,
    /// or that an application has, stays the one that is used.
    /// </summary>
    public static void Provide()
    {
        // (what is compiled ahead loads nothing)
        if (RuntimeFeature.IsDynamicCodeSupported && AssemblyLoadContext.GetLoadContext(typeof(CarriedAssemblies).Assembly) is { } context)
        {
            context.Resolving += Find;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "A trimmed program has its host in the same file, and does not have these resources.")]
    private static unsafe Assembly? Find(AssemblyLoadContext context, AssemblyName name)
    {
        // (the type is one of the program's assembly, which this class is put into)
        if (typeof(CarriedAssemblies).Assembly.GetManifestResourceStream(name.Name + ".dll.br") is not UnmanagedMemoryStream resource)
        {
            return null;
        }

        using (resource)
        {
            var content = new ReadOnlySpan<byte>(resource.PositionPointer, (int)resource.Length);
            byte[] image = new byte[BinaryPrimitives.ReadInt32LittleEndian(content)];
            return BrotliDecoder.TryDecompress(content[sizeof(int)..], image, out int length) && length == image.Length
                ? context.LoadFromStream(new MemoryStream(image))
                : throw new BadImageFormatException($"The assembly {name.Name} that the program has with it is damaged.");
        }
    }
}
