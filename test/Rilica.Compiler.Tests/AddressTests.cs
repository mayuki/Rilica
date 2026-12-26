using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The shape of a memory access: the mask is applied to the pointer, and a constant offset from it is added to the
/// masked address, so that the accesses of several fields of one object share the masking and the offset is the
/// instruction's own. (What the code computes is checked by the conformance programs, <c>addresses.c</c> above all.)
/// </summary>
public class AddressTests
{
    private const string Source = """
        struct triple { long first; long second; long third; };
        long second(struct triple *p) { return p->second; }
        void set_third(struct triple *p, long value) { p->third = value; }
        long on_frame(long a, long b) { volatile long pair[2]; pair[0] = a; pair[1] = b; return pair[0] + pair[1]; }
        """;

    private const byte And = 0x5F, ConvU = 0xE0, ConvU4 = 0x6D, ConvI8 = 0x6A, Add = 0x58, Eight = 0x1E, LoadInt64 = 0x4C;

    private static byte[] CodeOf(CompiledProgram program, string function) =>
        program.Type("F0").GetMethod(function)!.GetMethodBody()!.GetILAsByteArray()!;

    /// <summary>The positions of an opcode among a method's code (of code this small, no operand is the same byte).</summary>
    private static int[] Find(byte[] code, params byte[] sequence)
    {
        var found = new List<int>();
        for (int i = 0; i + sequence.Length <= code.Length; i++)
        {
            if (code.AsSpan(i, sequence.Length).SequenceEqual(sequence))
            {
                found.Add(i);
            }
        }

        return [.. found];
    }

    [Fact]
    public void AFieldsOffsetIsAddedToTheMaskedAddress()
    {
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options { ClangOptions = ["-O1"] });
        byte[] code = CodeOf(program, "second");

        // pointer & mask, to an address of the host, + the memory, + 8, load
        int mask = Assert.Single(Find(code, And, ConvU));
        int offset = Assert.Single(Find(code, Add, Eight, Add, LoadInt64));
        Assert.True(mask < offset);

