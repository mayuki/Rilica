using Rilica.TestSupport;

namespace Rilica.AArch64.Tests;

public sealed class ElfObjectTests
{
    private const string Source =
        """
            .text
            .globl first
            .type first, %function
        first:
            adrp x0, table
            add x0, x0, :lo12:table+8
            bl elsewhere
            ret
            .size first, .-first
            .weak second
            .type second, %function
        second:
            ldr x1, 1f
            b first
            .balign 8
        1:  .quad table
        inner:
            nop
            ret
            .globl third
        third:
        again:
            udf #0

            .section .rodata.numbers, "a", %progbits
            .balign 16
        table:
            .xword first
            .word 2f - table
            .hidden limit
            .globl limit
        limit:
            .word 7
        2:
            .bss
            .balign 64
            .type room, %object
        room:
            .zero 4096
            .size room, 4096
            .comm shared, 24, 8
            .globl number
            .set number, 0x1234
        """;

    private static ElfObject Read(string source, params string[] options) => ElfObject.Read(Assemble(source, options));

    private static byte[] Assemble(string source, params string[] options) => Clang.Run(source, "input.S", options, Clang.TripleAArch64);

    [Fact]
    public void ReadsTheSections()
    {
        var elf = Read(Source);

        var text = Assert.Single(elf.Sections, static s => s.Name == ".text");
        Assert.Equal((ElfSectionType.ProgBits, ElfSectionFlags.Allocate | ElfSectionFlags.Execute, true), (text.Type, text.Flags, text.IsCode));
        Assert.Equal(44u, text.Size);
        Assert.Equal(44, text.Data.Length);

        var numbers = Assert.Single(elf.Sections, static s => s.Name == ".rodata.numbers");
        Assert.Equal((ElfSectionType.ProgBits, ElfSectionFlags.Allocate, false), (numbers.Type, numbers.Flags, numbers.IsCode));
        Assert.Equal((16ul, 16ul), (numbers.Size, numbers.Alignment));
        Assert.Equal(7, numbers.Data.Span[12]);

        var bss = Assert.Single(elf.Sections, static s => s.Name == ".bss");
        Assert.Equal((ElfSectionType.NoBits, 4096ul, 64ul, 0), (bss.Type, bss.Size, bss.Alignment, bss.Data.Length));
    }

    [Fact]
    public void ReadsTheSymbols()
    {
        var symbols = Read(Source).Symbols.Where(static s => s.Name.Length > 0).ToLookup(static s => s.Name);

        ElfSymbol Named(string name) => Assert.Single(symbols[name]);

        var first = Named("first");
        Assert.Equal((ElfBinding.Global, ElfSymbolType.Function, ElfSymbolPlace.Section, 0ul, 16ul), (first.Binding, first.Type, first.Place, first.Value, first.Size));
        Assert.Equal(".text", first.Section?.Name);

        Assert.Equal((ElfBinding.Weak, 16ul), (Named("second").Binding, Named("second").Value));
        Assert.Equal((ElfBinding.Local, ElfSymbolType.None, 32ul), (Named("inner").Binding, Named("inner").Type, Named("inner").Value));
        Assert.Equal((ElfVisibility.Hidden, 12ul), (Named("limit").Visibility, Named("limit").Value));
        Assert.Equal((ElfSymbolType.Object, 4096ul), (Named("room").Type, Named("room").Size));

        Assert.Equal((ElfSymbolPlace.Undefined, null), (Named("elsewhere").Place, Named("elsewhere").Section));
        Assert.Equal((ElfSymbolPlace.Absolute, 0x1234ul), (Named("number").Place, Named("number").Value));

        // (the value of such a symbol is its alignment)
        Assert.Equal((ElfSymbolPlace.Common, 8ul, 24ul), (Named("shared").Place, Named("shared").Value, Named("shared").Size));
    }

    [Fact]
    public void ReadsTheRelocations()
    {
        var elf = Read(Source);

        // A symbol that no other object sees is named by its section and the distance in it, or by itself: both are the place
        static (ulong, ElfRelocationType, string, long) PlaceOf(ElfRelocation relocation)
        {
            var symbol = relocation.Symbol!;
            return symbol.Place == ElfSymbolPlace.Section
                ? (relocation.Offset, relocation.Type, symbol.Section!.Name, (long)symbol.Value + relocation.Addend)
                : (relocation.Offset, relocation.Type, symbol.Name, relocation.Addend);
        }

        Assert.Equal(
            [
                (0, ElfRelocationType.ADR_PREL_PG_HI21, ".rodata.numbers", 0),
                (4, ElfRelocationType.ADD_ABS_LO12_NC, ".rodata.numbers", 8),
                (8, ElfRelocationType.CALL26, "elsewhere", 0),
                (20, ElfRelocationType.JUMP26, ".text", 0),
                (24, ElfRelocationType.ABS64, ".rodata.numbers", 0),
            ],
            elf.Sections.Single(static s => s.Name == ".text").Relocations.Select(PlaceOf));
        Assert.Equal(
            [(0, ElfRelocationType.ABS64, ".text", 0)],
            elf.Sections.Single(static s => s.Name == ".rodata.numbers").Relocations.Select(PlaceOf));
    }

