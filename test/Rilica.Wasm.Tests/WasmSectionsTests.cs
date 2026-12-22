using System.Text;

namespace Rilica.Wasm.Tests;

public class WasmSectionsTests
{
    private static byte[] Module(params (byte Id, byte[] Content)[] sections)
    {
        var module = new List<byte> { 0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0 };
        foreach (var (id, content) in sections)
        {
            module.Add(id);
            module.Add((byte)content.Length);
            module.AddRange(content);
        }

        return [.. module];
    }

    private static byte[] Custom(string name, params byte[] content) => [(byte)name.Length, .. Encoding.ASCII.GetBytes(name), .. content];

    [Fact]
    public void FindsACustomSectionByItsName()
    {
        byte[] module = Module(
            (0, Custom("first", 1, 2, 3)),
            (1, [0]),
            (0, Custom("unkernel.cmdline", (byte)'h', (byte)'i')),
            (0, Custom("empty")));

        Assert.Equal<byte>([1, 2, 3], WasmSections.FindCustom(module, "first")!);
        Assert.Equal("hi", Encoding.ASCII.GetString(WasmSections.FindCustom(module, "unkernel.cmdline")!));
        Assert.Empty(WasmSections.FindCustom(module, "empty")!);
        Assert.Null(WasmSections.FindCustom(module, "missing"));
        Assert.Equal(["first", "unkernel.cmdline", "empty"], WasmSections.CustomNames(module));
    }

    [Fact]
    public void AFileThatIsNoModuleOrEndsInASectionIsReported()
    {
        Assert.Throws<WasmObjectException>(() => WasmSections.FindCustom([1, 2, 3, 4, 5, 6, 7, 8], "any"));
        byte[] cut = Module((0, Custom("first", 1, 2, 3)))[..^2];
        Assert.Throws<WasmObjectException>(() => WasmSections.FindCustom(cut, "first"));
    }
}
