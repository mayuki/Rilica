using System.Reflection.Emit;
using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>What the functions of <see cref="KeptOffsetTests"/> call: it changes what a pointer points at.</summary>
public static class KeptOffsetHost
{
    [ThreadStatic]
    internal static Action<long>? Changed;

    public static void changes(long pointer) => Changed?.Invoke(pointer);

    public static void changes32(int pointer) => Changed?.Invoke(pointer);
}

/// <summary>
/// A masked pointer that several accesses go through is made an offset of the memory once, and the accesses that
/// every way to them leads through such a one take what was kept. An access that a way reaches without one makes
/// the offset itself: nothing is taken that was not computed, and nothing that was computed of another pointer. A
/// pointer that is cut to 32 bits or widened from them is made an offset at each access: that is a move between
/// registers, and nothing to keep. Whatever the pointers are, the functions do the same.
/// </summary>
public class KeptOffsetTests
{
    private const string Header64 =
        """
        target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm64-unknown-unknown"

        """;

    private const string Header32 =
        """
        target datalayout = "e-m:e-p:32:32-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm32-unknown-unknown"

        """;

    /// <summary>Three numbers of 64 bits at a pointer, read and added: in one block, and over a branch.</summary>
    private const string Functions =
        """
        declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)
        declare void @changes(ptr)

        define i64 @sum(ptr %p) {
          %a = load i64, ptr %p
          %q = getelementptr i8, ptr %p, i32 8
          %b = load i64, ptr %q
          %r = getelementptr i8, ptr %p, i32 16
          %c = load i64, ptr %r
          %s = add i64 %a, %b
          %t = add i64 %s, %c
          ret i64 %t
        }

        ; Every way to the accesses after the branch has been through the one before it
        define i64 @either(ptr %p) {
        entry:
          %a = load i64, ptr %p
          %z = icmp eq i64 %a, 0
          br i1 %z, label %none, label %some
        some:
          %q = getelementptr i8, ptr %p, i32 8
          %b = load i64, ptr %q
          ret i64 %b
        none:
          %r = getelementptr i8, ptr %p, i32 16
          %c = load i64, ptr %r
          ret i64 %c
        }

        ; One way to the accesses at the end has been through none
        define i64 @maybe(ptr %p, i64 %c) {
        entry:
          %z = icmp eq i64 %c, 0
          br i1 %z, label %join, label %read
        read:
          %a = load i64, ptr %p
          br label %join
        join:
          %x = phi i64 [ 0, %entry ], [ %a, %read ]
          %q = getelementptr i8, ptr %p, i32 8
          %b = load i64, ptr %q
          %r = getelementptr i8, ptr %p, i32 16
          %d = load i64, ptr %r
          %s = add i64 %x, %b
          %t = add i64 %s, %d
          ret i64 %t
        }

        ; A pointer that is another each time around: the keys of a chain of nodes (a key, then the next node)
        define i64 @chain(ptr %head) {
        entry:
          br label %loop
        loop:
          %node = phi ptr [ %head, %entry ], [ %next, %loop ]
          %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
          %left = phi i32 [ 16, %entry ], [ %fewer, %loop ]
          %key = load i64, ptr %node
          %link = getelementptr i8, ptr %node, i32 8
          %next = load ptr, ptr %link
          %more = add i64 %sum, %key
          %fewer = sub i32 %left, 1
          %last = icmp eq ptr %next, null
          %spent = icmp eq i32 %fewer, 0
          %stop = or i1 %last, %spent
          br i1 %stop, label %done, label %loop
        done:
          ret i64 %more
        }

        ; A pointer found in memory anew each time around, by an instruction in the middle of the block
        define i64 @slots(ptr %table, i32 %count) {
        entry:
          br label %loop
        loop:
          %i = phi i32 [ 0, %entry ], [ %j, %loop ]
          %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
          %slot = getelementptr ptr, ptr %table, i32 %i
          %item = load ptr, ptr %slot
          %first = load i64, ptr %item
          %at = getelementptr i8, ptr %item, i32 8
          %second = load i64, ptr %at
          %both = add i64 %first, %second
          %more = add i64 %sum, %both
          %j = add i32 %i, 1
          %again = icmp ult i32 %j, %count
          br i1 %again, label %loop, label %done
        done:
          ret i64 %more
        }

        ; What is kept of a pointer is kept over a call, which changes what the pointer points at and not the pointer
        define i64 @around(ptr %p) {
          %a = load i64, ptr %p
          call void @changes(ptr %p)
          %q = getelementptr i8, ptr %p, i32 8
          %b = load i64, ptr %q
          %s = add i64 %a, %b
          ret i64 %s
        }

        ; Stores keep it as loads do, and a block that is copied takes it
        define void @fill(ptr %p, ptr %to) {
          store i64 1, ptr %p
          %q = getelementptr i8, ptr %p, i32 8
          store i64 2, ptr %q
          call void @llvm.memcpy.p0.p0.i64(ptr %to, ptr %p, i64 16, i1 false)
          ret void
        }

        define i64 @apart(ptr %p, ptr %q) {
          %a = load i64, ptr %p
          %b = load i64, ptr %q
          %s = add i64 %a, %b
          ret i64 %s
        }

        define i64 @twice(ptr %p, ptr %q) {
          %a = load i64, ptr %p
          %r = getelementptr i8, ptr %p, i32 8
          %b = load i64, ptr %r
          %s = add i64 %a, %b
          ret i64 %s
        }
        """;