        const long address = 0x40000;
        program.Memory.WriteInt64(address + 8, 4242);
        Assert.Equal(4242L, program.Call<long>("second", address));
        program.Call("set_third", address, 77L);
        Assert.Equal(77L, program.Memory.ReadInt64(address + 16));
    }

    [Fact]
    public void WithoutUnusedLowMemoryTheOffsetIsAddedBeforeTheMask()
    {
        // Nothing is known of where the program has no data: an address is masked whole, as it was computed
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Compile = options => options.UnusedLowMemory = 0,
        });
        byte[] code = CodeOf(program, "second");
        // pointer + 8 (a 64-bit sum, as the pointer is), & mask
        int offset = Assert.Single(Find(code, Eight, ConvI8, Add));
        int mask = Assert.Single(Find(code, And, ConvU));
        Assert.True(offset < mask);
        Assert.Empty(Find(code, Add, Eight, Add, LoadInt64));

        program.Memory.WriteInt64(0x40008, 4242);
        Assert.Equal(4242L, program.Call<long>("second", 0x40000L));
    }

    [Fact]
    public void TheStackIsNoUnusedMemory()
    {
        // The default layout begins with the stack. An offset past its lowest address may be that of something on it, seen
        // from a pointer below the memory's start, and is added before the mask
        using var program = CompiledProgram.Build(
            "struct far { char before[0x3000]; long value; }; long value(struct far *p) { return p->value; }",
            new CompiledProgram.Options { ClangOptions = ["-O1"], Link = static options => options.DefaultBase = 0x2000 });
        program.Memory.WriteInt64(0x2800, 4242);
        Assert.Equal(4242L, program.Call<long>("value", 0x2800L - 0x3000));
    }

    [Fact]
    public void APointerOf32BitsIsNotMasked()
    {
        // Taken as unsigned, it is below 4 GiB, which a guarded memory reserves whatever its size: the pointer is
        // widened to an address of the host, + the memory, + 8, load
        using var program = CompiledProgram.Build(Source32, new CompiledProgram.Options { ClangOptions = ["-O1"], Triple = Clang.Triple32 });
        byte[] code = CodeOf(program, "second");
        Assert.Empty(Find(code, And));
        Assert.Single(Find(code, ConvU));
        Assert.Single(Find(code, Add, Eight, Add, LoadInt64));
        Assert.Empty(Find(CodeOf(program, "on_frame"), And));

        // The stack pointer is a pointer, and the functions take pointers as what they are
        Assert.Equal(typeof(int), program.Type("State").GetField("__stack_pointer")!.FieldType);
        const int address = 0x40000;
        program.Memory.WriteInt64(address + 8, 4242);
        Assert.Equal(4242L, program.Call<long>("second", address));
        program.Call("set_third", address, 77L);
        Assert.Equal(77L, program.Memory.ReadInt64(address + 16));
        Assert.Equal(42L, program.Call<long>("on_frame", 40L, 2L));
    }

    [Fact]
    public void APointerOf32BitsReachesTheUpperHalfOfItsMemory()
    {
        // An address from 2 GiB on is a negative number as CIL has it, and an offset of the memory all the same
        using var program = CompiledProgram.Build(
            Source32, new CompiledProgram.Options { ClangOptions = ["-O1"], Triple = Clang.Triple32, MemorySize = 0x9000_0000 });
        if (!program.Memory.IsGuarded)
        {
            return;
        }

        const long address = 0x8800_0000;
        program.Memory.WriteInt64(address + 8, 4242);
        Assert.Equal(4242L, program.Call<long>("second", unchecked((int)address)));
        program.Call("set_third", unchecked((int)address), 77L);
        Assert.Equal(77L, program.Memory.ReadInt64(address + 16));
    }

    [Fact]
    public void APointerOfAMemoryOfAtMost4GiBIsCutTo32BitsInsteadOfMasked()
    {
        // The link says the memory is never more than 4 GiB. The mask of such a memory leaves a pointer's low 32
        // bits, which the code takes without a mask: pointer, cut to 32 bits, to an address of the host, + the
        // memory, + 8, load
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Link = options => options.MaxMemory = 1L << 32,
        });
        byte[] code = CodeOf(program, "second");
        Assert.Empty(Find(code, And));
        Assert.Single(Find(code, ConvU4, ConvU));
        Assert.Single(Find(code, Add, Eight, Add, LoadInt64));
        Assert.Empty(Find(CodeOf(program, "on_frame"), And));
        Assert.Single(Find(CodeOf(program, "on_frame"), ConvU4, ConvU));

        const long address = 0x40000;
        program.Memory.WriteInt64(address + 8, 4242);
        Assert.Equal(4242L, program.Call<long>("second", address));
        program.Call("set_third", address, 77L);
        Assert.Equal(77L, program.Memory.ReadInt64(address + 16));
        Assert.Equal(42L, program.Call<long>("on_frame", 40L, 2L));

        // What a wild pointer has above its low 32 bits takes it nowhere outside the memory's reservation
        Assert.Equal(4242L, program.Call<long>("second", address | (1L << 40)));
    }

    [Fact]
    public void APointerIsMaskedWhereTheMemoryMayBeMoreThan4GiB()
    {
        // Only a maximum that 32 bits reach changes the code (a kernel's own link says 1 TiB)
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Link = options => options.MaxMemory = (1L << 32) + 65536,
        });
        Assert.Single(Find(CodeOf(program, "second"), And, ConvU));
        Assert.Empty(Find(CodeOf(program, "second"), ConvU4));
    }

    [Fact]
    public void AProgramOfPointersCutTo32BitsRefusesAMemoryTheyDoNotReach()
    {
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Link = options => options.MaxMemory = 1L << 32,
        });

        // A memory of more than 4 GiB has addresses that such a pointer would be cut short of
        using var large = LinearMemory.TryAllocateGuarded((1L << 32) + 65536);
        if (large is null)
        {
            return;
        }

        var initialize = program.Type("Module").GetMethod("Initialize")!;
        var error = Assert.Throws<System.Reflection.TargetInvocationException>(() => initialize.Invoke(null, [large]));
        Assert.Contains("4096 MiB", Assert.IsType<ArgumentException>(error.InnerException).Message);
    }

    private const string Source32 = """
        struct triple { long long first; long long second; long long third; };
        long long second(struct triple *p) { return p->second; }
        void set_third(struct triple *p, long long value) { p->third = value; }
        long long on_frame(long long a, long long b) { volatile long long pair[2]; pair[0] = a; pair[1] = b; return pair[0] + pair[1]; }
        """;

    [Fact]
    public void TheFramesAddressIsMaskedOnceForAllItsVariables()
    {
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options { ClangOptions = ["-O1"] });
        Assert.Single(Find(CodeOf(program, "on_frame"), And, ConvU));
        Assert.Equal(42L, program.Call<long>("on_frame", 40L, 2L));

        using var whole = CompiledProgram.Build(Source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Compile = options => options.UnusedLowMemory = 0,
        });
        Assert.Equal(4, Find(CodeOf(whole, "on_frame"), And, ConvU).Length);
        Assert.Equal(42L, whole.Call<long>("on_frame", 40L, 2L));
    }
}
