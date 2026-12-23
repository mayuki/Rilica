using Rilica.Linker.Script;
using Rilica.TestSupport;

namespace Rilica.Linker.Tests;

public class LinkMapComparisonTests
{
    // The map of wasm-ld's link of a kernel, cut short: sections of the module without an address, the code's
    // functions without one, then the data's segments, each a description of the script, with their pieces
    private const string OfWasmLd =
        """
            Addr      Off     Size Out     In      Symbol
               -        8     129d TYPE
               -     cdf8   7b1f5a CODE
               -     e90d       72         vmlinux.a(init/version.o):(early_hostname)
               -     e90d       72                 early_hostname
               -   7bed52   17cc2c DATA
           18050   7c6da0     1e4c .init.data.5
           18050   7c6da8       50         vmlinux.a(init/main.o):(.init.rodata)
           18050   7c6da8        e                 __setup_str_set_reset_devices
           1805e   7c6db6        6                 __setup_str_debug_kernel
           180a0   7c6df8        9         vmlinux.a(init/version.o):(.init.rodata)
           180a0   7c6df8        9                 __setup_str_early_hostname
           18140   7c6e98      d28         vmlinux.a(arch/wasm/kernel/vdso/vdso-image.o):(.init.rodata.kw_vdso)
           18140   7c6e98      d28                 kw_vdso_start
          1e3fb0   93a972     1000         /build/wasm/cpu/libcpu.a(cpu.o):(.bss.words)
          1e3fb0   93a972     1000                 words
          1e4fb0   7bed52        0         vmlinux.a(arch/wasm/kernel/entry.o):(.globals)
          1e4fb0   7bed52        0 .bss.bonus
               -   93b97e    7e899 CUSTOM(name)

        """;

    [Fact]
    public void ReadsThePiecesAndTheSymbolsThatHaveAnAddress()
    {
        var map = ReadMap.Read(new StringReader(OfWasmLd));

        Assert.Equal(
        [
            new MapEntry(0x18050, 0x50, "vmlinux.a(init/main.o)", ".init.rodata"),
            new MapEntry(0x180a0, 0x9, "vmlinux.a(init/version.o)", ".init.rodata"),
            new MapEntry(0x18140, 0xd28, "vmlinux.a(arch/wasm/kernel/vdso/vdso-image.o)", ".init.rodata.kw_vdso"),
            // (an archive named by a path is known by its file's name: two builds keep theirs in directories of their own)
            new MapEntry(0x1e3fb0, 0x1000, "libcpu.a(cpu.o)", ".bss.words"),
            new MapEntry(0x1e4fb0, 0, "vmlinux.a(arch/wasm/kernel/entry.o)", ".globals"),
        ],
        map.Pieces);
        Assert.Equal(
        [
            new MapEntry(0x18050, 0xe, "vmlinux.a(init/main.o)", "__setup_str_set_reset_devices"),
            new MapEntry(0x1805e, 0x6, "vmlinux.a(init/main.o)", "__setup_str_debug_kernel"),
            new MapEntry(0x180a0, 0x9, "vmlinux.a(init/version.o)", "__setup_str_early_hostname"),
            new MapEntry(0x18140, 0xd28, "vmlinux.a(arch/wasm/kernel/vdso/vdso-image.o)", "kw_vdso_start"),
            new MapEntry(0x1e3fb0, 0x1000, "libcpu.a(cpu.o)", "words"),
        ],
        map.Symbols);
    }

    [Fact]
    public void ReadsTheMapOfItsOwnLink()
    {
        var linker = new Linker(new LinkOptions
        {
            Script = ScriptParser.Parse("SECTIONS { . = 0x20000; .rodata : { *(.rodata .rodata.*) } .data : { *(.data .data.*) } .bss : { *(.bss .bss.*) } }"),
        });
        linker.Add(Llvm.ModuleLoader.Load(
            Clang.CompileToBitcode("""const char banner[] = "map"; long counter = 3; static long one(void) { return 1; } long (*handler)(void) = one; int zeroed[4];"""),
            "/somewhere/libfirst.a(first.o)"));
        var program = linker.Link();
        var text = new StringWriter();
        LinkMap.Write(program, text);

        var map = ReadMap.Read(new StringReader(text.ToString()));

        // (the table of functions that follows the data is not read as data)
        Assert.Equal(
            program.Chunks.Select(static chunk => new MapEntry(chunk.Address, chunk.Size, "libfirst.a(first.o)", chunk.Section)),
            map.Pieces);
        Assert.Equal(["banner", "counter", "handler", "zeroed"], map.Symbols.Select(static symbol => symbol.Name));
        Assert.Equal(0x20008, map.Symbols[1].Address);
    }

