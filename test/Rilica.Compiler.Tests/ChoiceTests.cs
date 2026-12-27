using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A <c>select</c>, and the lesser or the greater of two numbers, are a jump over an assignment to the local of the value. Nothing
/// is on the stack at that jump, and where the local has one of the two values already there is one assignment.
/// </summary>
public class ChoiceTests
{
    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            """ + functions), "choice.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    private static int Locals(CompiledProgram program, string function) => program.Type("F0").GetMethod(function)!.GetMethodBody()!.LocalVariables.Count;

    [Fact]
    public unsafe void NothingWaitsOnTheStackWhileAValueIsChosen()
    {
        // The address of each store is computed after the value: the JIT would put it into a local over the jump
        using var program = Build("""
            define void @stores(ptr %p, i64 %i, i32 %a, i32 %b) {
              %q = getelementptr i32, ptr %p, i64 %i
              %c = icmp slt i32 %a, 0
              %x = select i1 %c, i32 %b, i32 %a
              store i32 %x, ptr %q, align 4
              %r = getelementptr i32, ptr %q, i64 %i
              %y = call i32 @llvm.umin.i32(i32 %a, i32 65535)
              store i32 %y, ptr %r, align 4
              ret void
            }
            define i32 @sum(i32 %a, i32 %b) {
              %m = call i32 @llvm.smax.i32(i32 %a, i32 %b)
              %c = icmp eq i32 %a, 7
              %s = select i1 %c, i32 %b, i32 1
              %all = sub i32 %a, %s
              %r = mul i32 %all, %m
              ret i32 %r
            }
            declare i32 @llvm.umin.i32(i32, i32)
            declare i32 @llvm.smax.i32(i32, i32)
            """);
        foreach (var (a, b) in ((int, int)[])[(5, 9), (-5, 9), (70000, 1), (7, -3)])
        {
            int[] made = new int[5];
            fixed (int* p = made)
            {
                program.Call("stores", (nint)p, 2L, a, b);
            }

            Assert.Equal([0, 0, a < 0 ? b : a, 0, (int)Math.Min((uint)a, 65535)], made);
            Assert.Equal((a - (a == 7 ? b : 1)) * Math.Max(a, b), program.Call<int>("sum", a, b));
        }

        // One local for each value that is chosen, and none beside them
        Assert.InRange(Locals(program, "stores"), 2, 3);
        Assert.Equal(2, Locals(program, "sum"));
    }

    /// <summary>
    /// A variable that a loop changes under a condition: the value that is chosen is held where the variable is, on either side of
    /// the select, and what is compared with it is read before it is written.
    /// </summary>
    [Theory]
    [InlineData("%c = icmp sgt i64 %v, %x\n%next = select i1 %c, i64 %v, i64 %x")]
    [InlineData("%c = icmp sgt i64 %v, %x\n%next = select i1 %c, i64 %x, i64 %v")]
    [InlineData("%c = icmp sgt i64 %x, 40\n%d = sub i64 %x, %v\n%e = add i64 %x, %v\n%next = select i1 %c, i64 %d, i64 %e")]
    [InlineData("%c = icmp sgt i64 %x, 40\n%next = select i1 %c, i64 0, i64 %v")]
    [InlineData("%d = sub i64 %x, %v\n%c = icmp slt i64 %d, 0\n%next = select i1 %c, i64 %x, i64 %d")]
    [InlineData("%d = sub i64 %x, %v\n%c = icmp slt i64 %d, 0\n%next = select i1 %c, i64 %d, i64 %x")]
    [InlineData("%next = call i64 @llvm.smax.i64(i64 %x, i64 %v)")]
    [InlineData("%next = call i64 @llvm.smin.i64(i64 %v, i64 %x)")]
    [InlineData("%d = mul i64 %x, 3\n%e = add i64 %d, %v\n%next = call i64 @llvm.umin.i64(i64 %x, i64 %e)")]
    [InlineData("%d = mul i64 %x, 3\n%e = add i64 %x, %v\n%next = call i64 @llvm.umax.i64(i64 %d, i64 %e)")]
    [InlineData("%next = call i64 @llvm.umin.i64(i64 100, i64 %v)")]
    public unsafe void AVariableThatIsChosenAnewAtEachTurn(string turn)
    {
        using var program = Build($$"""
            define i64 @run(ptr %p, i64 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %j, %loop ]
              %x = phi i64 [ 11, %entry ], [ %next, %loop ]
              %q = getelementptr i64, ptr %p, i64 %i
              %v = load i64, ptr %q, align 8
              {{turn}}
              store i64 %next, ptr %q, align 8
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, %n
              br i1 %again, label %loop, label %done
            done:
              ret i64 %next
            }
            declare i64 @llvm.smax.i64(i64, i64)
            declare i64 @llvm.smin.i64(i64, i64)
            declare i64 @llvm.umax.i64(i64, i64)
            declare i64 @llvm.umin.i64(i64, i64)
            """);
        long[] numbers = [3, 90, -7, 41, 40, 12, -100, 66, 0, 5], made = [.. numbers], expected = new long[numbers.Length];
        long x = 11;
        for (int i = 0; i < numbers.Length; i++)
        {
            long v = numbers[i];
            x = turn switch
            {
                _ when turn.Contains("sgt i64 %v", StringComparison.Ordinal) => v > x == turn.EndsWith("%x", StringComparison.Ordinal) ? v : x,
                _ when turn.Contains("i64 %d, i64 %e", StringComparison.Ordinal) && turn.Contains("select", StringComparison.Ordinal) => x > 40 ? x - v : x + v,
                _ when turn.Contains("i64 0, i64 %v", StringComparison.Ordinal) => x > 40 ? 0 : v,
                _ when turn.Contains("slt", StringComparison.Ordinal) => x - v < 0 == turn.EndsWith("%d", StringComparison.Ordinal) ? x : x - v,
                _ when turn.Contains("smax", StringComparison.Ordinal) => Math.Max(x, v),
                _ when turn.Contains("smin", StringComparison.Ordinal) => Math.Min(x, v),
                _ when turn.Contains("%x, i64 %e", StringComparison.Ordinal) => (long)Math.Min((ulong)x, (ulong)((x * 3) + v)),
                _ when turn.Contains("umax", StringComparison.Ordinal) => (long)Math.Max((ulong)(x * 3), (ulong)(x + v)),
                _ => (long)Math.Min(100ul, (ulong)v),
            };
            expected[i] = x;
        }

        fixed (long* p = made)
        {
            Assert.Equal(x, program.Call<long>("run", (nint)p, (long)numbers.Length));
        }

        Assert.Equal(expected, made);
    }

    [Fact]
    public void ValuesOfEveryTypeAreChosen()
    {
        using var program = Build("""
            define double @doubles(double %a, double %b) {
              %c = fcmp olt double %a, %b
              %m = select i1 %c, double %b, double %a
              %r = fsub double %a, %m
              ret double %r
            }
            define float @floats(i1 %c, float %a) {
              %m = select i1 %c, float %a, float 1.5
              %r = fadd float %a, %m
              ret float %r
            }
            define i8 @bytes(i8 %a, i8 %b) {
              %c = icmp ult i8 %a, %b
              %m = select i1 %c, i8 %b, i8 -1
              %r = lshr i8 %m, 1
              ret i8 %r
            }
            define ptr @pointers(ptr %a, ptr %b) {
              %c = icmp eq ptr %a, null
              %m = select i1 %c, ptr %b, ptr %a
              %r = getelementptr i8, ptr %m, i64 1
              ret ptr %r
            }
            define i32 @wide(i40 %a, i40 %b) {
              %s = add i40 %a, 1
              %m = call i40 @llvm.umax.i40(i40 %s, i40 %b)
              %n = call i40 @llvm.smin.i40(i40 %m, i40 %s)
              %t = trunc i40 %n to i32
              ret i32 %t
            }
            declare i40 @llvm.umax.i40(i40, i40)
            declare i40 @llvm.smin.i40(i40, i40)
            """);
        Assert.Equal((-3.0, 0.0), (program.Call<double>("doubles", 1.0, 4.0), program.Call<double>("doubles", 4.0, 1.0)));
        Assert.Equal((5f, 4f), (program.Call<float>("floats", 1, 2.5f), program.Call<float>("floats", 0, 2.5f)));
        Assert.Equal((100, 127), (program.Call<int>("bytes", 7, 200) & 0xFF, program.Call<int>("bytes", 201, 200) & 0xFF));
        Assert.Equal((78, 6), (program.Call<nint>("pointers", (nint)0, (nint)77), program.Call<nint>("pointers", (nint)5, (nint)77)));

        // What is above the 40 bits of a number says nothing: the greatest and 1 are 0, and 5 is more than that but not less
        Assert.Equal((0, 9), (program.Call<int>("wide", 0xFF_FFFF_FFFFL, 5L), program.Call<int>("wide", 8L, 5L)));

        // The least number of 40 bits is the greatest without a sign, and then less than 1 with it
        Assert.Equal(0, program.Call<int>("wide", 0L, 0x80_0000_0000L));
    }

    /// <summary>Where a program computes both conditions of && or || and wants a number of it, that is one operation on the two and no jump.</summary>
    [Fact]
    public void TwoConditionsAreOneNumberWithoutAJump()
    {
        using var program = Build("""
            define i32 @either(i64 %a, i64 %b, i64 %c) {
              %x = icmp ne i64 %a, 0
              %y = icmp ugt i64 %b, 5
              %z = icmp eq i64 %c, 1
              %1 = select i1 %x, i1 true, i1 %y
              %2 = select i1 %1, i1 true, i1 %z
              %r = zext i1 %2 to i32
              ret i32 %r
            }
            define i32 @both(i64 %a, i64 %b, i64 %c) {
              %x = icmp ne i64 %a, 0
              %y = icmp ugt i64 %b, 5
              %z = trunc i64 %c to i1
              %1 = select i1 %z, i1 %y, i1 false
              %2 = select i1 %x, i1 %1, i1 false
              %r = sext i1 %2 to i32
              ret i32 %r
            }
            """);
        for (int i = 0; i < 8; i++)
        {
            bool x = (i & 1) != 0, y = (i & 2) != 0, z = (i & 4) != 0;
            object[] numbers = [x ? 1L << 40 : 0L, y ? -1L : 5L, z ? 1L : 6L];
            Assert.Equal(x || y || z ? 1 : 0, program.Call<int>("either", numbers));
            Assert.Equal(x && y && z ? -1 : 0, program.Call<int>("both", numbers));
        }

        foreach (string function in (string[])["either", "both"])
        {
            Assert.DoesNotContain(MethodCode.Of(program, function), static code => code.FlowControl is FlowControl.Cond_Branch or FlowControl.Branch);
        }
    }

    /// <summary>
    /// The second condition of || may be any number where the first holds: what a shift by all bits of a number leaves, or a
    /// byte in memory that is no truth value. The result is 1 all the same.
    /// </summary>
    [Theory]
    [InlineData("%s = lshr i32 %x, 32\n%b = trunc i32 %s to i1")]
    [InlineData("%w = zext i32 %x to i64\n%s = lshr i64 %w, 64\n%b = trunc i64 %s to i1")]
    [InlineData("%s = lshr i32 %x, 32\n%t = trunc i32 %s to i1\n%b = freeze i1 %t")]
    [InlineData("%b = load i1, ptr @byte, align 1")]
    public void WhatIsNotAskedForDoesNotShow(string second)
    {
        using var program = Build($$"""
            @byte = global i8 0
            define i32 @either(i32 %c, i32 %x) {
              %n = trunc i32 %x to i8
              store i8 %n, ptr @byte, align 1
              %a = icmp ne i32 %c, 0
              {{second}}
              %o = select i1 %a, i1 true, i1 %b
              %r = zext i1 %o to i32
              ret i32 %r
            }
            """);
        Assert.Equal((1, 1, 1), (program.Call<int>("either", 1, 2), program.Call<int>("either", 5, 255), program.Call<int>("either", 1, 0)));
        Assert.Equal(0, program.Call<int>("either", 0, 0));
    }

    /// <summary>
    /// In a memory of the program's own values share locals, and a field is loaded by the masked address of its structure: the
    /// condition reads the pointer from the local that the value gets, though the pointer is no operand of what loads.
    /// </summary>
    [Fact]
    public void TheConditionIsReadBeforeItsLocalIsWritten()
    {
        using var program = Build("""
            define i64 @flags(ptr %p) {
              %q = load ptr, ptr %p, align 8
              %f = getelementptr i8, ptr %q, i64 8
              %v = load i32, ptr %f, align 4
              %b = and i32 %v, 4
              %c = icmp eq i32 %b, 0
              %s = select i1 %c, i64 12345678901, i64 98765432109
              %g = load i64, ptr %p, align 8
              %r = xor i64 %s, %g
              ret i64 %r
            }
            define i32 @least(ptr %p) {
              %q = load ptr, ptr %p, align 8
              %n = load i64, ptr %q, align 8
              %f = getelementptr i8, ptr %q, i64 8
              %v = load i64, ptr %f, align 4
              %m = call i64 @llvm.umin.i64(i64 %n, i64 %v)
              %t = trunc i64 %m to i32
              ret i32 %t
            }
            define ptr @make(i64 %n, i32 %v) {
              store ptr @element, ptr @at, align 8
              store i64 %n, ptr @element, align 8
              store i32 %v, ptr getelementptr (i8, ptr @element, i64 8), align 8
              ret ptr @at
            }
            declare i64 @llvm.umin.i64(i64, i64)
            @element = internal global [2 x i64] zeroinitializer
            @at = internal global ptr null
            """, AddressModel.Isolated);
        foreach (var (n, v) in ((long, int)[])[(1000, 4), (1000, 3), (2, 12)])
        {
            long at = program.Call<long>("make", n, v), element = program.Call<long>("flags", at) ^ ((v & 4) == 0 ? 12345678901 : 98765432109);
            Assert.InRange(element, 1, uint.MaxValue);
            Assert.Equal((int)Math.Min(n, v), program.Call<int>("least", at));
        }
    }
}
