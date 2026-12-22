namespace Rilica.Wasm;

/// <summary>
/// The custom sections of a WebAssembly module: bytes under a name, which mean nothing to the format. A kernel
/// file of the unkernel port carries its initramfs, command line and data disk so.
/// </summary>
public static class WasmSections
{
    /// <summary>The content of the first custom section of a name, or null when the module has none.</summary>
    /// <exception cref="WasmObjectException">The bytes are no module, or end in the middle of a section.</exception>
    public static byte[]? FindCustom(ReadOnlySpan<byte> module, string name)
    {
        var reader = Open(module);
        while (!reader.AtEnd)
        {
            byte id = reader.ReadByte();
            var section = new WasmReader(reader.ReadBytes(reader.ReadIndex()));
            if (id == 0 && section.ReadName() == name)
            {
                return section.ReadBytes(section.Length - section.Position).ToArray();
            }
        }

        return null;
    }

    /// <summary>The names of a module's custom sections, in their order.</summary>
    public static IReadOnlyList<string> CustomNames(ReadOnlySpan<byte> module)
    {
        var names = new List<string>();
        var reader = Open(module);
        while (!reader.AtEnd)
        {
            byte id = reader.ReadByte();
            var section = new WasmReader(reader.ReadBytes(reader.ReadIndex()));
            if (id == 0)
            {
                names.Add(section.ReadName());
            }
        }

        return names;
    }

    private static WasmReader Open(ReadOnlySpan<byte> module)
    {
        if (!WasmObjectReader.IsWasm(module))
        {
            throw new WasmObjectException("the file is no WebAssembly module");
        }

        return new WasmReader(module, 8);
    }
}
