using System.Buffers.Binary;
using Rilica.IR;
using Rilica.Linker.Script;
using Rilica.Llvm;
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

    /// <summary>
    /// What C defines without a value in several files (<c>-fcommon</c>) is one variable with room for the largest, at the
    /// largest alignment. Such a definition goes before a weak one and after any other, as with lld.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACommonVariableHasRoomForTheLargestDefinition(bool isReversed)
    {
        string[] sources =
        [
            """
            char larger[4];
            __attribute__((aligned(64))) char aligned[4];
            __attribute__((weak)) char weak[2] = { 1, 1 };
            char defined[2] = { 7, 8 };
            char *in_first(int i) { return i == 0 ? larger : i == 1 ? aligned : i == 2 ? weak : defined; }
            """,
            """
            char larger[64], aligned[8], weak[16], defined[32];
            char *in_second(int i) { return i == 0 ? larger : i == 1 ? aligned : i == 2 ? weak : defined; }
            """,
        ];
        var linker = new Linker();
        foreach (string source in isReversed ? sources.Reverse() : sources)
        {
            linker.Add(Clang.CompileToModule(source, "-fcommon"));
        }

        var program = linker.Link();
        Assert.Equal(64, SizeOf("larger"));
        Assert.Equal(8, SizeOf("aligned"));
        Assert.Equal(0, Address(program, "aligned") % 64);
        Assert.Equal(16, SizeOf("weak"));
        Assert.Equal([7, 8], Memory(program, Address(program, "defined"), 2));
        Assert.Equal(2, SizeOf("defined"));

        long SizeOf(string name) => Assert.IsType<GlobalVariable>(Assert.Single(program.Modules
            .SelectMany(static module => module.Globals)
            .Where(variable => variable.Name == name)
            .Select(static variable => variable.Resolved)
            .Distinct())).ValueType.Size;
    }

    [Fact]
    public void ReportsDuplicateAndUndefinedSymbols()
    {
        var duplicate = Assert.Throws<LinkException>(() => Link(null, "int twice = 1;", "int twice = 2;"));
        Assert.Contains("duplicate symbol: twice", duplicate.Message);

        var undefined = Assert.Throws<LinkException>(() => Link(null, "extern int nowhere; int *get(void) { return &nowhere; }"));
        Assert.Contains("nowhere", undefined.Message);
    }

    [Theory]
    [InlineData(Clang.Triple, ProgramTarget.Wasm)]
    [InlineData(Clang.Triple32, ProgramTarget.Wasm)]
    [InlineData("wasm32-wasip1", ProgramTarget.Wasm)]
    [InlineData("aarch64-unknown-linux-musl", ProgramTarget.AArch64Linux)]
    [InlineData("aarch64-linux-gnu", ProgramTarget.AArch64Linux)]
    public void TakesTheTargetFromTheTriple(string triple, ProgramTarget target)
    {
        var linker = new Linker();
        linker.Add(Clang.CompileToModule("int one(void) { return 1; }", triple, []));

        // (IR that names no target goes with what it is linked with, where its pointers of 64 bits do)
        if (!triple.StartsWith("wasm32", StringComparison.Ordinal))
        {
            linker.Add(ModuleLoader.Load("define i32 @two() {\n  ret i32 2\n}\n"u8, "two.ll"));
        }

        Assert.Equal(target, linker.Link().Target);
    }

    [Fact]
    public void TakesIrOfNoTargetForWebAssembly()
    {
        var linker = new Linker();
        linker.Add(ModuleLoader.Load("define i32 @two() {\n  ret i32 2\n}\n"u8, "two.ll"));
        Assert.Equal(ProgramTarget.Wasm, linker.Link().Target);
    }

    [Theory]
    [InlineData("x86_64-unknown-linux-gnu")]
    [InlineData("x86_64-pc-windows-msvc")]
    [InlineData("aarch64-apple-macosx")]
    [InlineData("aarch64_be-unknown-linux-gnu")]
    [InlineData("riscv64-unknown-linux-gnu")]
    public void RefusesAModuleOfAnotherTarget(string triple)
    {
        var linker = new Linker();
        linker.Add(ModuleLoader.Load(System.Text.Encoding.UTF8.GetBytes($"target triple = \"{triple}\"\ndefine i32 @one() {{\n  ret i32 1\n}}\n"), "one.ll"));
        var refused = Assert.Throws<LinkException>(linker.Link);
        Assert.Contains($"one.ll is for {triple}", refused.Message);
        Assert.Contains("wasm32-*, wasm64-* or aarch64-*-linux-*", refused.Message);
    }

    [Theory]
    [InlineData("llvm.sin.f64", "sin")]
    [InlineData("llvm.pow.f128", "powl")]
    [InlineData("llvm.experimental.constrained.exp.f32", "expf")]
    [InlineData("llvm.experimental.constrained.ldexp.f64.i32", "ldexp")]
    [InlineData("llvm.experimental.constrained.fadd.f64", null)]
    [InlineData("llvm.sqrt.f64", null)]
    [InlineData("llvm.thread.pointer", "__rilica_get_tp")]
    [InlineData("llvm.thread.pointer.p0", "__rilica_get_tp")]
    public void KnowsTheFunctionThatAnIntrinsicIsACallOf(string intrinsic, string? function) =>
        Assert.Equal(function, Libcalls.NameOf(intrinsic));

    [Theory]
    [InlineData("llvm.sincos.f64", "sin", "cos")]
    [InlineData("llvm.sincos.f128", "sinl", "cosl")]
    [InlineData("llvm.sin.f32", "sinf")]
    [InlineData("llvm.sqrt.f64")]
    public void KnowsTheFunctionsThatAnIntrinsicStandsFor(string intrinsic, params string[] functions) =>
        Assert.Equal(functions, Libcalls.NamesOf(intrinsic));

    [Fact]
    public void RefusesModulesOfTwoTargets()
    {
        var linker = new Linker();
        linker.Add(Clang.CompileToModule("int one(void) { return 1; }"));
        linker.Add(Clang.CompileToModule("int two(void) { return 2; }", "aarch64-unknown-linux-musl", []));
        var refused = Assert.Throws<LinkException>(linker.Link);
        Assert.Contains("a program is of one target", refused.Message);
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

    [Theory]
    [InlineData(Clang.Triple, 1)]
    [InlineData(Clang.Triple32, 1)]
    [InlineData(Clang.TripleAArch64, 3)]
    public void NoFunctionOfALinuxProgramHasANumberThatStandsForWhatASignalDoes(string triple, int first)
    {
        // (SIG_IGN is 1 and SIG_HOLD 2 where a handler's address could be. WebAssembly's numbers are its linker's.)
        var linker = new Rilica.Linker.Linker(new LinkOptions { ExportAllFunctions = true });
        linker.Add(Clang.CompileToModule(
            """
            void one(void) {}
            __attribute__((section("kept"))) void two(void) {}
            extern void (*__start_kept)(void);
            void (*handlers[2])(void) = { two, one };
            void *begin(void) { return &__start_kept; }
            """,
            triple,
            []));
        var program = linker.Link();

        Assert.Equal(first + 2, program.Table.Count);
        Assert.All(program.Table.Take(first), Assert.Null);
        Assert.Equal(["one", "two"], program.Table.Skip(first).Select(static entry => entry!.Name));
        Assert.Equal(Enumerable.Range(first, 2), program.Table.Skip(first).Select(static entry => entry!.TableIndex));
    }

    [Fact]
    public void AnImportWithoutAPrototypeHasTheTypeThatItIsCalledWith()
    {
        // (as wasi-libc declares sched_yield; what is written so is no function that takes any number of arguments)
        static FunctionType TypeOf(params string[] sources) => Assert.Single(Link(new LinkOptions { ExportAllFunctions = true }, sources).Imports).Type;

        var none = TypeOf("int host(); int f(void) { return host(); }");
        Assert.False(none.IsVarArg);
        Assert.Empty(none.Params);

        var two = TypeOf("int host(); int f(long v) { return host(v, 1.5); }");
        Assert.False(two.IsVarArg);
        Assert.Collection(two.Params, static p => Assert.Equal(64, Assert.IsType<IntType>(p).Bits), static p => Assert.IsType<FloatType>(p));

        // Whose address is taken and which nobody calls has no arguments, and a module that knows the type says it
        Assert.False(TypeOf("int host(); void *f(void) { return (void *)host; }").IsVarArg);
        Assert.Single(TypeOf("int host(); int f(void) { return host(1, 2); }", "int host(int); int g(int v) { return host(v); }").Params);

        Assert.True(TypeOf("int host(const char *, ...); int f(void) { return host(\"\"); }").IsVarArg);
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

    /// <summary>
    /// Elements of a vector that are no whole bytes follow each other bit by bit in memory. The bytes are those that
    /// LLVM writes for AArch64.
    /// </summary>
    [Fact]
    public void WritesVectorsOfNoWholeBytesBitByBit()
    {
        var linker = new Linker();
        linker.Add(ModuleLoader.Load(
            """
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
            target triple = "aarch64-unknown-linux-musl"
            @threes = global <8 x i3> <i3 1, i3 -2, i3 3, i3 -4, i3 0, i3 2, i3 -1, i3 1>
            @truths = global <10 x i1> <i1 1, i1 0, i1 1, i1 1, i1 0, i1 0, i1 0, i1 1, i1 0, i1 1>
            @among_others = global { i8, <3 x i7>, [2 x <4 x i12>] } { i8 -1, <3 x i7> <i7 1, i7 undef, i7 -1>, [2 x <4 x i12>] [<4 x i12> <i12 1, i12 -1, i12 291, i12 1110>, <4 x i12> zeroinitializer] }
            @wide = global <2 x i65> <i65 -1, i65 18446744073709551617>
            @wider = global <3 x i129> <i129 -1, i129 5, i129 -2>
            @computed = global <2 x i4> <i4 trunc (i64 sub (i64 ptrtoint (ptr getelementptr (i8, ptr @wide, i64 5) to i64), i64 ptrtoint (ptr @wide to i64)) to i4), i4 3>
            @address = global <2 x i129> <i129 ptrtoint (ptr getelementptr (i8, ptr null, i64 5) to i129), i129 1>
            """u8,
            "packed.ll"));
        var program = linker.Link();

        Assert.Equal("F1083D00", BytesOf("threes", 4));
        Assert.Equal("8D02", BytesOf("truths", 2));
        Assert.Equal("FF00000001C01F0001F0FF23614500000000000000000000", BytesOf("among_others", 24));
        Assert.Equal("FFFFFFFFFFFFFFFF03000000000000000200000000000000" + "0000000000000000", BytesOf("wide", 32));
        Assert.Equal(
            "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF0B000000000000000000000000000000F8FFFFFFFFFFFFFFFFFFFFFFFFFFFFFF07" + new string('0', 30),
            BytesOf("wider", 64));
        Assert.Equal("35", BytesOf("computed", 1));
        Assert.Equal("05" + new string('0', 30) + "02" + new string('0', 62), BytesOf("address", 48));

        string BytesOf(string name, int size) => Convert.ToHexString(Memory(program, Address(program, name), size));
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
            new LinkOptions { DefaultBase = 0x2000, DefaultStackSize = 0xff8 },
            """
            const char text[] = "constant";
            long counter = 7;
            long zeroed[100];
            """);

        // The stack comes first: one that is too small then ends the program, where it leaves the memory, and does not
        // go on into the program's variables. (The stack pointer begins at a multiple of 16)
        long stackHigh = program.ScriptSymbols["__stack_pointer"];
        Assert.Equal(0x2000, program.ScriptSymbols["__stack_low"]);
        Assert.Equal(0x3000, stackHigh);
        Assert.Equal(stackHigh, program.ScriptSymbols["__stack_high"]);

        long text = Address(program, "text"), counter = Address(program, "counter"), zeroed = Address(program, "zeroed");
        Assert.Equal(stackHigh, text);
        Assert.True(text < counter && counter < zeroed);
        Assert.Equal("constant"u8.ToArray(), Memory(program, text, 8));

        // Zero-initialized data is in no segment
        Assert.DoesNotContain(program.DataSegments, s => s.Address + s.Bytes.Length > zeroed);

        // What follows the data is the heap's to begin with (a C library's allocator), up to the end of a page of
        // WebAssembly, where the memory the program asks for ends
        long heapBase = program.ScriptSymbols["__heap_base"];
        Assert.InRange(heapBase, zeroed + 800, zeroed + 800 + 15);
        Assert.Equal(0, heapBase % 16);
        Assert.Equal(program.ScriptSymbols["__data_end"], zeroed + 800);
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
            new LinkOptions { DefaultBase = 0x2000, DefaultStackSize = 0x1000 },
            """
            extern char __dso_handle;
            const char text[] = "constant";
            char *const handle = &__dso_handle;
            """);

        Assert.Equal(0x3000, program.ScriptSymbols["__dso_handle"]);
        Assert.Equal(0x3000, BinaryPrimitives.ReadInt64LittleEndian(Memory(program, Address(program, "handle"), 8)));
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
    public void TakesWhatTheNeighbouringPatternsMatchInTheOrderOfTheLink()
    {
        const string Script =
            """
            SECTIONS
            {
              . = 0x1000;
              .one : { *(.one.b .one.a) }
              .two : { *(.two.b) *(.two.a) }
              .three : { *(.three.z SORT(.three.s.* .three.t.*) .three.y) }
              .four : { *(EXCLUDE_FILE(*) .four.a) kept = .; *(.four.a) }
            }
            """;

        var program = Link(
            new LinkOptions { Script = ScriptParser.Parse(Script) },
            """
            #define IN(name) __attribute__((section(name), used))
            int one_a1 IN(".one.a") = 1, one_b1 IN(".one.b") = 2;
            int two_a1 IN(".two.a") = 3, two_b1 IN(".two.b") = 4;
            int three_y1 IN(".three.y") = 5, three_t_a1 IN(".three.t.a") = 6, three_s_b1 IN(".three.s.b") = 7, three_z1 IN(".three.z") = 8;
            int four_a1 IN(".four.a") = 9;
            """,
            """
            #define IN(name) __attribute__((section(name), used))
            int one_b2 IN(".one.b") = 1, one_a2 IN(".one.a") = 2;
            int two_a2 IN(".two.a") = 3, two_b2 IN(".two.b") = 4;
            int three_s_b2 IN(".three.s.b") = 5, three_s_a2 IN(".three.s.a") = 6, three_z2 IN(".three.z") = 7;
            """);

        string[] Order(params string[] names) => [.. names.OrderBy(name => Address(program, name))];

        // Patterns in one list are one: each module's chunks stay together, whichever pattern they match
        string[] one = ["one_a1", "one_b1", "one_b2", "one_a2"];
        Assert.Equal(one, Order(one));
        Assert.Equal(0x1000, Address(program, "one_a1"));
        Assert.Equal(0x100c, Address(program, "one_a2"));

        // Each description takes its own
        string[] two = ["two_b1", "two_b2", "two_a1", "two_a2"];
        Assert.Equal(two, Order(two));

        // What a sort holds is sorted as one, by the sections' names; chunks of one name keep the order of the link
        string[] three = ["three_z1", "three_z2", "three_s_a2", "three_s_b1", "three_s_b2", "three_t_a1", "three_y1"];
        Assert.Equal(three, Order(three));

        // The files that are excluded leave their sections to what follows
        Assert.Equal(program.ScriptSymbols["kept"], Address(program, "four_a1"));
    }

    [Fact]
    public void KeepsTheOrderOfTheLinkAmongSectionsOfOneNameThatAreSorted()
    {
        // (more chunks than a sort that is not stable would leave in their order)
        const int Count = 40;
        var linker = new Linker(new LinkOptions
        {
            Script = ScriptParser.Parse("SECTIONS { . = 0x1000; .sorted : { *(SORT(.sorted.*)) } }"),
        });
        var module = Clang.CompileToBitcode("""__attribute__((section(".sorted.same"), used)) int NAME = 1;""", "-DNAME=entry");
        for (int i = 0; i < Count; i++)
        {
            var copy = Rilica.Llvm.ModuleLoader.Load(module, $"module{i}.o");
            copy.Globals.Single(g => g.Name == "entry").Name = $"entry{i}";
            linker.Add(copy);
        }

        var program = linker.Link();
        for (int i = 0; i < Count; i++)
        {
            Assert.Equal(0x1000 + i * 4, Address(program, $"entry{i}"));
        }
    }

    [Fact]
    public void PutsWhatIsZeroOrUndefinedWithTheZeroedData()
    {
        const string Script =
            """
            SECTIONS
            {
              . = 0x1000;
              .data : { *(.data .data.*) }
              __bss_start = .;
              .bss : { *(.bss .bss.*) }
              _end = .;
            }
            """;

        // An empty structure has no value to give: clang writes it as undef, alone or inside what holds it
        var program = Link(
            new LinkOptions { Script = ScriptParser.Parse(Script) },
            """
            typedef struct { } empty;
            struct lock { empty raw; };
            struct lock held = { { } };
            struct holder { struct lock lock; long count; void *owner; double weight; } holder = { .lock = { { } } };
            struct holder set = { .lock = { { } }, .count = 1 };
            double minus_zero = -0.0;
            long zero;
            """);

        long bss = program.ScriptSymbols["__bss_start"];
        Assert.True(Address(program, "set") < bss);
        Assert.True(Address(program, "minus_zero") < bss);
        Assert.True(Address(program, "held") >= bss);
        Assert.True(Address(program, "holder") >= bss);
        Assert.True(Address(program, "zero") >= bss);
        Assert.Equal(
            [".bss.held", ".bss.holder", ".bss.zero"],
            program.Chunks.Where(c => c.Output == ".bss").Select(c => c.Section).Order());
        Assert.Equal([".data.minus_zero", ".data.set"], program.Chunks.Where(c => c.Output == ".data").Select(c => c.Section).Order());
    }

    [Fact]
    public void ListsWhatItPlacedAsAMap()
    {
        var linker = new Linker(new LinkOptions
        {
            Script = ScriptParser.Parse(
                """
                SECTIONS
                {
                  . = 0x20000;
                  .rodata : { *(.rodata .rodata.*) }
                  . = ALIGN(0x1000);
                  .data : { *(.data..first) *(.data .data.*) }
                  .bss : { *(.bss .bss.*) }
                  _end = .;
                  /DISCARD/ : { *(.discard) }
                }
                """),
        });
        linker.Add(Llvm.ModuleLoader.Load(
            Clang.CompileToBitcode(
                """
                extern long twice(long);
                const char banner[] = "map";
                long counter = 3;
                static long hidden __attribute__((used)) = 4;
                int zeroed[4];
                static int dropped __attribute__((section(".discard"), used)) = 99;
                const char *name(void) { return "a name"; }
                long answer(void) { return twice(21) + counter; }
                """),
            "first.o"));
        linker.Add(Llvm.ModuleLoader.Load(
            Clang.CompileToBitcode(
                """
                long twice(long value) { return value * 2; }
                static long local(long value) { return value + 1; }
                long (*handlers[2])(long) = { local, twice };
                short early __attribute__((section(".data..first"))) = 1;
                short early_too __attribute__((section(".data..first"))) = 2;
                __attribute__((weak)) long counter = 9;
                """),
            "second.o"));
        var program = linker.Link();

        // What has an address, in the order of the addresses; what the script discards is not there
        Assert.Equal(
            [".rodata.banner", ".rodata..L.str", ".data..first", ".data.counter", ".data.hidden", ".data.handlers", ".data.counter", ".bss.zeroed"],
            program.Chunks.Select(static chunk => chunk.Section));
        var first = program.Chunks[2];
        Assert.Equal(("second.o", ".data", 0x21000L, 4L), (first.Module.Name, first.Output, first.Address, first.Size));
        Assert.Equal([("early", 0x21000L), ("early_too", 0x21002L)], first.Members.Select(static member => (member.Variable.Name!, member.Address)));

        var text = new StringWriter();
        LinkMap.Write(program, text);
        string[] lines = text.ToString().Split('\n');

        // The columns of wasm-ld's map: an output section, the pieces of the modules in it, each piece's symbols.
        // (What one description of the script matches begins where its most aligned piece could: the table of
        // pointers is aligned to 16, so the second description's pieces begin at 0x21010.) A definition that lost to
        // another of its name keeps its place, and the name is listed where it is defined.
        Assert.Equal("    Addr      Off     Size Out     In      Symbol", lines[0]);
        Assert.Equal(
        [
            "   20000        -        b .rodata",
            "   20000        -        4         first.o:(.rodata.banner)",
            "   20000        -        4                 banner",
            "   20004        -        7         first.o:(.rodata..L.str)",
            "   20004        -        7                 .L.str",
            "   21000        -       38 .data",
            "   21000        -        4         second.o:(.data..first)",
            "   21000        -        2                 early",
            "   21002        -        2                 early_too",
            "   21010        -        8         first.o:(.data.counter)",
            "   21010        -        8                 counter",
            "   21018        -        8         first.o:(.data.hidden)",
            "   21018        -        8                 hidden",
            "   21020        -       10         second.o:(.data.handlers)",
            "   21020        -       10                 handlers",
            "   21030        -        8         second.o:(.data.counter)",
            "   21040        -       10 .bss",
            "   21040        -       10         first.o:(.bss.zeroed)",
            "   21040        -       10                 zeroed",
        ],
        lines[1..20]);

        // The table of functions whose address is taken, by their numbers
        Assert.Equal(["", "   Table Function", "       1 second.o:(local)", "       2 second.o:(twice)", ""], lines[20..]);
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
    public void TakesNoMemberForAWeakReferenceAlone()
    {
        // As lld does: the program asks whether the name is there, and that does not bring it
        const string Asks =
            """
            extern int hook(void) __attribute__((weak)), later(void) __attribute__((weak)), beside(void) __attribute__((weak));
            extern int number __attribute__((weak));
            extern int needed(void);
            int use(void) { return (hook ? 1 : 0) + (&number ? 2 : 0) + (later ? 4 : 0) + (beside ? 8 : 0) + needed(); }
            """;
        const string Needs = "extern int later(void); int other(void) { return later(); }";
        foreach (string[] objects in (string[][])[[Asks, Needs], [Needs, Asks]])
        {
            var linker = new Linker();
            foreach (string source in objects)
            {
                linker.Add(Clang.CompileToModule(source));
            }

            linker.AddArchive(
            [
                Clang.CompileToModule("int hook(void) { return 1; }"),
                Clang.CompileToModule("int number = 1;"),
                Clang.CompileToModule("int later(void) { return 1; }"),
                Clang.CompileToModule("int needed(void) { return 1; } int beside(void) { return 1; }"),
            ]);

            // What another module needs is taken, and what comes with a member that is taken is there for the weak names too
            var program = linker.Link();
            Assert.Equal(["beside", "later", "needed", "other", "use"], program.Definitions.Keys.Order(StringComparer.Ordinal));
            Assert.Empty(program.Imports);
            var asks = program.Modules.Single(static module => module.Functions.Exists(static f => f.Name == "use"));
            Assert.Null(asks.Functions.Single(static f => f.Name == "hook").Resolved);
            Assert.Null(asks.Globals.Single(static g => g.Name == "number").Resolved);
            Assert.Same(program.Definitions["later"], asks.Functions.Single(static f => f.Name == "later").Resolved);
            Assert.Same(program.Definitions["beside"], asks.Functions.Single(static f => f.Name == "beside").Resolved);
        }
    }

    [Fact]
    public void TakesTheMemberThatHasWhatIsExported()
    {
        // As wasm-ld does, whether the program names it, names it weakly or not at all
        foreach (string source in (string[])["int use(void) { return 1; }", "extern int hook(void) __attribute__((weak)); int use(void) { return hook ? hook() : 1; }"])
        {
            foreach (bool ifDefined in (bool[])[false, true])
            {
                var options = new LinkOptions();
                (ifDefined ? options.ExportsIfDefined : options.Exports).Add("hook");
                options.ExportsIfDefined.Add("nowhere");
                var linker = new Linker(options);
                linker.Add(Clang.CompileToModule(source));
                linker.AddArchive([Clang.CompileToModule("int hook(void) { return 2; }"), Clang.CompileToModule("int unused(void) { return 3; }")]);
                var program = linker.Link();
                Assert.Equal("hook", Assert.Single(program.FunctionExports).Name);
                Assert.Equal(2, program.Modules.Count);
                Assert.Empty(program.Imports);
            }
        }
    }

    [Theory]
    [InlineData(" __attribute__((weak))")]
    [InlineData("")]
    public void TakesWhatAMemberNeedsBeforeTheMembersAfterIt(string attribute)
    {
        // Two members define a name weakly, and the first that is taken has it. The one before is not needed until the one in
        // the middle is taken, and is taken then, as lld does: not after the last
        var linker = new Linker();
        linker.Add(Clang.CompileToModule("extern int middle(void), last(void); int use(void) { return middle() + last(); }"));
        linker.AddArchive(
        [
            Clang.CompileToModule("__attribute__((weak)) int hook(void) { return 1; } int before(void) { return 2; }"),
            Clang.CompileToModule($"extern int before(void), hook(void){attribute}; int middle(void) {{ return before() + (hook ? hook() : 0); }}"),
            Clang.CompileToModule("__attribute__((weak)) int hook(void) { return 3; } int last(void) { return 4; }"),
        ]);
        var program = linker.Link();
        Assert.Equal(["use", "middle", "before", "last"], program.Modules.Select(static module => module.Functions.Last(static f => !f.IsDeclaration).Name));
        Assert.Same(program.Definitions["before"].Parent, program.Definitions["hook"].Parent);
    }

    [Theory]
    [InlineData(" __attribute__((weak))")]
    [InlineData("")]
    public void AWeakDefinitionAfterItDoesNotKeepOutAMemberThatIsNeeded(string attribute)
    {
        // The strong definition is found when the member in the middle asks for it, whatever the program itself says of the
        // name, and the last member would answer for it with a weak one
        var linker = new Linker();
        linker.Add(Clang.CompileToModule(
            $"extern int middle(void), last(void), hook(void){attribute}; int use(void) {{ return middle() + last(){(attribute.Length > 0 ? " + (hook != 0)" : "")}; }}"));
        linker.AddArchive(
        [
            Clang.CompileToModule("int hook(void) { return 1; }"),
            Clang.CompileToModule("extern int hook(void); int middle(void) { return hook(); }"),
            Clang.CompileToModule("__attribute__((weak)) int hook(void) { return 3; } int last(void) { return 4; }"),
        ]);
        Assert.Equal(IR.Linkage.External, linker.Link().Definitions["hook"].Linkage);
    }

    [Fact]
    public void AWeakNameThatALibraryHasIsTheAddressModelsOwn()
    {
        // musl's weak malloc comes with what the library allocates by, and the host's free with a call of free: a malloc
        // that is only asked for weakly must not be musl's then
        const string Mark = """__asm__(".ident \"rilica.address-model=host\"");""";
        var linker = new Linker(WithHostAddresses);
        linker.Add(Clang.CompileToModule("extern int first(void), both(void) __attribute__((weak)); int use(void) { return both ? both() : first(); }"));
        linker.AddArchive(
        [
            Clang.CompileToModule("int first(void) { return 1; } __attribute__((weak)) int both(void) { return 2; }"),
            Clang.CompileToModule($"{Mark} int both(void) {{ return 3; }}"),
        ]);
        Assert.NotEmpty(linker.Link().Definitions["both"].Parent.ModuleAsm);
    }

    [Theory]
    [InlineData("return __builtin_thread_pointer();", true)]
    [InlineData("""void *pointer; __asm__("mrs %0, tpidr_el0" : "=r" (pointer)); return pointer;""", true)]
    [InlineData("""void *pointer; __asm__("mrs %0, tpidr_el0; // the thread" : "=r" (pointer)); return pointer;""", true)]
    [InlineData("""void *pointer; __asm__("mrs %0, tpidrro_el0" : "=r" (pointer)); return pointer;""", false)]
    [InlineData("return 0;", false)]
    public void TakesTheMemberThatHasTheThreadPointerForAProgramThatReadsIt(string body, bool isNeeded)
    {
        static IR.Module Compile(string source) => Clang.CompileToModule(source, Clang.TripleAArch64, []);
        var linker = new Linker();
        linker.Add(Compile("extern void *second(void); void *first(void) { return second(); }"));

        // (a member asks for it as well as an object does)
        linker.AddArchive([Compile("void *__rilica_get_tp(void) { return 0; }"), Compile($"void *second(void) {{ {body} }}")]);
        var program = linker.Link();
        Assert.Equal(isNeeded, program.Definitions.ContainsKey(Libcalls.ThreadPointer));
        Assert.Empty(program.Imports);
    }

    [Fact]
    public void TakesAMemberThatIsForTheAddressModelBeforeOthersAndNoneForAnother()
    {
        // A library may have a function twice: for every program, and for one whose pointers are addresses of the host.
        // The first one's comes with something else that the program needs, and is weak (musl's malloc)
        const string Mark = """__asm__(".ident \"rilica.address-model=host\"");""";
        LinkedProgram Link(AddressModel model, string own = "")
        {
            var linker = new Linker(new LinkOptions { AddressModel = model });
            linker.Add(Clang.CompileToModule($"extern int first(void), both(void), last(void); int use(void) {{ return first() + both() + last(); }} {own}"));
            linker.AddArchive(
            [
                Clang.CompileToModule("int first(void) { return 1; } __attribute__((weak)) int both(void) { return 2; }"),
                Clang.CompileToModule("int last(void) { return 3; }"),
                Clang.CompileToModule($"{Mark} extern int host(void); int both(void) {{ return host(); }}"),
                Clang.CompileToModule($"{Mark} int last(void) {{ return 4; }}"),
            ]);
            linker.AddArchive([Clang.CompileToModule($"{Mark} int first(void) {{ return 5; }}")]);
            return linker.Link();
        }

        string ModelOf(LinkedProgram program, string function) => program.Definitions[function].Parent.ModuleAsm;

        var any = Link(AddressModel.Isolated);
        Assert.Equal(3, any.Modules.Count);
        Assert.All(any.Modules, static module => Assert.Empty(module.ModuleAsm));
        Assert.Empty(any.Imports);

        // (the archives stay in their order)
        var host = Link(AddressModel.Host);
        Assert.Empty(ModelOf(host, "first"));
        Assert.NotEmpty(ModelOf(host, "both"));
        Assert.NotEmpty(ModelOf(host, "last"));
        Assert.Equal("host", Assert.Single(host.Imports).ImportName);

        // What the program defines is the program's, if weakly
        foreach (string weak in (string[])["", "__attribute__((weak)) "])
        {
            var own = Link(AddressModel.Host, $"{weak}int both(void) {{ return 6; }}");
            Assert.Same(own.Modules[0], own.Definitions["both"].Parent);
            Assert.Empty(own.Imports);
        }
    }

    [Fact]
    public void RefusesAnObjectThatIsForAnotherAddressModel()
    {
        var module = Clang.CompileToModule("""__asm__(".ident \"rilica.address-model=host\""); int both(void) { return 1; }""");
        var error = Assert.Throws<LinkException>(() => new Linker().Add(module));
        Assert.Contains("--address-model host", error.Message);
        new Linker(new LinkOptions { AddressModel = AddressModel.Host }).Add(module);
        Assert.Throws<LinkException>(() => new Linker().Add(Clang.CompileToModule("""__asm__(".ident \"rilica.address-model=other\"");""")));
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
    public void MakesTheFunctionsThatGoBackToAPlaceWhereNothingDefinesThem()
    {
        var program = Link(
            null,
            """
            int setjmp(void *) __attribute__((returns_twice));
            int _setjmp(void *) __attribute__((returns_twice));
            void longjmp(void *, int) __attribute__((noreturn));
            void siglongjmp(void *, int) __attribute__((noreturn));
            int use(void *buffer) { if (setjmp(buffer)) return 1; longjmp(buffer, 2); }
            void (*other(void))(void *, int) { return siglongjmp; }
            """);

        // What the program names and no more, as functions of its own: nothing is left to a host
        var made = program.Modules.Single(static module => module.Name == Jumps.ModuleName);
        Assert.Equal(["longjmp", "setjmp", "siglongjmp"], made.Functions.Select(static f => f.Name!).Order(StringComparer.Ordinal));
        Assert.Empty(program.Imports);
        var setjmp = (Function)program.Definitions["setjmp"];
        Assert.True(Jumps.IsSetter(setjmp));
        Assert.False(Jumps.IsSetter((Function)program.Definitions["longjmp"]));
        Assert.False(Jumps.IsSetter((Function)program.Definitions["use"]));
        Assert.Same(setjmp, program.Modules[0].Functions.Single(static f => f.Name == "setjmp").Resolved);
        Assert.Equal(Jumps.JumpIntrinsic, ((CallInst)((Function)program.Definitions["siglongjmp"]).Blocks[0].Instructions[0]).IntrinsicName);
    }

    [Fact]
    public void MakesNoneOfThemForAWeakReferenceAlone()
    {
        // They stand for members of a C library, which a weak reference does not take either
        var program = Link(
            null,
            """
            void longjmp(void *, int) __attribute__((noreturn, weak));
            void siglongjmp(void *, int) __attribute__((noreturn, weak));
            void use(void *buffer) { if (longjmp) longjmp(buffer, 1); }
            void other(void *buffer) { if (siglongjmp) siglongjmp(buffer, 1); }
            """,
            "void siglongjmp(void *, int) __attribute__((noreturn)); void go(void *buffer) { siglongjmp(buffer, 1); }");
        Assert.False(program.Definitions.ContainsKey("longjmp"));
        Assert.True(program.Definitions.ContainsKey("siglongjmp"));
        Assert.Empty(program.Imports);
    }

    [Fact]
    public void LeavesAProgramItsOwnFunctionsOfThoseNames()
    {
        // Defined by the program, by a member of a library that is taken for it, or declared as something else
        var linker = new Linker();
        linker.Add(Clang.CompileToModule(
            """
            int setjmp(void *buffer) { return 0; }
            void longjmp(void *, int);
            int _setjmp(int, int);
            void go(void *buffer) { longjmp(buffer, _setjmp(1, 2)); }
            """,
            "-fno-builtin"));
        linker.AddArchive([Clang.CompileToModule("void longjmp(void *buffer, int value) { }", "-fno-builtin")]);
        var program = linker.Link();

        Assert.DoesNotContain(program.Modules, static module => module.Name == Jumps.ModuleName);
        Assert.False(Jumps.IsSetter((Function)program.Definitions["setjmp"]));
        Assert.Equal("_setjmp", Assert.Single(program.Imports).Name);
    }

    [Fact]
    public void MakesThemByTheDeclarationThatIsAsCHasIt()
    {
        // Code that has numbers where C has pointers (an object of WebAssembly) may be the first to name one
        var linker = new Linker();
        linker.Add(Clang.CompileToModule("void longjmp(long, int); void first(long buffer) { longjmp(buffer, 1); }", "-fno-builtin"));
        linker.Add(Clang.CompileToModule("void longjmp(void *, int); void second(void *buffer) { longjmp(buffer, 2); }", "-fno-builtin"));
        var program = linker.Link();

        Assert.Empty(program.Imports);
        Assert.Equal(Jumps.JumpIntrinsic, ((CallInst)((Function)program.Definitions["longjmp"]).Blocks[0].Instructions[0]).IntrinsicName);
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

    // ---- The bounds of sections ----

    private static long Value(LinkedProgram program, string declaration)
    {
        var global = program.Modules.SelectMany(static m => m.Globals).First(g => g.Name == declaration);
        return (long)(ulong)program.Evaluate(global).Number;
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void NamesTheStartAndTheEndOfASectionThatAProgramAsksFor(AddressModel model)
    {
        const string First =
            """
            int one __attribute__((section("my_table"))) = 1;
            int other __attribute__((section("another"))) = 9;
            int two __attribute__((section("my_table"))) = 2;
            extern int __start_my_table[], __stop_my_table[];
            int *start = __start_my_table;
            int *end = __stop_my_table;
            """;
        const string Second =
            """
            long before __attribute__((section("another"))) = 8;
            int three __attribute__((section("my_table"))) = 3;
            """;
        var program = Link(new LinkOptions { AddressModel = model }, First, Second);

        // The pieces of the two modules lie together, and nothing else between the two names
        long start = Address(program, "__start_my_table"), stop = Address(program, "__stop_my_table");
        Assert.Equal([1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0], Memory(program, start, 12));
        Assert.Equal(start + 12, stop);
        Assert.Equal(Address(program, "one"), start);
        Assert.Equal("my_table", program.Chunks.Single(c => c.Address == start && c.Size > 0).Output);

        // They are addresses as a variable's is
        Assert.Equal(model == AddressModel.Host ? new[] { Address(program, "start"), Address(program, "end") }.Order() : [], program.Relocations);
        Assert.Equal(stop, BinaryPrimitives.ReadInt64LittleEndian(Memory(program, Address(program, "end"), 8)));
        var name = program.Modules[0].Globals.Single(static g => g.Name == "__start_my_table");
        Assert.Equal(model == AddressModel.Host, program.Evaluate(name).IsAddress);

        // A section that nobody asks about has no such names, and lies with the others
        Assert.False(program.TryGetSymbolAddress("__start_another", out _));
        Assert.All(program.Chunks.Where(static c => c.Section == "another"), static c => Assert.Equal(".other", c.Output));
    }

    [Fact]
    public void KeepsTheProgramsOwnNamesOfThatForm()
    {
        const string Entry = "int entry __attribute__((section(\"my_table\"))) = 1;";
        var program = Link(null, $"{Entry} extern int __start_my_table; int *start = &__start_my_table;", "int __start_my_table = 5;");
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(Memory(program, Address(program, "__start_my_table"), 4)));
        Assert.False(program.ScriptSymbols.ContainsKey("__start_my_table"));

        // Without the section there is nothing to name: null where the name is weak, else an error as for any other
        const string Weak = "extern int __start_none[] __attribute__((weak)); int *start = __start_none;";
        Assert.Equal(0, Value(Link(null, Entry, Weak), "__start_none"));
        var undefined = Assert.Throws<LinkException>(() => Link(null, Entry, "extern int __stop_none[]; int *stop = __stop_none;"));
        Assert.Contains("__stop_none", undefined.Message);

        // The weak name of a section that is there is no null
        program = Link(null, Entry, "extern int __start_my_table[] __attribute__((weak)); int *start = __start_my_table;");
        Assert.Equal(Address(program, "entry"), Value(program, "__start_my_table"));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void NamesTheEndsOfTextOfDataAndOfTheProgram(AddressModel model)
    {
        const string Source =
            """
            extern char etext[], _etext[], edata[], _edata[], __bss_start[], end[] __attribute__((weak)), _end[];
            const char text[] = "constant";
            char *ends[] = { etext, _etext, edata, _edata, __bss_start, end, _end };
            _Thread_local int own = 3;
            _Thread_local char buffer[16];
            char zeroed[100];
            __attribute__((section("other"))) int other = 4;
            """;
        var program = Link(new LinkOptions { AddressModel = model }, Source);

        // Text has no address: its end is where the data begins, and what a program asks with it is whether something is data
        long text = Address(program, "etext"), data = Address(program, "edata"), last = Address(program, "end");
        Assert.Equal(text, Address(program, "_etext"));
        Assert.Equal(data, Address(program, "_edata"));
        Assert.Equal(last, Address(program, "_end"));
        Assert.InRange(Address(program, "text"), text, data - 9);
        Assert.InRange(Address(program, "ends"), text, data - 56);
        Assert.InRange(Address(program, "zeroed"), Address(program, "__bss_start"), last - 100);
        Assert.InRange(Address(program, "other"), data, last - 4);
        Assert.Equal(program.ScriptSymbols["__data_end"], last);

        // A thread's own variables are not between the two, where machine code has none of them either: such a string changes
        Assert.InRange(Address(program, "own"), data, Address(program, "__bss_start") - 4);
        Assert.InRange(Address(program, "buffer"), data, Address(program, "__bss_start") - 16);

        // They are addresses as a variable's is
        long words = Address(program, "ends");
        Assert.Equal(model == AddressModel.Host ? Enumerable.Range(0, 7).Select(i => words + (8 * i)) : [], program.Relocations);
        Assert.Equal(last, BinaryPrimitives.ReadInt64LittleEndian(Memory(program, words + 40, 8)));
    }

    [Fact]
    public void KeepsTheProgramsOwnNamesOfSuchEnds()
    {
        var program = Link(null, "extern int end; int *last = &end; extern char edata[]; char *data = edata;", "int end = 5; static int _end; int *own = &_end;");
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(Memory(program, Address(program, "end"), 4)));
        Assert.Equal(["edata"], program.ScriptSymbols.Keys.Intersect(["etext", "_etext", "edata", "_edata", "__bss_start", "end", "_end"]));

        // A function of such a name that nobody defines is missing, and no address of data
        program = Link(null, "extern int end(void); int run(void) { return end(); }");
        Assert.False(program.ScriptSymbols.ContainsKey("end"));
        Assert.Equal(["end"], program.Imports.Select(static import => import.Name));
        string[] sources = ["int end(void); int run(void) { return end(); }", "static int end = 1; int *other(void) { return &end; }"];
        Assert.Contains("end", Assert.Throws<LinkException>(() => Link(new LinkOptions { Exports = { "end" } }, sources)).Message);
    }

    [Fact]
    public void NamesTheBoundsOfAnOutputSectionOfAScript()
    {
        const string Source =
            """
            char before = 1;
            long one __attribute__((section(".entries.b"), aligned(16))) = 1;
            long two __attribute__((section(".entries.a"))) = 2;
            extern char __start_entries[], __stop_entries[], __start_named[], __stop_named[];
            char *bounds[] = { __start_entries, __stop_entries, __start_named, __stop_named };
            int named __attribute__((section("named"))) = 3;
            """;
        const string Script =
            """
            SECTIONS
            {
              . = 0x20000;
              .data : { *(.data .data.*) }
              entries : { *(SORT(.entries.*)) }
              named : { __start_named = . - 4; *(named) }
            }
            """;
        var program = Link(new LinkOptions { Script = ScriptParser.Parse(Script) }, Source);
        Assert.Equal(Address(program, "two"), Address(program, "__start_entries"));
        Assert.Equal(Address(program, "one") + 8, Address(program, "__stop_entries"));

        // (a name that the script itself defines is the script's)
        Assert.Equal(Address(program, "named") - 4, Address(program, "__start_named"));
        Assert.Equal(Address(program, "named") + 4, Address(program, "__stop_named"));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void NumbersTheFunctionsOfASectionWhoseBoundsAreNamedOneAfterAnother(AddressModel model)
    {
        // What libc++ does to find out whether operator new is its own
        const string Library =
            """
            #define DEFAULT __attribute__((section("defaults"), weak))
            DEFAULT int make(void) { return 1; }
            DEFAULT int make_many(void) { return 2; }
            DEFAULT int never_named(void) { return 3; }
            extern char __start_defaults[], __stop_defaults[];
            static int plain(void) { return 4; }
            int (*const all[])(void) = { make, plain, make_many };
            char *const bounds[] = { __start_defaults, __stop_defaults };
            """;
        const string Program = "int make(void) { return 10; } int late(void) { return 11; } int (*const more[])(void) = { late };";
        var options = new LinkOptions { AddressModel = model };

        // Where pointers are addresses, those of the table's entries are 16 bytes apart, and the last function has the lowest
        int size = model == AddressModel.Host ? 16 : 1;
        string[] Between(LinkedProgram program, long start, long stop) =>
            [.. Enumerable.Range(0, (int)((stop - start) / size)).Select(i => program.FunctionOfPointer(start + (i * size))!.Name).Order()];

        var alone = Link(options, Library, "int late(void) { return 11; } int (*const more[])(void) = { late };");
        long start = Value(alone, "__start_defaults"), stop = Value(alone, "__stop_defaults");
        Assert.Equal(["make", "make_many"], Between(alone, start, stop));
        Assert.Equal(["plain", "late", "make", "make_many"], alone.Table.Skip(1).Select(static t => t!.Name));

        // Not places in the memory of the program. As addresses they are relocated all the same: three pointers in the one table,
        // the one in the other, and the two bounds
        Assert.Equal(model == AddressModel.Host ? 6 : 0, alone.Relocations.Count);
        Assert.False(alone.TryGetSymbolAddress("__start_defaults", out _));

        // The program's own function in the place of one of them is not among them
        var replaced = Link(options, Library, Program);
        start = Value(replaced, "__start_defaults");
        stop = Value(replaced, "__stop_defaults");
        Assert.Equal(["make_many"], Between(replaced, start, stop));
        Assert.DoesNotContain(null, replaced.Table.Skip(1));

        // A section none of whose functions has a number has bounds all the same
        var unnamed = Link(options, Library.Replace("make, plain, make_many", "plain"));
        Assert.Equal(Value(unnamed, "__start_defaults"), Value(unnamed, "__stop_defaults"));
    }

    // ---- Addresses of the host ----

    private static LinkOptions WithHostAddresses => new() { AddressModel = AddressModel.Host };

    [Fact]
    public void PointersToFunctionsAreAddressesOfTheTablesEntries()
    {
        const string Source =
            """
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            define i32 @one() {
              ret i32 1
            }
            define i32 @two() {
              ret i32 2
            }
            declare extern_weak i32 @missing()
            @variable = global i8 1
            @pointers = constant [3 x ptr] [ptr @one, ptr @two, ptr @missing]
            @tagged = constant ptr getelementptr (i8, ptr @one, i64 1)
            @apart = constant i64 sub (i64 ptrtoint (ptr @two to i64), i64 ptrtoint (ptr @one to i64))
            @from_a_variable = constant i64 sub (i64 ptrtoint (ptr @variable to i64), i64 ptrtoint (ptr @one to i64))
            @narrow = constant i32 trunc (i64 sub (i64 ptrtoint (ptr @two to i64), i64 ptrtoint (ptr @variable to i64)) to i32)
            """;
        static LinkedProgram Link(LinkOptions options)
        {
            var linker = new Linker(options);
            linker.Add(ModuleLoader.Load(System.Text.Encoding.UTF8.GetBytes(Source), "pointers.ll"));
            return linker.Link();
        }

        var program = Link(WithHostAddresses);
        long Word(string name, int at = 0) => BinaryPrimitives.ReadInt64LittleEndian(Memory(program, Address(program, name) + at, 8));

        // The entries of 16 bytes are before the place of the data. The first are of no function: as numbers of a memory of the
        // program's own they are null and what Linux gives a meaning as the handler of a signal
        Assert.Equal([null, null, null, "one", "two"], program.Table.Select(static t => t?.Name));
        Assert.Equal([-64, -80, 0], [Word("pointers"), Word("pointers", 8), Word("pointers", 16)]);
        Assert.Equal(["one", "two"], [program.FunctionOfPointer(-64)!.Name, program.FunctionOfPointer(-80)!.Name]);
        Assert.All([0L, -16, -32, -48, -63, -65, -96, 64, 1, long.MinValue, long.MaxValue], pointer => Assert.Null(program.FunctionOfPointer(pointer)));

        // They are relocated as the addresses of variables are, with a number added to them too; null is not, nor are distances
        Assert.Equal(-63, Word("tagged"));
        Assert.Equal([.. new[] { Address(program, "pointers"), Address(program, "pointers") + 8, Address(program, "tagged") }.Order()], program.Relocations);
        Assert.Equal(-16, Word("apart"));
        Assert.Equal(Address(program, "variable") + 64, Word("from_a_variable"));
        Assert.Equal(-80 - Address(program, "variable"), BinaryPrimitives.ReadInt32LittleEndian(Memory(program, Address(program, "narrow"), 4)));

        // In a memory of its own a program has the numbers
        program = Link(new LinkOptions());
        Assert.Equal([3, 4, 0, 4], [Word("pointers"), Word("pointers", 8), Word("pointers", 16), Word("tagged")]);
        Assert.Empty(program.Relocations);
        Assert.Equal(["one", "two"], [program.FunctionOfPointer(3)!.Name, program.FunctionOfPointer(4)!.Name]);
        Assert.All([0L, 1, 2, 5, -1, long.MinValue, (1L << 32) + 3], pointer => Assert.Null(program.FunctionOfPointer(pointer)));
    }

    [Fact]
    public void PutsWhatLoopsUseFirstWithAddressesOfTheHost()
    {
        const string Source =
            """
            const int table[2000] = { 1 };
            const char rare[16] = { 2 };
            const char often[64] = { 3 };
            const char oftener[64] = { 4 };
            const char unused[8] = { 5 };
            const char own[8] __attribute__((section("own"))) = { 6 };
            int zeroed[4];
            int sum(const unsigned char *p, long n)
            {
                int all = rare[n & 15] + own[n & 7];
                for (long i = 0; i < n; i++)
                {
                    zeroed[p[i] & 3]++;
                    all += table[p[i]] + often[p[i] & 63];
                    for (long j = 0; j < p[i]; j++) { all ^= oftener[p[j] & 63]; }
                }
                return all;
            }
            """;
        string[] InOrder(LinkOptions options, string more = "")
        {
            var program = Link(options, Source + more);
            Assert.Equal([1, 0, 0, 0], Memory(program, Address(program, "table"), 4));
            Assert.Equal(new byte[16], Memory(program, Address(program, "zeroed"), 16));
            string[] names = ["table", "rare", "often", "oftener", "unused", "own", "zeroed"];
            return [.. names.OrderBy(name => Address(program, name))];
        }

        // What is used in more loops, for its size, is before others: the counters are smaller than either table. The
        // large table would take their room, what nothing uses gains nothing there, and a section's variables stay in it
        Assert.Equal(["oftener", "zeroed", "often", "rare", "table", "unused", "own"], InOrder(WithHostAddresses));

        // Where a program asks for the start of what is zeroed at first, all of that is behind it
        Assert.Equal(["oftener", "often", "rare", "table", "unused", "zeroed", "own"], InOrder(WithHostAddresses, "extern char edata[]; char *data(void) { return edata; }"));

        // In a memory of its own the program's data keeps the order of the link: its stack is before it at any rate
        Assert.Equal(["table", "rare", "often", "oftener", "unused", "zeroed", "own"], InOrder(new LinkOptions()));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(0x2000L, 0x2000)]
    public void BeginsTheDataAtTheStartWithAddressesOfTheHost(long? start, long expected)
    {
        var options = WithHostAddresses;
        options.DefaultBase = start;
        var program = Link(options, "char first = 1; char read(void) { return first; } char *const pointers[] = { &first, 0 };");

        // No pointer is an offset, so nothing has to be left unused for null; and an offset of 0 is an address all the same
        Assert.Equal(expected, Address(program, "first"));
        Assert.Equal([".near.data.first", ".rodata.pointers"], program.Chunks.Select(static chunk => chunk.Section));
        Assert.Equal([Address(program, "pointers")], program.Relocations);
    }

    [Fact]
    public void ListsWhereTheImageHasAddressesForAProgramOfHostAddresses()
    {
        const string Source =
            """
            struct item { long number; const char *name; int (*run)(void); };
            struct __attribute__((packed)) loose { char tag; int *at; };
            static int one(void) { return 1; }
            extern int nowhere __attribute__((weak));
            int target[4] = { 10, 20, 30, 40 };
            extern int same[4] __attribute__((alias("target")));
            int *plain = &target[2];
            int *past = target + 4;
            struct item items[2] = { { 1, "first", one }, { 2, 0, 0 } };
            struct loose loose[2] = { { 1, target }, { 2, &target[1] } };
            int *aliased = &same[3];
            int *none = &nowhere;
            long distance = (char *)&target[3] - (char *)&target[1];
            union { int *pointer; double number; } boxed = { target };
            """;
        var program = Link(WithHostAddresses, Source);

        // Each place that has an address of the program's data or of a function's entry, and no other: null, a distance
        long target = Address(program, "target"), items = Address(program, "items"), loose = Address(program, "loose");
        long[] expected = [Address(program, "plain"), Address(program, "past"), items + 8, items + 16, loose + 1, loose + 10, Address(program, "aliased"), Address(program, "boxed")];
        Assert.Equal(AddressModel.Host, program.AddressModel);
        Assert.Equal(expected.Order(), program.Relocations);

        // The image has them as the layout gave them
        Assert.Equal(target + 8, BinaryPrimitives.ReadInt64LittleEndian(Memory(program, expected[0], 8)));
        Assert.Equal(target + 4, BinaryPrimitives.ReadInt64LittleEndian(Memory(program, loose + 10, 8)));
        Assert.Equal(target + 12, BinaryPrimitives.ReadInt64LittleEndian(Memory(program, Address(program, "aliased"), 8)));

        // (and is the same as in a memory of the program's own, but for the pointer to a function, which is its number there, and for
        // where that memory begins and the stack that is before it)
        var isolated = Link(new LinkOptions { DefaultBase = 0, DefaultStackSize = 0 }, Source);
        Assert.Equal(AddressModel.Isolated, isolated.AddressModel);
        Assert.Empty(isolated.Relocations);
        foreach (var linked in new[] { program, isolated })
        {
            var pointer = Memory(linked, items + 16, 8);
            Assert.Equal("one", linked.FunctionOfPointer(BinaryPrimitives.ReadInt64LittleEndian(pointer))!.Name);
        }

        string[] Around(LinkedProgram linked) =>
            [.. linked.DataSegments.Select(s => $"{s.Address} {Convert.ToHexString(Memory(linked, s.Address, (int)(items + 16 - s.Address)))} {Convert.ToHexString(Memory(linked, items + 24, (int)(s.Address + s.Bytes.Length - items - 24)))}")];
        Assert.Equal(Around(isolated), Around(program));
    }

    [Theory]
    [InlineData("i32 trunc (i64 ptrtoint (ptr @target to i64) to i32)")]
    [InlineData("i8 trunc (i64 ptrtoint (ptr @target to i64) to i8)")]
    [InlineData("i63 trunc (i64 ptrtoint (ptr @target to i64) to i63)")]
    [InlineData("float bitcast (i32 ptrtoint (ptr @target to i32) to float)")]
    [InlineData("<4 x i8> bitcast (i32 ptrtoint (ptr @target to i32) to <4 x i8>)")]
    [InlineData("<2 x float> <float 1.0, float bitcast (i32 ptrtoint (ptr @target to i32) to float)>")]
    [InlineData("i64 xor (i64 ptrtoint (ptr @target to i64), i64 1)")]
    [InlineData("i64 add (i64 ptrtoint (ptr @target to i64), i64 ptrtoint (ptr @value to i64))")]
    public void RefusesDataThatIsMadeOfAnAddressOtherThanByAdding(string value)
    {
        LinkedProgram LinkIr(LinkOptions options)
        {
            var linker = new Linker(options);
            linker.Add(ModuleLoader.Load(System.Text.Encoding.UTF8.GetBytes($"@target = global i32 1\n@value = global {value}\n"), "data.ll"));
            return linker.Link();
        }

        var error = Assert.Throws<LinkException>(() => LinkIr(WithHostAddresses));
        Assert.Contains("'value'", error.Message);
        Assert.Contains("data.ll", error.Message);
        Assert.Contains("address", error.Message);
        Assert.NotNull(LinkIr(new LinkOptions()));
    }

    [Theory]
    [InlineData("double bitcast (i64 ptrtoint (ptr @target to i64) to double)", 0)]
    [InlineData("<8 x i8> bitcast (i64 ptrtoint (ptr @target to i64) to <8 x i8>)", 0)]
    [InlineData("<2 x double> <double -0.0, double bitcast (i64 ptrtoint (ptr @target to i64) to double)>", 8)]
    public void AWordOfDataIsAnAddressWhateverItsTypeIs(string value, int at)
    {
        var linker = new Linker(WithHostAddresses);
        linker.Add(ModuleLoader.Load(System.Text.Encoding.UTF8.GetBytes($"@target = global i32 1\n@value = global {value}\n"), "data.ll"));
        var program = linker.Link();
        long place = Address(program, "value") + at;
        Assert.Equal([place], program.Relocations);
        Assert.Equal(Address(program, "target"), BinaryPrimitives.ReadInt64LittleEndian(Memory(program, place, 8)));
    }

    [Fact]
    public void PlacesTheThreadLocalVariablesTogether()
    {
        // The initialized ones first, whichever module has them; what one of them names a section for is with them as well
        var program = Link(
            WithHostAddresses,
            "int before = 1; _Thread_local long zeros[4]; _Thread_local int one = 1; static int target = 3; int after;",
            "_Thread_local _Alignas(128) char wide[3] = \"ab\"; _Thread_local char last; int other = 2;");
        var template = program.ThreadLocals!;
        Assert.Equal(128, template.Align);
        Assert.Equal(0, template.Address % 128);

        long[] initialized = [Address(program, "one"), Address(program, "wide")], zero = [Address(program, "zeros"), Address(program, "last")];
        Assert.All(initialized, at => Assert.InRange(at, template.Address, template.Address + template.InitializedSize - 1));
        Assert.All(zero, at => Assert.InRange(at, template.Address + template.InitializedSize, template.Address + template.Size - 1));
        Assert.Equal(0, Address(program, "wide") % 128);
        Assert.All(["before", "other", "after"], name =>
        {
            Assert.True(program.TryGetSymbolAddress(name, out long address, out bool isThreadLocal));
            Assert.False(isThreadLocal);
            Assert.False(address >= template.Address && address < template.Address + template.Size);
        });
        Assert.True(program.TryGetSymbolAddress("one", out _, out bool isOneThreadLocal));
        Assert.True(isOneThreadLocal);

        Assert.Null(Link(WithHostAddresses, "int before = 1;").ThreadLocals);

        // Only zeros, and only one that names a section
        Assert.Equal((0, 4), Sizes("_Thread_local int zero;"));
        Assert.Equal((8, 12), Sizes("_Thread_local int first = 1, zero; __attribute__((section(\"mine\"))) _Thread_local int one = 1; int others[100];"));

        static (long, long) Sizes(string source)
        {
            var template = Link(WithHostAddresses, source).ThreadLocals!;
            return (template.InitializedSize, template.Size);
        }
    }

    [Fact]
    public void AddressesOfThreadLocalVariablesAreOfAKindOfTheirOwn()
    {
        const string Variables =
            """
            @own = thread_local global [4 x i32] zeroinitializer
            @other = thread_local global i32 1
            @shared = global i32 2
            """;
        LinkedValue Value(string constant, LinkOptions? options = null)
        {
            var linker = new Linker(options ?? WithHostAddresses);
            linker.Add(ModuleLoader.Load(System.Text.Encoding.UTF8.GetBytes($"{Variables}\ndefine i64 @f() {{\n  ret i64 {constant}\n}}"), "code.ll"));
            var program = linker.Link();
            var function = program.Modules[0].Functions.Single(static f => f.Name == "f");
            return program.Evaluate((Constant)function.Blocks[0].Instructions[0].Operands[0]);
        }

        const string Own = "ptrtoint (ptr getelementptr (i8, ptr @own, i64 8) to i64)";
        Assert.True(Value(Own) is { IsAddress: true, IsThreadLocal: true });
        Assert.True(Value("ptrtoint (ptr @shared to i64)") is { IsAddress: true, IsThreadLocal: false });
        Assert.Equal(new LinkedValue(8, IsAddress: false), Value($"sub (i64 {Own}, i64 ptrtoint (ptr @own to i64))"));
        Assert.ThrowsAny<LinkException>(() => Value($"sub (i64 {Own}, i64 ptrtoint (ptr @shared to i64))"));

        // In a memory of the program's own every address is a number, and there is one of each variable
        Assert.True(Value(Own, new LinkOptions()) is { IsAddress: false, IsThreadLocal: false });
    }

    [Fact]
    public void ReservesAStackForAProgramOfHostAddressesOnlyWhereItsCodeHasOne()
    {
        const string Plain = "int value = 1; int *f(void) { return &value; }";
        const string Named = Plain + " __SIZE_TYPE__ stack(void) { __SIZE_TYPE__ at; __asm__(\"global.get __stack_pointer\\n local.set %0\" : \"=r\"(at)); return at; }";
        static long StackOf(LinkedProgram program) => program.ScriptSymbols["__stack_high"] - program.ScriptSymbols["__stack_low"];

        Assert.Equal(0, StackOf(Link(WithHostAddresses, Plain)));
        Assert.Equal(0, StackOf(Link(WithHostAddresses, Plain + " void barrier(void) { __asm__ volatile(\"// not __stack_pointer\" ::: \"memory\"); }")));
        Assert.Equal(1 << 20, StackOf(Link(WithHostAddresses, Named)));
        Assert.Equal(1 << 20, StackOf(Link(null, Plain)));

        var sized = WithHostAddresses;
        sized.DefaultStackSize = 0x4000;
        Assert.Equal(0x4000, StackOf(Link(sized, Named)));
        Assert.Contains("stack", Assert.Throws<LinkException>(() => Link(sized, Plain)).Message);
    }

    /// <summary>A variable without a size (an empty array of C) has an address, which may lie past the last byte of the data or before the first.</summary>
    [Theory]
    [InlineData(AddressModel.Isolated, "char flag = 1; _Alignas(64) char empty[0];")]
    [InlineData(AddressModel.Host, "char flag = 1; _Alignas(64) char empty[0];")]
    [InlineData(AddressModel.Isolated, "_Alignas(64) char empty[0]; char flag = 1;")]
    [InlineData(AddressModel.Host, "_Alignas(64) char empty[0]; char flag = 1;")]
    public void AVariableOfNoSizeMayLieOutsideTheData(AddressModel model, string variables)
    {
        var program = Link(new LinkOptions { AddressModel = model }, variables + " char *where(void) { return empty; } char *other(void) { return &flag; }");
        Assert.Equal(1, Memory(program, Address(program, "flag"), 1)[0]);
        Assert.Equal(0, Address(program, "empty") % 64);
    }

    [Fact]
    public void RefusesWhatDoesNotGoWithHostAddresses()
    {
        static string Refused(Action<LinkOptions> change, string triple = Clang.Triple)
        {
            var options = WithHostAddresses;
            change(options);
            var linker = new Linker(options);
            linker.Add(Clang.CompileToModule("int value = 1;", triple, []));
            return Assert.Throws<LinkException>(linker.Link).Message;
        }

        // A symbol of a script may be an address or a size; the others say something of a memory that is not there
        Assert.Contains("linker script", Refused(static options => options.Script = ScriptParser.Parse("SECTIONS { .data : { *(*) } }", "script")));
        Assert.Contains("most memory", Refused(static options => options.MaxMemory = 1L << 32));
        Assert.Contains("shared memory", Refused(static options => options.SharedMemory = true));
        Assert.Contains("64 bits", Refused(static _ => { }, Clang.Triple32));
    }
}