    private const long Address = 0x40000;

    public enum Pointers
    {
        Masked,
        Cut,
        Of32Bits,
    }

    private static CompiledProgram Build(Pointers pointers)
    {
        string source = pointers == Pointers.Of32Bits
            ? Header32 + Functions.Replace("@changes", "@changes32", StringComparison.Ordinal)
            : Header64 + Functions;
        var module = ModuleLoader.Load(Encoding.UTF8.GetBytes(source), "kept.ll");
        return CompiledProgram.Build([module], new CompiledProgram.Options
        {
            Link = options => options.MaxMemory = pointers == Pointers.Cut ? 1L << 32 : options.MaxMemory,
            Compile = options => options.ImportBindings["env"] =
                new ImportBinding(typeof(KeptOffsetHost).Assembly.GetName().Name!, typeof(KeptOffsetHost).FullName!),
        });
    }

    /// <summary>How often a function's code makes a pointer an offset of the memory.</summary>
    private static int Offsets(CompiledProgram program, string function, Pointers pointers)
    {
        var code = MethodCode.Of(program, function);
        return pointers switch
        {
            Pointers.Masked => code.CountOf(OpCodes.And, OpCodes.Conv_U),
            Pointers.Cut => code.CountOf(OpCodes.Conv_U4, OpCodes.Conv_U),
            _ => code.CountOf(OpCodes.Conv_U),
        };
    }

    /// <summary>
    /// How many offsets a function's code is to make: of masked pointers what is kept is taken, and a pointer that
    /// is cut or widened is made an offset at each access.
    /// </summary>
    private static int Expected(Pointers pointers, int kept, int accesses) => pointers == Pointers.Masked ? kept : accesses;

    private static object Pointer(Pointers pointers, long address) => pointers == Pointers.Of32Bits ? (object)(int)address : address;

    private static void Write(CompiledProgram program, long address, params long[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            program.Memory.WriteInt64(address + (8 * i), values[i]);
        }
    }

    [Theory]
    [InlineData(Pointers.Masked)]
    [InlineData(Pointers.Cut)]
    [InlineData(Pointers.Of32Bits)]
    public void TheAccessesOfABlockThroughOnePointerMakeItAnOffsetOnce(Pointers pointers)
    {
        using var program = Build(pointers);
        Assert.Equal(Expected(pointers, kept: 1, accesses: 3), Offsets(program, "sum", pointers));
        Write(program, Address, 100, 20, 3);
        Assert.Equal(123L, program.Call<long>("sum", Pointer(pointers, Address)));
    }

    [Theory]
    [InlineData(Pointers.Masked)]
    [InlineData(Pointers.Cut)]
    [InlineData(Pointers.Of32Bits)]
    public void AnAccessTakesWhatEveryWayToItHasKept(Pointers pointers)
    {
        using var program = Build(pointers);
        Assert.Equal(Expected(pointers, kept: 1, accesses: 3), Offsets(program, "either", pointers));
        Write(program, Address, 1, 20, 3);
        Assert.Equal(20L, program.Call<long>("either", Pointer(pointers, Address)));
        Write(program, Address, 0, 20, 3);
        Assert.Equal(3L, program.Call<long>("either", Pointer(pointers, Address)));
    }

    [Theory]
    [InlineData(Pointers.Masked)]
    [InlineData(Pointers.Cut)]
    [InlineData(Pointers.Of32Bits)]
    public void AnAccessThatAWayReachesWithNothingKeptMakesTheOffsetItself(Pointers pointers)
    {
        // Once where one way reads, and once where the ways meet: the other way has kept nothing
        using var program = Build(pointers);
        Assert.Equal(Expected(pointers, kept: 2, accesses: 3), Offsets(program, "maybe", pointers));
        Write(program, Address, 100, 20, 3);
        Assert.Equal(23L, program.Call<long>("maybe", Pointer(pointers, Address), 0L));
        Assert.Equal(123L, program.Call<long>("maybe", Pointer(pointers, Address), 1L));
    }

