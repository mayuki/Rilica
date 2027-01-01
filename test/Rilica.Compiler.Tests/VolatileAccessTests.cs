using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Volatile loads and stores of addresses that are no multiple of the size though the program says so, as LZO has them: machine code has
/// an instruction that takes each address, and the JIT one for Arm64 that does not.
/// </summary>
public unsafe class VolatileAccessTests
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>A function that loads a number of a type and one that stores it and reads it again, all volatile.</summary>
    private static string LoadAndStore(string type, int align) => $$"""
        define {{type}} @load(ptr %p) {
        %v = load volatile {{type}}, ptr %p, align {{align}}
        ret {{type}} %v
        }
        define {{type}} @store(ptr %p, {{type}} %v) {
        store volatile {{type}} %v, ptr %p, align {{align}}
        %r = load volatile {{type}}, ptr %p, align {{align}}
        ret {{type}} %r
        }
        """;

    private static CompiledProgram Build(string code, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + code), "volatile.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>
    /// How many volatile loads and stores of a function the JIT is told may be at any address (<c>unaligned. 1 volatile.</c>): it has no instruction for them that minds.
    /// </summary>
    private static int Anywhere(CompiledProgram program, string function, params OpCode[] accesses)
    {
        byte[] code = program.Type("F0").GetMethod(function)!.GetMethodBody()!.GetILAsByteArray()!;
        return accesses.Sum(access => code.AsSpan().Count<byte>([0xFE, 0x12, 1, 0xFE, 0x13, (byte)access.Value]));
    }

    private static OpCode LoadOf(int size) => size switch { 2 => OpCodes.Ldind_U2, 4 => OpCodes.Ldind_I4, _ => OpCodes.Ldind_I8 };

    private static OpCode StoreOf(int size) => size switch { 2 => OpCodes.Stind_I2, 4 => OpCodes.Stind_I4, _ => OpCodes.Stind_I8 };

    [Theory]
    [InlineData("float", 4)]
    [InlineData("double", 8)]
    public void ANumberWithAFractionIsReadAndWrittenAnywhere(string type, int size)
    {
        using var program = Build(LoadAndStore(type, size));
        var (load, store) = size == 4 ? (OpCodes.Ldind_R4, OpCodes.Stind_R4) : (OpCodes.Ldind_R8, OpCodes.Stind_R8);
        Assert.Equal(1, Anywhere(program, "load", load));
        Assert.Equal(1, Anywhere(program, "store", store));
        Assert.Equal(1, Anywhere(program, "store", load));

        byte* p = stackalloc byte[48];
        for (int at = 0; at < 24; at++)
        {
            object number = size == 4 ? (object)(1.25f + at) : 1.25 + at;
            Assert.Equal(number, program.Call("store", (nint)p + at, number));
            Assert.Equal(number, program.Call("load", (nint)p + at));
        }
    }

    [Theory]
    [InlineData("i16", 2, 2)]
    [InlineData("i32", 4, 4)]
    [InlineData("i64", 8, 8)]
    [InlineData("i32", 4, 1)] // a field of a packed structure
    [InlineData("i64", 8, 2)]
    public void AnAddressThatIsNotAlignedIsReadAndWritten(string type, int size, int align)
    {
        using var program = Build(LoadAndStore(type, align));
        Assert.Equal(1, Anywhere(program, "load", LoadOf(size)));
        Assert.Equal(1, Anywhere(program, "store", StoreOf(size)));
        Assert.Equal(1, Anywhere(program, "store", LoadOf(size)));

        // Around the end of a block of 16 bytes too: some processors take an address within one, and no other
        byte[] bytes = new byte[64];
        fixed (byte* p = bytes)
        {
            nint start = ((nint)p + 15) & ~15;
            for (int at = 0; at < 24; at++)
            {
                const ulong Number = 0x81F2_03E4_95A6_C7D8;
                bytes.AsSpan().Clear();
                object read = program.Call("store", start + at, size == 8 ? (object)unchecked((long)Number) : unchecked((int)Number))!;
                byte[] expected = new byte[bytes.Length];
                BitConverter.GetBytes(Number).AsSpan(0, size).CopyTo(expected.AsSpan((int)(start - (nint)p) + at));
                Assert.Equal(expected, bytes);

                object found = program.Call("load", start + at)!;
                Assert.Equal(found, read);
                Assert.Equal(Number & (ulong.MaxValue >> (64 - (size * 8))), found is long large ? (ulong)large : (uint)(int)found & (uint.MaxValue >> (32 - Math.Min(32, size * 8))));
            }
        }
    }

    /// <summary>
    /// An atomic access has to be aligned, and one that is not volatile is as the program says; so are the volatile ones of a kernel, which has thousands.
    /// Through one pointer there may be both kinds.
    /// </summary>
    [Fact]
    public void OnlyVolatileAccessesMayBeAnywhere()
    {
        using var program = Build("""
            @flag = global i32 7, align 4

            define i32 @atomic(ptr %p) {
            %v = load atomic volatile i32, ptr %p acquire, align 4
            store atomic volatile i32 10, ptr %p release, align 4
            ret i32 %v
            }
            define i32 @plain(ptr %p) {
            %v = load i32, ptr %p, align 4
            store i32 11, ptr %p, align 4
            ret i32 %v
            }
            define i32 @both(ptr %p) {
            %v = load i32, ptr %p, align 4
            store volatile i32 %v, ptr @flag, align 4
            %w = load volatile i32, ptr %p, align 4
            %r = add i32 %v, %w
            ret i32 %r
            }
            """);
        Assert.Equal(0, Anywhere(program, "atomic", OpCodes.Ldind_I4, OpCodes.Stind_I4));
        Assert.Equal(0, Anywhere(program, "plain", OpCodes.Ldind_I4, OpCodes.Stind_I4));
        Assert.Equal(2, Anywhere(program, "both", OpCodes.Ldind_I4, OpCodes.Stind_I4));

        int* numbers = stackalloc int[2];
        (numbers[0], numbers[1]) = (0x01020304, 0x05060708);
        Assert.Equal(2 * 0x08010203, program.Call("both", (nint)numbers + 1));
        Assert.Equal(0x01020304, program.Call("plain", (nint)numbers));
        Assert.Equal(11, program.Call("atomic", (nint)numbers));
        Assert.Equal(10, numbers[0]);

        var kernel = RulidotProgram.Build("int both(volatile int *p) { return *p = *p + 1; }");
        var code = MethodCode.Of(kernel.Assembly.GetType("Wasm.F0")!.GetMethod("both")!);
        Assert.Equal(0, code.CountOf(OpCodes.Unaligned));
        Assert.True(code.CountOf(OpCodes.Volatile, OpCodes.Ldind_I4) > 0);
    }

    /// <summary>
    /// A loop that waits for another thread ends, though the JIT can find that the address is the same each time, and a load whose value is
    /// not used is there.
    /// </summary>
    [Fact]
    public void ALoadTakesPlaceEachTime()
    {
        using var program = Build("""
            define ptr @where(ptr %p, i64 %i) noinline {
            ret ptr %p
            }
            define i32 @wait(ptr %s) {
            entry:
            br label %loop
            loop:
            %i = phi i64 [ 0, %entry ], [ %j, %loop ]
            %q = phi ptr [ %s, %entry ], [ %q, %loop ]
            %p = call ptr @where(ptr %q, i64 %i)
            %v = load volatile i32, ptr %p, align 4
            %j = add i64 %i, 1
            %c = icmp eq i32 %v, 0
            br i1 %c, label %loop, label %end
            end:
            ret i32 %v
            }
            define void @touch(ptr %from, i64 %n) {
            entry:
            br label %loop
            loop:
            %i = phi i64 [ 0, %entry ], [ %j, %loop ]
            %p = getelementptr inbounds i8, ptr %from, i64 %i
            %v = load volatile i32, ptr %p, align 4
            %j = add i64 %i, 8
            %c = icmp ult i64 %j, %n
            br i1 %c, label %loop, label %end
            end:
            ret void
            }
            """);
        Assert.Equal(1, Anywhere(program, "wait", OpCodes.Ldind_I4));
        Assert.Equal(1, Anywhere(program, "touch", OpCodes.Ldind_I4));

        byte* memory = (byte*)NativeMemory.AlignedAlloc(64, 64);
        try
        {
            new Span<byte>(memory, 64).Clear();
            program.Call("touch", (nint)memory + 1, 32L);
            foreach (int at in (int[])[8, 13])
            {
                nint flag = (nint)memory + at;
                object? found = null;
                var waiting = new Thread(() => found = program.Call("wait", flag)) { IsBackground = true };
                waiting.Start();
                Assert.False(waiting.Join(100));
                Volatile.Write(ref memory[at], 1);
                Assert.True(waiting.Join(TimeSpan.FromSeconds(60)));
                Assert.Equal(1, found);
            }
        }
        finally
        {
            NativeMemory.AlignedFree(memory);
        }
    }

    /// <summary>A loop that waits for another thread ends with a number that no instruction of CIL loads, too, and one that is stored goes there.</summary>
    [Theory]
    [InlineData("i24", 3)]
    [InlineData("i40", 5)]
    [InlineData("i48", 6)]
    [InlineData("i72", 9)]
    [InlineData("i128", 16)]
    [InlineData("fp128", 16)]
    public void ANumberOfAnySizeIsLoadedEachTime(string type, int size)
    {
        using var program = Build($$"""
            define i64 @wait(ptr %p, ptr %to) {
            entry:
            br label %loop
            loop:
            %i = phi i64 [ 0, %entry ], [ %j, %loop ]
            %v = load volatile {{type}}, ptr %p, align 1
            %j = add i64 %i, 1
            %c = {{(type == "fp128" ? "fcmp oeq fp128 %v, 0xL00000000000000000000000000000000" : $"icmp eq {type} %v, 0")}}
            br i1 %c, label %loop, label %end
            end:
            store volatile {{type}} %v, ptr %to, align 1
            ret i64 %j
            }
            """);
        byte[] memory = new byte[64], expected = new byte[64];
        fixed (byte* p = memory)
        {
            nint from = (nint)p + 1;
            object? turns = null;
            var waiting = new Thread(() => turns = program.Call("wait", from, from + 32)) { IsBackground = true };
            waiting.Start();
            Assert.False(waiting.Join(100));

            // (the last byte, which is part of the exponent of a number of 128 bits)
            Volatile.Write(ref memory[size], 0x40);
            Assert.True(waiting.Join(TimeSpan.FromSeconds(60)));
            Assert.True((long)turns! > 1);
        }

        expected[size] = expected[32 + size] = 0x40;
        Assert.Equal(expected, memory);
    }

    /// <summary>Only a volatile store of a number of 128 bits takes a barrier, also where the number is made of a comparison.</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("volatile", true)]
    public void OnlyAVolatileNumberOfManyBitsTakesABarrier(string isVolatile, bool hasBarrier)
    {
        using var program = Build($$"""
            define void @store(ptr %to, i32 %a) {
            %c = icmp eq i32 %a, 3
            %v = uitofp i1 %c to fp128
            store {{isVolatile}} fp128 %v, ptr %to, align 16
            ret void
            }
            """);
        Assert.Equal(hasBarrier, MethodCode.CallsOf(program, "store").Contains("WriteBarrier"));
    }

    /// <summary>A pointer, an integer of part of its bytes, and a number of 16 bits; and memory of the program's own.</summary>
    [Theory]
    [InlineData("ptr", 8, 0x1234_5678_9ABC_DEF0)]
    [InlineData("i59", 8, 0x0234_5678_9ABC_DEF0)]
    [InlineData("i31", 4, 0x1ABC_DEF0)]
    [InlineData("half", 2, 0xDEF0)]
    public void EachTypeOfTheseSizesIsTaken(string type, int size, long expected)
    {
        using var program = Build($$"""
            @memory = global [32 x i8] zeroinitializer, align 16

            define i64 @run(i64 %at) {
            %p = getelementptr inbounds i8, ptr @memory, i64 %at
            %q = getelementptr inbounds i8, ptr %p, i64 8
            store i64 1311768467463790320, ptr %p, align 1
            store i64 0, ptr %q, align 1
            %v = load volatile {{type}}, ptr %p, align {{size}}
            store volatile {{type}} %v, ptr %q, align {{size}}
            %again = load volatile {{type}}, ptr %q, align {{size}}
            %r = load i64, ptr %q, align 1
            ret i64 %r
            }
            """, AddressModel.Isolated);
        Assert.Equal(2, Anywhere(program, "run", LoadOf(size)));
        Assert.Equal(1, Anywhere(program, "run", StoreOf(size)));
        for (long at = 0; at < 9; at++)
        {
            Assert.Equal(expected, program.Call("run", at));
        }
    }
}
