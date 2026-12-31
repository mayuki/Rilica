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

    /// <summary>How many volatile loads and stores of a function the JIT is told are not aligned: it has no instruction for them that minds.</summary>
    private static int Anywhere(CompiledProgram program, string function, params OpCode[] accesses) =>
        accesses.Sum(access => MethodCode.Of(program, function).CountOf(OpCodes.Unaligned, OpCodes.Volatile, access));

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
    [InlineData("i16", 2)]
    [InlineData("i32", 4)]
    [InlineData("i64", 8)]
    public void AnAddressThatIsNotAlignedIsReadAndWritten(string type, int size)
    {
        using var program = Build(LoadAndStore(type, size));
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
    /// What is known to be aligned: a variable, an atomic one, which has to be, and what is accessed through a pointer that there is another access
    /// through on every way, which is not volatile and says how it is aligned.
    /// </summary>
    [Fact]
    public void AnAddressThatIsKnownIsAligned()
    {
        using var program = Build("""
            @flag = global i32 7, align 4
            @own = thread_local global i32 9, align 4
            @bytes = global [16 x i8] c"abcdefghijklmnop", align 1
            @numbers = global [8 x { i32, i32 }] zeroinitializer, align 8

            define i32 @variable() {
            store volatile i32 5, ptr @flag, align 4
            %v = load volatile i32, ptr @flag, align 4
            ret i32 %v
            }
            define i32 @element(i64 %i) {
            %p = getelementptr inbounds [8 x { i32, i32 }], ptr @numbers, i64 0, i64 %i, i32 1
            store volatile i32 6, ptr %p, align 4
            %v = load volatile i32, ptr %p, align 4
            ret i32 %v
            }
            define i32 @local() {
            %a = alloca i32, align 4
            store volatile i32 8, ptr %a, align 4
            %v = load volatile i32, ptr %a, align 4
            ret i32 %v
            }
            define i32 @packed(ptr %p) {
            %v = load volatile i32, ptr %p, align 1
            store volatile i32 9, ptr %p, align 1
            ret i32 %v
            }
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
            define i64 @field(ptr %s, i64 %i) {
            %p = getelementptr inbounds { i64, i32 }, ptr %s, i64 %i, i32 1
            %v = load volatile i32, ptr %p, align 4
            %q = getelementptr inbounds i8, ptr %s, i64 24
            %u = load i64, ptr %q, align 8
            %w = zext i32 %v to i64
            %r = add i64 %u, %w
            ret i64 %r
            }

            define i32 @among(i64 %i) {
            %p = getelementptr inbounds i8, ptr @numbers, i64 %i
            %v = load volatile i32, ptr %p, align 4
            ret i32 %v
            }
            define i32 @past() {
            %p = getelementptr inbounds i8, ptr @numbers, i64 5
            %v = load volatile i32, ptr %p, align 4
            ret i32 %v
            }
            define i32 @second(ptr %s) {
            %p = getelementptr inbounds i8, ptr %s, i64 4
            %v = load volatile i32, ptr %p, align 4
            ret i32 %v
            }
            define i32 @lessKnown(ptr %s) {
            %p = getelementptr inbounds i8, ptr %s, i64 4
            %v = load volatile i32, ptr %p, align 4
            %q = getelementptr inbounds i8, ptr %s, i64 2
            store i32 %v, ptr %q, align 4
            %w = load i16, ptr %s, align 2
            %z = zext i16 %w to i32
            ret i32 %z
            }
            define i32 @otherWay(ptr %s, i1 %c) {
            br i1 %c, label %plain, label %copy
            plain:
            %v = load i32, ptr %s, align 4
            ret i32 %v
            copy:
            %w = load volatile i32, ptr %s, align 4
            ret i32 %w
            }
            define i32 @table(i64 %n) {
            entry:
            br label %loop
            loop:
            %i = phi i64 [ 0, %entry ], [ %j, %loop ]
            %s = phi i32 [ 0, %entry ], [ %t, %loop ]
            %k = urem i64 %i, 7
            %p = getelementptr inbounds [8 x { i32, i32 }], ptr @numbers, i64 0, i64 %k, i32 0
            %v = load volatile i32, ptr %p, align 4
            store volatile i32 %s, ptr %p, align 4
            %t = add i32 %s, %v
            %j = add i64 %i, 1
            %c = icmp ult i64 %j, %n
            br i1 %c, label %loop, label %end
            end:
            ret i32 %t
            }
            define i32 @eachWay(ptr %s, i1 %c) {
            %v = load i32, ptr %s, align 4
            br i1 %c, label %plain, label %copy
            plain:
            ret i32 %v
            copy:
            %w = load volatile i32, ptr %s, align 4
            %r = add i32 %v, %w
            ret i32 %r
            }
            define i32 @ofThread() {
            %v = load volatile i32, ptr @own, align 4
            ret i32 %v
            }
            define i32 @nowhere(ptr %s, i64 %i) {
            ret i32 1
            lost:
            %p = getelementptr inbounds i32, ptr %p, i64 %i
            %v = load volatile i32, ptr %p, align 4
            store i32 %v, ptr %p, align 4
            br label %lost
            }
            define i32 @ofBytes() {
            %v = load volatile i32, ptr @bytes, align 4
            ret i32 %v
            }
            """);
        foreach (string function in (string[])["variable", "element", "local", "atomic", "plain", "field", "eachWay", "table", "ofBytes"])
        {
            Assert.Equal(0, Anywhere(program, function, OpCodes.Ldind_I4, OpCodes.Stind_I4));
        }

        foreach (string function in (string[])["packed", "among", "past", "second", "lessKnown", "otherWay", "ofThread"])
        {
            Assert.Equal(1, Anywhere(program, function, OpCodes.Ldind_I4));
        }

        Assert.Equal(5, program.Call("variable"));
        Assert.Equal(6, program.Call("element", 3L));
        Assert.Equal(8, program.Call("local"));
        Assert.Equal(6, program.Call("among", 28L));
        Assert.Equal(6 << 24, program.Call("among", 25L));
        Assert.Equal(0x64636261, program.Call("ofBytes"));
        Assert.Equal(9, program.Call("ofThread"));
        Assert.Equal(1, program.Call("nowhere", (nint)0, 0L));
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
