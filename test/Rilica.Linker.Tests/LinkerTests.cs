using System.Buffers.Binary;
using Rilica.IR;
using Rilica.Linker.Script;
using Rilica.TestSupport;

namespace Rilica.Linker.Tests;

public class LinkerTests
{
    private static LinkedProgram Link(LinkOptions? options, params string[] sources)
    {
        var linker = new Linker(options);
        for (int i = 0; i < sources.Length; i++)
        {
            linker.Add(Clang.CompileToModule(sources[i]));
        }

        return linker.Link();
    }

    private static long Address(LinkedProgram program, string name) =>
        program.TryGetSymbolAddress(name, out long address) ? address : throw new InvalidOperationException($"no symbol {name}");

    private static byte[] Memory(LinkedProgram program, long address, int length)
    {
        var bytes = new byte[length];
        foreach (var segment in program.DataSegments)
        {
            long from = Math.Max(address, segment.Address), to = Math.Min(address + length, segment.Address + segment.Bytes.Length);
            for (long a = from; a < to; a++)
            {
                bytes[a - address] = segment.Bytes[a - segment.Address];
            }
        }

        return bytes;
    }

    [Fact]
    public void ResolvesSymbolsAcrossModulesAndPrefersStrongDefinitions()
    {
        var program = Link(
            null,
            """
            extern int shared;
            __attribute__((weak)) int chosen = 1;
            int *where(void) { return &shared; }
            """,
            """
            int shared = 42;
            int chosen = 2;
            """);

        Assert.Equal(42, BinaryPrimitives.ReadInt32LittleEndian(Memory(program, Address(program, "shared"), 4)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(Memory(program, Address(program, "chosen"), 4)));

        var declaration = program.Modules[0].Globals.Single(g => g.Name == "shared");
        Assert.Same(program.Modules[1].Globals.Single(g => g.Name == "shared"), declaration.Resolved);
    }

    [Fact]
    public void ReportsDuplicateAndUndefinedSymbols()
    {
        var duplicate = Assert.Throws<LinkException>(() => Link(null, "int twice = 1;", "int twice = 2;"));
        Assert.Contains("duplicate symbol: twice", duplicate.Message);

        var undefined = Assert.Throws<LinkException>(() => Link(null, "extern int nowhere; int *get(void) { return &nowhere; }"));
        Assert.Contains("nowhere", undefined.Message);
    }

    [Fact]
    public void WritesPointersAndFunctionNumbersIntoTheImage()
    {
        var program = Link(
            null,
            """
            static int first(void) { return 1; }
            static int second(void) { return 2; }
            int target[4] = { 10, 20, 30, 40 };
            int *pointer = &target[2];
            int (*handlers[2])(void) = { second, first };
            extern void host(void);
            void (*imported)(void) = host;
            """);

        long target = Address(program, "target");
        Assert.Equal(target + 8, BinaryPrimitives.ReadInt64LittleEndian(Memory(program, Address(program, "pointer"), 8)));

        // The table has the functions in the order the program names them, from 1
        long handlers = Address(program, "handlers");
        long second = BinaryPrimitives.ReadInt64LittleEndian(Memory(program, handlers, 8));
        long first = BinaryPrimitives.ReadInt64LittleEndian(Memory(program, handlers + 8, 8));
        Assert.Equal(1, second);
        Assert.Equal(2, first);
        Assert.Equal("second", program.Table[1]!.Name);
        Assert.Equal("first", program.Table[2]!.Name);

        var import = Assert.Single(program.Imports);
        Assert.Equal("host", import.ImportName);
        Assert.Equal("env", import.ImportModule);
        Assert.Equal(3, import.TableIndex);
    }

    [Fact]
    public void WritesPointersOf32BitsIntoTheImage()
    {
        // The target wasm32: a pointer in the data is 4 bytes, and the program says how wide its pointers are
        var linker = new Linker();
        linker.Add(Clang.CompileToModule(
            """
            static int first(void) { return 1; }
            int target[4] = { 10, 20, 30, 40 };
            int *pointers[2] = { &target[2], &target[3] };
            int (*handler)(void) = first;
            """,
            Clang.Triple32,
            []));
        var program = linker.Link();

        Assert.Equal(32, program.PointerBits);
        long target = Address(program, "target"), pointers = Address(program, "pointers");
        Assert.Equal(target + 8, BinaryPrimitives.ReadInt32LittleEndian(Memory(program, pointers, 4)));
        Assert.Equal(target + 12, BinaryPrimitives.ReadInt32LittleEndian(Memory(program, pointers + 4, 4)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(Memory(program, Address(program, "handler"), 4)));
        Assert.Equal(64, Link(null, "int value = 1;").PointerBits);
    }

    [Fact]
    public void RefusesModulesThatDoNotAgreeOnTheWidthOfAPointer()
    {
        var linker = new Linker();
        linker.Add(Clang.CompileToModule("int wide(void) { return 64; }"));
        linker.Add(Clang.CompileToModule("int narrow(void) { return 32; }", Clang.Triple32, []));
        var error = Assert.Throws<LinkException>(linker.Link);
        Assert.Contains("wasm32", error.Message);
        Assert.Contains("wasm64", error.Message);
    }

    [Fact]
    public void LaysDataOutByTheDefaultLayout()
    {
        var program = Link(
            new LinkOptions { DefaultBase = 0x2000, DefaultStackSize = 0x1000 },
            """
            const char text[] = "constant";
            long counter = 7;
            long zeroed[100];
            """);

        long text = Address(program, "text"), counter = Address(program, "counter"), zeroed = Address(program, "zeroed");
        Assert.Equal(0x2000, text);
        Assert.True(text < counter && counter < zeroed);
        Assert.Equal("constant"u8.ToArray(), Memory(program, text, 8));

        // Zero-initialized data is in no segment
        Assert.DoesNotContain(program.DataSegments, s => s.Address + s.Bytes.Length > zeroed);

        long stackHigh = program.ScriptSymbols["__stack_pointer"];
        Assert.Equal(0x1000, stackHigh - program.ScriptSymbols["__stack_low"]);
        Assert.True(stackHigh >= zeroed + 800);
        Assert.Equal(0, stackHigh % 16);

        // What follows the stack is the heap's to begin with (a C library's allocator), up to the end of a page of
        // WebAssembly, where the memory the program asks for ends
        Assert.Equal(stackHigh, program.ScriptSymbols["__heap_base"]);
        long heapEnd = program.ScriptSymbols["__heap_end"];
        Assert.Equal(0x10000, heapEnd);
        Assert.Equal(heapEnd, program.MemoryEnd);
    }

    [Fact]
    public void NamesTheProgramForWhatItRegistersForItsEnd()
    {
        // C++ registers the destructor of a static object with the address of __dso_handle, which names the program
        // that the object is of. No module defines it: the layout does, as wasm-ld does, at the start of the data
        var program = Link(
            new LinkOptions { DefaultBase = 0x2000 },
            """
            extern char __dso_handle;
            const char text[] = "constant";
            char *const handle = &__dso_handle;
            """);

        Assert.Equal(0x2000, program.ScriptSymbols["__dso_handle"]);
        Assert.Equal(0x2000, BinaryPrimitives.ReadInt64LittleEndian(Memory(program, Address(program, "handle"), 8)));
    }

    [Fact]
    public void LaysDataOutByALinkerScript()
    {
        const string Script =
            """
            SECTIONS
            {
              . = 0x10000;
              .init.data : {
                . = ALIGN(16); __setup_start = .; KEEP(*(.init.setup)) __setup_end = .;
                __initcall_start = .; KEEP(*(.initcall1.init)) KEEP(*(.initcall0.init)) __initcall_end = .;
              }
              . = ALIGN(4096);
              .rodata : { __start_rodata = .; *(.rodata) *(.rodata.*) }
              .data : { *(.data .data.[0-9a-zA-Z_]* .data..L*) }
              _edata = .;
              .bss : { . = ALIGN(4096); *(.bss..page_aligned) *(.bss .bss.[0-9a-zA-Z_]*) }
              _end = .;
              /DISCARD/ : { *(.discard) *(.discard.*) }
            }
            alias_of_value = value;
            """;

        var program = Link(
            new LinkOptions { Script = ScriptParser.Parse(Script) },
            """
            struct setup { const char *name; int (*handler)(void); };
            static int on_a(void) { return 1; }
            static struct setup a __attribute__((section(".init.setup"), used)) = { "a", on_a };
            static int (*call_a)(void) __attribute__((section(".initcall1.init"), used)) = on_a;
            long value = 5;
            extern char __setup_start[], __setup_end[], _end[];
            long setup_bytes(void) { return __setup_end - __setup_start; }
            char *end(void) { return _end; }
            """,
            """
            struct setup { const char *name; int (*handler)(void); };
            static int on_b(void) { return 2; }
            static struct setup b __attribute__((section(".init.setup"), used)) = { "b", on_b };
            static int (*call_b)(void) __attribute__((section(".initcall0.init"), used)) = on_b;
            static int dropped __attribute__((section(".discard"), used)) = 99;
            char page[4096] __attribute__((section(".bss..page_aligned"), aligned(4096)));
            long late;
            """);

        // The two modules' entries of one section follow each other in the order of the link
        long start = program.ScriptSymbols["__setup_start"], end = program.ScriptSymbols["__setup_end"];
        Assert.Equal(0x10000, start);
        Assert.Equal(32, end - start);

        // The initcalls are in the order of the script's descriptions, not of the modules
        long calls = program.ScriptSymbols["__initcall_start"];
        Assert.Equal(16, program.ScriptSymbols["__initcall_end"] - calls);
        long firstCall = BinaryPrimitives.ReadInt64LittleEndian(Memory(program, calls, 8));
        long secondCall = BinaryPrimitives.ReadInt64LittleEndian(Memory(program, calls + 8, 8));
        Assert.Equal("on_a", program.Table[(int)firstCall]!.Name);
        Assert.Equal("on_b", program.Table[(int)secondCall]!.Name);

        Assert.Equal(0x11000, program.ScriptSymbols["__start_rodata"]);
        Assert.Equal(Address(program, "value"), program.ScriptSymbols["alias_of_value"]);
        Assert.Equal(0, Address(program, "page") % 4096);
        Assert.True(Address(program, "late") >= Address(program, "page") + 4096);
        Assert.Equal(Address(program, "late") + 8, program.ScriptSymbols["_end"]);
        Assert.Equal(program.ScriptSymbols["_end"], program.MemoryEnd);

        // What the script discards has no address
        var dropped = program.Modules[1].Globals.Single(g => g.Name == "dropped");
        Assert.Throws<LinkException>(() => program.AddressOf(dropped));
    }

    [Fact]
    public void TakesAnArchiveMemberOnlyWhenItIsNeeded()
    {
        var linker = new Linker();
        linker.Add(Clang.CompileToModule("extern int needed(void); int use(void) { return needed(); }"));
        linker.AddArchive(
        [
            Clang.CompileToModule("int needed(void) { return 1; }"),
            Clang.CompileToModule("int unused(void) { return 2; }"),
        ]);

        var program = linker.Link();
        Assert.Equal(2, program.Modules.Count);
        Assert.True(program.Definitions.ContainsKey("needed"));
        Assert.False(program.Definitions.ContainsKey("unused"));
        Assert.Empty(program.Imports);
    }

    [Fact]
    public void TakesWhatTwoArchivesDefineFromTheFirstOfThem()
    {
        // A library before the C library that has another printf: the first archive to define a name is where the
        // name is taken from, also when it is a member of the later archive that asks for it
        var linker = new Linker();
        linker.Add(Clang.CompileToModule("extern int entry(void); int use(void) { return entry(); }"));
        linker.AddArchive([Clang.CompileToModule("int helper(void) { return 1; }")]);
        linker.AddArchive(
        [
            Clang.CompileToModule("extern int helper(void); int entry(void) { return helper(); }"),
            Clang.CompileToModule("int helper(void) { return 2; } int other(void) { return 3; }"),
        ]);

        var program = linker.Link();
        Assert.Equal(3, program.Modules.Count);
        Assert.False(program.Definitions.ContainsKey("other"));
        var helper = Assert.IsType<IR.Function>(program.Definitions["helper"]);
        Assert.Same(program.Modules[2], helper.Parent);
        Assert.DoesNotContain(program.Modules, static module => module.Functions.Any(static f => f.Name == "other"));
    }

    [Fact]
    public void ExportsFunctionsAndAddresses()
    {
        var options = new LinkOptions();
        options.Exports.Add("banner");
        options.Exports.Add("start");
        options.ExportsIfDefined.Add("missing");
        var program = Link(
            options,
            """
            const char banner[] = "hello";
            void start(void) {}
            __attribute__((export_name("renamed"))) int internal_name(void) { return 3; }
            """);

        Assert.Equal(["start", "renamed"], program.FunctionExports.Select(e => e.Name));
        Assert.Equal("internal_name", program.FunctionExports[1].Target.Name);
        var address = Assert.Single(program.AddressExports);
        Assert.Equal("banner", address.Name);
        Assert.Equal(Address(program, "banner"), address.Address);
    }

    [Fact]
    public void ASharedMemoryHasAWordThatGuardsItsInitialization()
    {
        const string Source = "char text[] = \"abcde\"; long zeros[4];";
        var options = new LinkOptions { SharedMemory = true, MaxMemory = 1L << 32 };
        options.ExportsIfDefined.Add(Linker.InitFlagSymbol);
        var shared = Link(options, Source);

        // After everything the layout placed, where nothing of the program is, and aligned as a word is
        long flag = Address(shared, Linker.InitFlagSymbol);
        Assert.True(shared.SharedMemory);
        Assert.Equal(0, flag % 4);
        Assert.True(flag >= Address(shared, "zeros") + 32);
        Assert.Equal(flag + 4, shared.MemoryEnd);
        Assert.Equal(flag, Assert.Single(shared.AddressExports).Address);
        Assert.Equal(1L << 32, shared.MaxMemory);

        var alone = Link(new LinkOptions(), Source);
        Assert.False(alone.SharedMemory);
        Assert.False(alone.TryGetSymbolAddress(Linker.InitFlagSymbol, out _));
        Assert.Null(alone.MaxMemory);
    }
}