    [Fact]
    public void TellsWhereTwoMapsOfOneProgramDiffer()
    {
        var theirs = ReadMap.Read(new StringReader(OfWasmLd));

        // The same against itself
        var same = LinkMapComparison.Compare(theirs, theirs);
        Assert.True(same.Agrees);
        Assert.Equal((5, 5, 0, 0), (same.PiecesInBoth, same.PiecesSame, same.PiecesElsewhere, same.PiecesOfAnotherSize));
        Assert.Equal((5, 5), (same.SymbolsInBoth, same.SymbolsSame));

        // Another link of it: a piece elsewhere with its symbol, a piece of another size, a label that only one
        // lists, a piece without a size that only one has (which is no difference of the layout), and one with a size
        var ours = ReadMap.Read(new StringReader(
            """
                Addr      Off     Size Out     In      Symbol
               18050        -     1e4c .init.data
               18050        -       50         vmlinux.a(init/main.o):(.init.rodata)
               18050        -        e                 __setup_str_set_reset_devices
               1805e        -        6                 __setup_str_debug_kernel
               180b0        -        9         vmlinux.a(init/version.o):(.init.rodata)
               180b0        -        9                 __setup_str_early_hostname
               18140        -      d30         vmlinux.a(arch/wasm/kernel/vdso/vdso-image.o):(.init.rodata.kw_vdso)
               18140        -      d30                 .L.init.rodata.kw_vdso.0
              1e3fb0        -     1000         /build/rilica/cpu/libcpu.a(cpu.o):(.bss.words)
              1e3fb0        -     1000                 words
              1e5000        -       10         vmlinux.a(lib/extra.o):(.bss.extra)

               Table Function
                   1 vmlinux.a(init/main.o):(set_reset_devices)
            """));
        var comparison = LinkMapComparison.Compare(ours, theirs);

        Assert.False(comparison.Agrees);
        Assert.Equal((4, 2, 1, 1), (comparison.PiecesInBoth, comparison.PiecesSame, comparison.PiecesElsewhere, comparison.PiecesOfAnotherSize));
        Assert.Equal([new MapEntry(0x1e5000, 0x10, "vmlinux.a(lib/extra.o)", ".bss.extra")], comparison.PiecesOnlyHere);
        Assert.Equal([new MapEntry(0x1e4fb0, 0, "vmlinux.a(arch/wasm/kernel/entry.o)", ".globals")], comparison.PiecesOnlyThere);
        Assert.Equal((4, 3, 1), (comparison.SymbolsInBoth, comparison.SymbolsSame, comparison.SymbolsElsewhere));
        Assert.Equal([".L.init.rodata.kw_vdso.0"], comparison.SymbolsOnlyHere.Select(static symbol => symbol.Name));
        Assert.Equal(["kw_vdso_start"], comparison.SymbolsOnlyThere.Select(static symbol => symbol.Name));

        var report = new StringWriter();
        comparison.Write(report);
        string text = report.ToString();
        Assert.Contains("pieces of data in both: 4; at the same address with the same size: 2, at another address: 1, of another size: 1", text);
        Assert.Contains("vmlinux.a(init/version.o):(.init.rodata): 180b0 here, 180a0 there", text);
        Assert.Contains("vmlinux.a(arch/wasm/kernel/vdso/vdso-image.o):(.init.rodata.kw_vdso): d30 bytes here, d28 there", text);
        Assert.Contains("only here: 1\n", text);
        Assert.Contains("vmlinux.a(lib/extra.o):(.bss.extra) at 1e5000, 10 bytes", text);
        Assert.Contains("symbols in both: 4; at the same address: 3, at another: 1", text);

        // A piece without a size that one linker lists and the other does not is no difference of the layout
        var withoutTheEmpty = ReadMap.Read(new StringReader(OfWasmLd.Replace("  1e4fb0   7bed52        0         vmlinux.a(arch/wasm/kernel/entry.o):(.globals)\n", "")));
        Assert.Equal(4, withoutTheEmpty.Pieces.Count);
        Assert.True(LinkMapComparison.Compare(withoutTheEmpty, theirs).Agrees);
    }
}
