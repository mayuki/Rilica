using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging.Abstractions;
using Rilica.Compiler;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

public sealed class LdCommandTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-ld-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Object(string name, string source)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, Clang.CompileToBitcode(source));
        return path;
    }

    private string At(string name) => Path.Combine(_directory, name);

    [Fact]
    public void SaysWhatItIsAsABuildReadsIt()
    {
        // Kbuild's ld-version.sh looks for the word LLD and takes the next as the version
        string[] words = LdCommand.VersionLine().Split(' ');
        int lld = Array.IndexOf(words, "LLD");
        Assert.True(lld > 0);
        Assert.True(Version.TryParse(words[lld + 1], out _));
    }

    [Fact]
    public void WritesAnEmptyObjectForARelocatableLink()
    {
        string output = At("vmlinux.o");
        Assert.Equal(0, LdCommand.Run(["-m", "wasm64", "-r", "-o", output, "--whole-archive", Object("a.o", "int a;"), "--no-whole-archive", "--error-limit=0"]));

        // What the kernel's modpost takes for an object of WebAssembly, with nothing in it
        Assert.Equal<byte>([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00], File.ReadAllBytes(output));
    }

    [Fact]
    public void RefusesAnOptionItDoesNotKnowAsWasmLdDoes()
    {
        // A build finds out what a linker can do by whether it takes an option
        Assert.Equal(1, LdCommand.Run(["--no-warn-rwx-segments", "-v"]));
        Assert.Equal(0, LdCommand.Run(["-mwasm64", "-v"]));
    }

    [Fact]
    public void ReportsWhatALinkLacks()
    {
        string undefined = Object("u.o", "extern int nowhere; int *get(void) { return &nowhere; }");
        Assert.Equal(1, LdCommand.Run(["-o", At("out"), undefined]));
        Assert.False(File.Exists(At("out")));
    }

    [Fact]
    public void WritesABundleOfTheFinalLinkThatCompiles()
    {
        string first = Object("first.o", "extern long twice(long); long answer(void) { return twice(21); } const char banner[] = \"bundle\";");
        string second = Object("second.o", "long twice(long value) { return value * 2; }");
        string script = At("layout.lds");
        File.WriteAllText(script, "SECTIONS { . = 0x20000; .rodata : { *(.rodata .rodata.*) } .data : { *(.data .data.*) } .bss : { *(.bss .bss.*) } _end = .; }");
        string bundle = At("vmlinux");

        Assert.Equal(0, LdCommand.Run(
        [
            "-mwasm64", "--export=answer", "--export=banner", "--export-if-defined=missing", $"--script={script}", "-o", bundle,
            "--whole-archive", first, "--no-whole-archive", second, second,
            "--error-limit=0", "-no-gc-sections", "--no-merge-data-segments", "--no-entry", "--import-memory", "--max-memory=17179869184", "--import-undefined",
        ]));

        Assert.True(LinkBundle.IsBundle(bundle));
        Assert.False(LinkBundle.IsBundle(first));

        // The symbols as nm prints them: the script's and the program's, with the addresses the link gave
        string symbols = LinkBundle.ReadSymbols(bundle);
        Assert.Contains("0000000000020000 R banner\n", symbols);
        Assert.Contains(" A _end\n", symbols);

        var request = LinkBundle.Read(bundle);
        Assert.Equal(2, request.Inputs.Count);
        Assert.Equal(["answer", "banner"], request.Exports);
        Assert.Equal(["missing"], request.ExportsIfDefined);
        Assert.Contains("0x20000", request.Script);

        // What the link said of the memory is kept for whoever describes the program to its host
        Assert.Equal(17179869184, request.MaxMemory);
        Assert.False(request.SharedMemory);

        // The bundle alone is enough to compile from
        File.Delete(first);
        File.Delete(second);
        File.Delete(script);
        string assemblyPath = At("program.dll");
        Assert.Equal(0, CompileCommand.Run(LinkBundle.Read(bundle), new CompilerOptions { AssemblyName = "program" }, executable: null, assemblyPath, NullLogger.Instance));

        var context = new AssemblyLoadContext("bundle", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(assemblyPath)));
            using var memory = LinearMemory.Allocate(1 << 20);
            assembly.GetType("program.Module")!.GetMethod("Initialize")!.Invoke(null, [memory]);
            var exports = assembly.GetType("program.Exports")!;
            Assert.Equal(42L, exports.GetMethod("answer")!.Invoke(null, []));
            Assert.Equal(0x20000L, exports.GetField("banner")!.GetRawConstantValue());
            Assert.Equal("bundle", memory.ReadCString(0x20000));
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void ListsTheBoundsOfSectionsWithTheSymbols()
    {
        string file = Object(
            "bounds.o",
            """
            __attribute__((section("defaults"))) int replaceable(void) { return 1; }
            int entry __attribute__((section("entries"))) = 1;
            extern char __start_defaults[], __stop_defaults[], __start_entries[], __stop_entries[];
            char *bounds[] = { __start_defaults, __stop_defaults, __start_entries, __stop_entries };
            int (*const function)(void) = replaceable;
            """);
        Assert.Equal(0, LdCommand.Run(["-mwasm64", "-o", At("vmlinux"), file]));

        // Those of data are addresses, and those of functions numbers of the table, as the functions' own are
        string[] symbols = LinkBundle.ReadSymbols(At("vmlinux")).Split('\n');
        Assert.Equal(["0000000000000001 T __start_defaults", "0000000000000001 T replaceable", "0000000000000002 T __stop_defaults"], symbols.Take(3));
        string address = symbols.Single(static s => s.EndsWith(" D entry", StringComparison.Ordinal))[..16];
        Assert.Contains($"{address} A __start_entries", symbols);
    }

    [Fact]
    public void WritesAMapOfTheLinkWhereOneIsAskedFor()
    {
        // What a kernel's build passes with CONFIG_VMLINUX_MAP, and what wasm-ld takes: -Map=FILE, -Map FILE, --Map=FILE
        string first = Object("first.o", "const char banner[] = \"map\"; long counter = 3; long get(void) { return counter; }");
        string second = Object("second.o", "static long one(void) { return 1; } long (*handler)(void) = one;");
        string script = At("layout.lds");
        File.WriteAllText(script, "SECTIONS { . = 0x20000; .rodata : { *(.rodata .rodata.*) } .data : { *(.data .data.*) } .bss : { *(.bss .bss.*) } _end = .; }");
        string bundle = At("vmlinux");

        foreach (string[] option in (string[][])[["-Map=" + At("a.map")], ["-Map", At("b.map")], ["--Map=" + At("c.map")]])
        {
            Assert.Equal(0, LdCommand.Run(["-mwasm64", $"--script={script}", .. option, "-o", bundle, first, second]));
        }

        string map = File.ReadAllText(At("a.map"));
        Assert.Equal(map, File.ReadAllText(At("b.map")));
        Assert.Equal(map, File.ReadAllText(At("c.map")));
        Assert.StartsWith("    Addr      Off     Size Out     In      Symbol\n", map);
        Assert.Contains($"   20000        -        4         {first}:(.rodata.banner)\n   20000        -        4                 banner\n", map);
        Assert.Contains($"   20008        -        8         {first}:(.data.counter)\n", map);
        Assert.Contains($"   20010        -        8         {second}:(.data.handler)\n", map);
        Assert.EndsWith($"\n   Table Function\n       1 {second}:(one)\n", map);

        // The same of a link that was kept, with the memory as it is before the program runs
        var output = new StringWriter();
        Assert.Equal(0, MapCommand.Run(bundle, mapPath: null, imagePath: At("image.bin"), output));
        Assert.Equal(map, output.ToString());
        Assert.Equal(0, MapCommand.Run(bundle, mapPath: At("d.map"), imagePath: null, output));
        Assert.Equal(map, File.ReadAllText(At("d.map")));

        // From address 0 to the end of what the layout placed: the constant, the counter, and the function's number
        byte[] image = File.ReadAllBytes(At("image.bin"));
        Assert.Equal(0x20018, image.Length);
        Assert.Equal("map\0"u8, image.AsSpan(0x20000, 4));
        Assert.Equal(3L, BitConverter.ToInt64(image, 0x20008));
        Assert.Equal(1L, BitConverter.ToInt64(image, 0x20010));
        Assert.All(image[..0x20000], static b => Assert.Equal(0, b));

        Assert.Equal(1, MapCommand.Run(first, mapPath: null, imagePath: null, new StringWriter()));

        // Against the map of another link of the program (wasm-ld's, which has the same columns): where the two agree
        var same = new StringWriter();
        Assert.Equal(0, MapCommand.Run(bundle, mapPath: null, imagePath: null, same, comparePath: At("a.map")));
        Assert.Contains("pieces of data in both: 3; at the same address with the same size: 3, at another address: 0, of another size: 0", same.ToString());
        Assert.DoesNotContain("Addr", same.ToString());

        // ... and where they do not
        File.WriteAllText(At("other.map"), map.Replace("   20008        -        8 ", "   2000c        -        8 "));
        var other = new StringWriter();
        Assert.Equal(1, MapCommand.Run(bundle, mapPath: null, imagePath: null, other, comparePath: At("other.map")));
        Assert.Contains("at another address: 1", other.ToString());
        Assert.Contains($"{first}:(.data.counter): 20008 here, 2000c there", other.ToString());
    }

    [Fact]
    public void KeepsThatALinkIsOfASharedMemory()
    {
        string bundle = At("vmlinux");
        Assert.Equal(0, LdCommand.Run(
        [
            "-mwasm64", "--shared-memory", "--export-if-defined=__wasm_init_memory_flag", "--max-memory=4294967296", "-o", bundle,
            Object("a.o", "int counter = 1;"),
        ]));

        var request = LinkBundle.Read(bundle);
        Assert.True(request.SharedMemory);
        Assert.Equal(4294967296, request.MaxMemory);

        // The word that guards the memory's initialization is a symbol of the link, as wasm-ld has it
        Assert.Contains(" A __wasm_init_memory_flag\n", LinkBundle.ReadSymbols(bundle));
        var program = request.Link(NullLogger.Instance);
        Assert.True(program.SharedMemory);
        Assert.Equal("__wasm_init_memory_flag", Assert.Single(program.AddressExports).Name);
        Assert.Equal(1, LdCommand.Run(["--max-memory=lots", "-o", bundle, Object("b.o", "int b;")]));
    }
}
