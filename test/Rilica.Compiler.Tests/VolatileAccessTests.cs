using System.Reflection.Emit;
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

    private static string[] HelpersOf(CompiledProgram program, string function) =>
        [.. MethodCode.CallsOf(program, function).Where(static name => name.Contains("Volatile", StringComparison.Ordinal))];

    [Theory]
    [InlineData("i16", 2)]
    [InlineData("i32", 4)]
    [InlineData("i64", 8)]
    public void AnAddressThatIsNotAlignedIsReadAndWritten(string type, int size)
    {
        using var program = Build(LoadAndStore(type, size));
        Assert.Equal([$"LoadVolatile{size * 8}"], HelpersOf(program, "load"));
        Assert.Equal([$"StoreVolatile{size * 8}", $"LoadVolatile{size * 8}"], HelpersOf(program, "store"));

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
    /// What needs no look at the address: a variable's, a structure's field, one that the program says is not aligned, and an atomic one, which has to
    /// be aligned.
    /// </summary>
    [Fact]
    public void AnAddressThatIsKnownIsNotLookedAt()
    {
        using var program = Build("""
            @flag = global i32 7, align 4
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
            define i32 @field(ptr %s, i64 %i) {
            %p = getelementptr inbounds { i64, i32 }, ptr %s, i64 %i, i32 1
            %v = load volatile i32, ptr %p, align 4
            store volatile i32 12, ptr %p, align 4
            ret i32 %v
            }
            define i32 @fieldOfOne(i1 %c, ptr %s, ptr %t) {
            %u = load ptr, ptr %t, align 8
            %w = select i1 %c, ptr %s, ptr %u
            %p = getelementptr inbounds i8, ptr %w, i64 4
            %v = load volatile i32, ptr %p, align 4
            ret i32 %v
            }
            define i32 @plain(ptr %p) {
            %v = load i32, ptr %p, align 4
            store i32 11, ptr %p, align 4
            ret i32 %v
            }

            define i32 @among(i64 %i) {
            %p = getelementptr inbounds i8, ptr @numbers, i64 %i
            %v = load volatile i32, ptr %p, align 4
            ret i32 %v
            }
            define i32 @past(ptr %q) {
            %p = getelementptr inbounds i8, ptr @numbers, i64 5
            %v = load volatile i32, ptr %p, align 4
            ret i32 %v
            }
            define i32 @elementOf(ptr %s, i64 %i) {
            %p = getelementptr inbounds i32, ptr %s, i64 %i
            %v = load volatile i32, ptr %p, align 4
            ret i32 %v
            }
            define i32 @ofBytes() {
            %v = load volatile i32, ptr @bytes, align 4
            ret i32 %v
            }
            """);
        foreach (string function in (string[])["variable", "element", "local", "packed", "atomic", "field", "fieldOfOne", "plain"])
        {
            Assert.Empty(HelpersOf(program, function));
        }

        foreach (string function in (string[])["among", "past", "elementOf"])
        {
            Assert.Equal(["LoadVolatile32"], HelpersOf(program, function));
        }

        Assert.Equal(5, program.Call("variable"));
        Assert.Equal(6, program.Call("element", 3L));
        Assert.Equal(8, program.Call("local"));
        Assert.Equal(6, program.Call("among", 28L));
        Assert.Equal(6 << 24, program.Call("among", 25L));
        Assert.Equal(0x64636261, program.Call("ofBytes"));
    }

    /// <summary>
    /// In a loop that moves the pointer the JIT can neither leave a load out nor compute it once, so that a plain one is as good. It has to
    /// stay a volatile one where the loop does not change the address, as one that waits for another thread, where the address is read twice,
    /// and outside of loops, as the JIT may put the function into one.
    /// </summary>
    [Fact]
    public void ACopyThroughPointersThatMoveIsOfPlainAccesses()
    {
        using var program = Build("""
            define void @copy(ptr %to, ptr %from, i64 %n) {
            entry:
            br label %loop
            loop:
            %t = phi ptr [ %to, %entry ], [ %t2, %loop ]
            %f = phi ptr [ %from, %entry ], [ %f2, %loop ]
            %i = phi i64 [ 0, %entry ], [ %j, %loop ]
            %v = load volatile i64, ptr %f, align 8
            store volatile i64 %v, ptr %t, align 8
            %t2 = getelementptr inbounds i8, ptr %t, i64 8
            %f2 = getelementptr inbounds i8, ptr %f, i64 8
            %j = add i64 %i, 8
            %c = icmp ult i64 %j, %n
            br i1 %c, label %loop, label %end
            end:
            ret void
            }
            define i32 @wait(ptr %s, i64 %at) {
            entry:
            br label %loop
            loop:
            %i = phi i32 [ 0, %entry ], [ %j, %loop ]
            %p = getelementptr inbounds i8, ptr %s, i64 %at
            %v = load volatile i32, ptr %p, align 4
            %j = add i32 %i, 1
            %c = icmp eq i32 %v, 0
            br i1 %c, label %loop, label %end
            end:
            ret i32 %j
            }
            define void @tell(ptr %s, i64 %at) {
            %p = getelementptr inbounds i8, ptr %s, i64 %at
            store volatile i32 1, ptr %p, align 4
            ret void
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
            define i32 @seldom(ptr %from, i64 %n) {
            entry:
            br label %loop
            loop:
            %i = phi i64 [ 0, %entry ], [ %j, %next ]
            %sum = phi i32 [ 0, %entry ], [ %sum2, %next ]
            %p = getelementptr inbounds i8, ptr %from, i64 %i
            %v = load volatile i32, ptr %p, align 4
            %odd = icmp ugt i64 %i, 16
            br i1 %odd, label %add, label %next
            add:
            %more = add i32 %sum, %v
            br label %next
            next:
            %sum2 = phi i32 [ %sum, %loop ], [ %more, %add ]
            %j = add i64 %i, 8
            %c = icmp ult i64 %j, %n
            br i1 %c, label %loop, label %end
            end:
            ret i32 %sum2
            }
            define i64 @twice(ptr %from, i64 %n) {
            entry:
            br label %loop
            loop:
            %f = phi ptr [ %from, %entry ], [ %f2, %loop ]
            %i = phi i64 [ 0, %entry ], [ %j, %loop ]
            %sum = phi i64 [ 0, %entry ], [ %sum2, %loop ]
            %v = load volatile i64, ptr %f, align 8
            %w = load volatile i64, ptr %f, align 8
            %d = sub i64 %v, %w
            %sum2 = add i64 %sum, %d
            %f2 = getelementptr inbounds i8, ptr %f, i64 8
            %j = add i64 %i, 8
            %c = icmp ult i64 %j, %n
            br i1 %c, label %loop, label %end
            end:
            ret i64 %sum2
            }
            """);
        Assert.Empty(HelpersOf(program, "copy"));
        Assert.DoesNotContain(OpCodes.Volatile, MethodCode.Of(program, "copy"));
        Assert.Equal(["LoadVolatile32"], HelpersOf(program, "wait"));
        Assert.Equal(["StoreVolatile32"], HelpersOf(program, "tell"));
        Assert.Equal(["LoadVolatile64", "LoadVolatile64"], HelpersOf(program, "twice"));

        // A load takes place too where its value is not used, or only on one way
        Assert.Equal(["LoadVolatile32"], HelpersOf(program, "touch"));
        Assert.Empty(HelpersOf(program, "seldom"));
        var seldom = MethodCode.Of(program, "seldom");
        Assert.InRange(Array.IndexOf(seldom, OpCodes.Ldind_I4), 0, Array.FindIndex(seldom, static op => op.FlowControl == FlowControl.Cond_Branch));

        byte[] from = [.. Enumerable.Range(1, 40).Select(static i => (byte)i)], to = new byte[40];
        fixed (byte* f = from, t = to)
        {
            program.Call("copy", (nint)t + 3, (nint)f + 1, 32L);
            Assert.Equal([0, 0, 0, .. from[1..33], 0, 0, 0, 0, 0], to);
            program.Call("tell", (nint)t, 35L);
            Assert.Equal([0, 0, 0, .. from[1..33], 1, 0, 0, 0, 0], to);
            Assert.Equal(1, program.Call("wait", (nint)f, 5L));
            Assert.Equal(0L, program.Call("twice", (nint)f + 1, 32L));
            program.Call("touch", (nint)f + 1, 32L);
            Assert.Equal(BitConverter.ToInt32(from, 25), program.Call("seldom", (nint)f + 1, 32L));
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
        Assert.Equal([$"LoadVolatile{size * 8}", $"StoreVolatile{size * 8}", $"LoadVolatile{size * 8}"], HelpersOf(program, "run"));
        for (long at = 0; at < 9; at++)
        {
            Assert.Equal(expected, program.Call("run", at));
        }
    }
}
