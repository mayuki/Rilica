using System.Buffers.Binary;
using Rilica.IR;
using Rilica.TestSupport;

namespace Rilica.Wasm.Tests;

public class WasmObjectReaderTests
{
    /// <summary>Assembly in the manner of a kernel port: a routine that works on globals, and data.</summary>
    private const string Assembly =
        """
        	.globaltype	__stack_pointer, i64
        	.globaltype	tally, i64
        	.functype	twice (i64) -> (i64)

        	.section	.text,"",@
        	.globl	accumulate
        accumulate:
        	.functype	accumulate (i64) -> (i64)
        	global.get	tally
        	local.get	0
        	i64.add
        	global.set	tally
        	global.get	tally
        	call	twice
        	end_function

        	.globl	third_letter
        third_letter:
        	.functype	third_letter () -> (i64)
        	i64.const	word+2
        	i64.load8_u	0
        	end_function

        	.globl	set_cell
        set_cell:
        	.functype	set_cell (i64) -> ()
        	.local i64
        	i64.const	cell
        	local.get	0
        	i64.const	3
        	i64.mul
        	local.tee	1
        	i64.store	0
        	end_function

        	.globl	stop
        stop:
        	.functype	stop () -> ()
        	unreachable
        	end_function

        	.section	.rodata.word,"",@
        	.globl	word
        word:
        	.asciz	"rilica"
        	.size	word, 7

        	.section	.data.record,"",@
        	.globl	record
        	.p2align	3
        record:
        	.int64	word+1
        	.int64	0x1122334455667788
        	.int64	twice
        	.size	record, 24

        	.section	.blob,"",@
        blob_start:
        	.ascii	"0123456789"
        blob_end:
        	.size	blob_start, 10
        	.size	blob_end, 0
        	.section	.blob.info,"",@
        	.globl	blob_size
        blob_size:
        	.int64	blob_end - blob_start
        	.size	blob_size, 8
        """;

    private const string C =
        """
        long cell;
        long twice(long value) { return value * 2; }
        extern const long blob_size;
        long size_of_blob(void) { return blob_size; }
        """;

    private static Module Read() => WasmObjectReader.Read(Clang.Assemble(Assembly), "input.S");

    [Fact]
    public void RecognizesAnObject()
    {
        Assert.True(WasmObjectReader.IsWasm(Clang.Assemble(Assembly)));
        Assert.False(WasmObjectReader.IsWasm(Clang.CompileToBitcode("int x;")));
    }

    [Fact]
    public void ReadsDataSegmentsAsVariablesOfTheirSections()
    {
        var module = Read();

        var word = Assert.Single(module.Globals, g => g.Name == "word");
        Assert.Equal(".rodata.word", word.Section);
        Assert.Equal("rilica\0"u8.ToArray(), Assert.IsType<ConstantBytes>(word.Initializer).Data);

        var record = Assert.Single(module.Globals, g => g.Name == "record");
        Assert.Equal(8, record.Align);
        Assert.Equal(24, record.ValueType.Size);

        // Two labels in one segment are names of places in it
        var size = Assert.Single(module.Globals, g => g.Name == "blob_size");
        Assert.Equal(10, BinaryPrimitives.ReadInt64LittleEndian(Assert.IsType<ConstantBytes>(size.Initializer).Data));
        Assert.Contains(module.Aliases, a => a.Name == "blob_end" && a.Linkage == Linkage.Internal);
    }

    [Fact]
    public void RunsWhatTheAssemblyDoes()
    {
        using var program = CompiledProgram.Build([Read(), Clang.CompileToModule(C)]);

        // The global keeps its value between calls: 5, then 5 + 4
        Assert.Equal(10L, program.Call<long>("accumulate", 5L));
        Assert.Equal(18L, program.Call<long>("accumulate", 4L));

        Assert.Equal((long)'l', program.Call<long>("third_letter"));

        program.Call("set_cell", 14L);
        Assert.Equal(42L, program.Memory.ReadInt64(program.AddressOf("cell")));

        Assert.Equal(10L, program.Call<long>("size_of_blob"));
        Assert.Throws<Rilica.Runtime.TrapException>(() => program.Call("stop"));
    }

    [Fact]
    public void ResolvesTheAddressesItsDataNames()
    {
        using var program = CompiledProgram.Build([Read(), Clang.CompileToModule(C)]);
        long record = program.AddressOf("record");
        Assert.Equal(program.AddressOf("word") + 1, program.Memory.ReadInt64(record));
        Assert.Equal(0x1122334455667788, program.Memory.ReadInt64(record + 8));

        // A function's address is its number in the table
        long twice = program.Memory.ReadInt64(record + 16);
        Assert.Equal("twice", program.Linked.Table[(int)twice]!.Name);
    }

    [Fact]
    public void ReadsAFunctionItDoesNotTranslateAndTheCompilerTellsOfIt()
    {
        const string Waking =
            """
            	.globl	wake
            wake:
            	.functype	wake (i64) -> (i32)
            	local.get	0
            	i32.const	1
            	memory.atomic.notify	0
            	end_function

            	.globl	three
            three:
            	.functype	three () -> (i64)
            	i64.const	3
            	end_function
            """;

        // An instruction of threads is none of what is translated. An archive may have a member with such a function
        // that no one needs: it is the link's concern only when the function is in the program
        var module = WasmObjectReader.Read(Clang.Run(Waking, "wake.S", ["-matomics"], Clang.Triple), "wake.S");
        Assert.Contains(module.Functions, f => f.Name == "wake" && !f.IsDeclaration);

        var error = Assert.Throws<Rilica.Compiler.CompileException>(() => CompiledProgram.Build([module]));
        var problem = Assert.Single(error.Problems);
        Assert.Equal("wake", problem.Function);
        Assert.Contains("WebAssembly", problem.Message);
    }

    /// <summary>The same manner of assembly for a program of 32-bit pointers.</summary>
    private const string Assembly32 =
        """
        	.section	.text,"",@
        	.globl	bump
        bump:
        	.functype	bump (i32) -> (i32)
        	i32.const	counter
        	i32.const	counter
        	i32.load	0
        	local.get	0
        	i32.add
        	i32.store	0
        	i32.const	0
        	i32.load	counter
        	end_function

        	.globl	second_letter
        second_letter:
        	.functype	second_letter () -> (i32)
        	i32.const	where
        	i32.load	0
        	i32.load8_u	0
        	end_function

        	.section	.data.counter,"",@
        	.globl	counter
        	.p2align	2
        counter:
        	.int32	40
        	.size	counter, 4

        	.section	.rodata.word,"",@
        	.globl	word
        word:
        	.asciz	"ok"
        	.size	word, 3

        	.section	.data.where,"",@
        	.globl	where
        	.p2align	2
        where:
        	.int32	word+1
        	.size	where, 4
        """;

    [Fact]
    public void ReadsAnObjectOf32BitPointers()
    {
        var module = WasmObjectReader.Read(Clang.Assemble(Assembly32, Clang.Triple32), "input.S");
        Assert.Equal(32, module.PointerType.Bits);

        using var program = CompiledProgram.Build([module, Clang.CompileToModule("int one(void) { return 1; }", Clang.Triple32, [])]);
        Assert.Equal(32, program.Linked.PointerBits);
        Assert.Equal(42, program.Call<int>("bump", 2));
        Assert.Equal(45, program.Call<int>("bump", 3));
        Assert.Equal((int)'k', program.Call<int>("second_letter"));
    }
}