    [Theory]
    [InlineData(Pointers.Masked)]
    [InlineData(Pointers.Cut)]
    [InlineData(Pointers.Of32Bits)]
    public void WhatIsKeptOfAPointerIsNotTakenForTheOneThatFollowsItInALoop(Pointers pointers)
    {
        using var program = Build(pointers);
        Assert.Equal(Expected(pointers, kept: 1, accesses: 2), Offsets(program, "chain", pointers));

        // Three nodes, the last of which has no next
        long[] nodes = [Address, Address + 0x1000, Address + 0x300];
        for (int i = 0; i < nodes.Length; i++)
        {
            Write(program, nodes[i], 10 * (i + 1), i + 1 < nodes.Length ? nodes[i + 1] : 0);
        }

        Assert.Equal(60L, program.Call<long>("chain", Pointer(pointers, Address)));

        // The pointers of a table, each to a pair
        const long table = Address + 0x2000;
        int pointerSize = pointers == Pointers.Of32Bits ? 4 : 8;
        for (int i = 0; i < 3; i++)
        {
            long pair = Address + 0x3000 + (0x100 * i);
            Write(program, pair, i + 1, 100 * (i + 1));
            if (pointerSize == 4)
            {
                program.Memory.WriteInt32(table + (4 * i), (int)pair);
            }
            else
            {
                program.Memory.WriteInt64(table + (8 * i), pair);
            }
        }

        Assert.Equal(606L, program.Call<long>("slots", Pointer(pointers, table), 3));
    }

    [Theory]
    [InlineData(Pointers.Masked)]
    [InlineData(Pointers.Cut)]
    [InlineData(Pointers.Of32Bits)]
    public void WhatIsKeptIsKeptOverACall(Pointers pointers)
    {
        using var program = Build(pointers);
        Assert.Equal(Expected(pointers, kept: 1, accesses: 2), Offsets(program, "around", pointers));
        Write(program, Address, 100, 20);
        var memory = program.Memory;
        KeptOffsetHost.Changed = pointer => memory.WriteInt64(pointer + 8, 7);
        try
        {
            Assert.Equal(107L, program.Call<long>("around", Pointer(pointers, Address)));
        }
        finally
        {
            KeptOffsetHost.Changed = null;
        }
    }

    [Theory]
    [InlineData(Pointers.Masked)]
    [InlineData(Pointers.Cut)]
    [InlineData(Pointers.Of32Bits)]
    public void StoresKeepTheOffsetAndACopiedBlockTakesIt(Pointers pointers)
    {
        // One offset for the pointer that is stored through and copied from, and one for where the copy goes
        using var program = Build(pointers);
        Assert.Equal(Expected(pointers, kept: 2, accesses: 4), Offsets(program, "fill", pointers));
        program.Call("fill", Pointer(pointers, Address), Pointer(pointers, Address + 0x100));
        Assert.Equal(1L, program.Memory.ReadInt64(Address + 0x100));
        Assert.Equal(2L, program.Memory.ReadInt64(Address + 0x108));
    }

    [Theory]
    [InlineData(Pointers.Masked)]
    [InlineData(Pointers.Cut)]
    [InlineData(Pointers.Of32Bits)]
    public void OnlyAPointerThatSeveralAccessesGoThroughHasALocalForItsOffset(Pointers pointers)
    {
        using var program = Build(pointers);
        int Locals(string function) => program.Type("F0").GetMethod(function)!.GetMethodBody()!.LocalVariables.Count;
        Assert.Equal(Locals("apart") + Expected(pointers, kept: 1, accesses: 0), Locals("twice"));
        Assert.Equal(2, Offsets(program, "apart", pointers));
        Assert.Equal(Expected(pointers, kept: 1, accesses: 2), Offsets(program, "twice", pointers));
    }

    [Theory]
    [InlineData(Pointers.Masked)]
    [InlineData(Pointers.Cut)]
    [InlineData(Pointers.Of32Bits)]
    public void OnlyAMethodThatKeepsOffsetsHasItsLocalsZeroWhenItIsEntered(Pointers pointers)
    {
        // A local that was read before it was written would then be the memory's start, and no address of the host
        using var program = Build(pointers);
        bool Zeroed(string function) => program.Type("F0").GetMethod(function)!.GetMethodBody()!.InitLocals;
        Assert.Equal(pointers == Pointers.Masked, Zeroed("twice"));
        Assert.False(Zeroed("apart"));
    }
}