    /// <summary>The numbers of sections have 16 bits in the header and in a symbol: larger ones are elsewhere.</summary>
    [Fact]
    public void ReadsMoreSectionsThanTheHeaderCanCount()
    {
        const int count = 0x10010;
        string source = string.Concat(Enumerable.Range(0, count).Select(static i => $".section .text.f{i},\"ax\",%progbits\n.globl f{i}\nf{i}: ret\n"));

        var elf = Read(source);

        Assert.True(elf.Sections.Count > count);
        var last = Assert.Single(elf.Symbols, static s => s.Name == $"f{count - 1}");
        Assert.Equal($".text.f{count - 1}", last.Section?.Name);
        Assert.Equal(count, MachineCode.Of(elf).Functions.Count);
    }

    [Fact]
    public void FindsTheCodeAndTheDataInIt()
    {
        var code = MachineCode.Of(Read(Source));

        var section = Assert.Single(code.Sections);
        Assert.Equal([new(0, 24, IsCode: true), new(24, 32, IsCode: false), new(32, 44, IsCode: true)], section.Ranges);
        Assert.Equal(
            ["0 adrp", "4 add", "8 bl", "12 ret", "16 ldr", "20 b", "32 nop", "36 ret", "40 udf"],
            section.Instructions.Select(static i => $"{i.Offset} {i.Instruction.Mnemonic}"));
    }

    [Fact]
    public void FindsTheFunctions()
    {
        // What another object can name, or what is said to be a function; a place inside one is neither, and one with
        // two names is one
        const string source = Source +
            """

                .text
                .type own, %function
            own:
            alias:
                .globl alias
                ret
            """;

        Assert.Equal(["first", "own", "second", "third"], MachineCode.Of(Read(source)).Functions.Select(static f => f.Name == "alias" ? "own" : f.Name).Order());
    }

    [Fact]
    public void ANameOfDataInACodeSectionIsNoFunction()
    {
        const string source =
            """
                .globl table, after, end
            table:
                .quad 123
            after:
                ret
            end:
            """;

        Assert.Equal(["after"], MachineCode.Of(Read(source)).Functions.Select(static f => f.Name));
    }

    [Fact]
    public void ReadsWhatACompilerWrites()
    {
        var elf = ElfObject.Read(Clang.Run(
            """
            static int counter;
            extern int other(int);
            int next(int by) { counter += by; return other(counter); }
            double half(double value) { return value * 0.4142; }
            """,
            "input.c", ["-O2", "-ffunction-sections", "-g"], Clang.TripleAArch64));

        var code = MachineCode.Of(elf);
        Assert.Equal(["half", "next"], code.Functions.Select(static f => f.Name).Order());
        Assert.All(code.Sections.SelectMany(static s => s.Instructions), static i => Assert.NotEqual(A64Encoding.None, i.Instruction.Encoding));
    }

    [Theory]
    [InlineData("x86_64-unknown-linux-gnu", "an object for x86-64")]
    [InlineData("aarch64_be-unknown-linux-gnu", "an object for AArch64 with the highest byte first")]
    [InlineData("armv7-unknown-linux-gnueabi", "an object for Arm (32 bits)")]
    public void RefusesAnObjectForAnotherMachine(string triple, string expected)
    {
        byte[] data = Clang.Run("nop", "input.S", [], triple);

        Assert.True(ElfObject.IsElf(data));
        var identity = ElfObject.Identify(data);
        Assert.Equal((false, expected), (identity!.Value.IsAArch64Object, identity.Value.ToString()));
        Assert.Contains(expected, Assert.Throws<ElfException>(() => ElfObject.Read(data)).Message);
    }

    [Fact]
    public void ADamagedObjectIsAnErrorOfItsOwn()
    {
        byte[] data = Assemble(Source);

        // Cut off anywhere, and with bytes that are anything: what is read is an object, or it is told what is wrong
        for (int length = 0; length < data.Length; length++)
        {
            ReadAll(data.AsMemory(0, length));
        }

        var random = new Random(1);
        for (int n = 0; n < 20_000; n++)
        {
            byte[] damaged = [.. data];
            for (int changes = random.Next(1, 4); changes > 0; changes--)
            {
                damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
            }

            ReadAll(damaged);
        }

        static void ReadAll(ReadOnlyMemory<byte> data)
        {
            try
            {
                foreach (var section in MachineCode.Of(ElfObject.Read(data)).Sections)
                {
                    foreach (var (_, instruction) in section.Instructions)
                    {
                        _ = instruction.Mnemonic;
                    }
                }
            }
            catch (ElfException)
            {
            }
        }
    }

    [Fact]
    public void SaysWhatIsWrongWithAnObject()
    {
        Assert.Contains("is no ELF file", Assert.Throws<ElfException>(static () => ElfObject.Read("text"u8.ToArray())).Message);

        byte[] cut = Assemble(Source);
        Assert.Contains("the table of sections is past the end", Assert.Throws<ElfException>(() => ElfObject.Read(cut.AsMemory(0, cut.Length - 1))).Message);

        // Without the place of its sections an object would be one that has nothing
        byte[] lost = [.. cut];
        lost.AsSpan(0x28, sizeof(ulong)).Clear();
        Assert.Contains("not where their table is", Assert.Throws<ElfException>(() => ElfObject.Read(lost)).Message);
    }
}
