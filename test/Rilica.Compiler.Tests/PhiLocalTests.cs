using System.Reflection.Emit;
using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A phi and the values it takes are held in one local where none of them is needed while another is written: the
/// variable of the source that they were made of. An edge then copies nothing for them, and a function of many
/// such variables and many blocks is not made of copies. Where a value is needed past the phi's own (the phi is read
/// after the value was computed, or the value is read in the phi's block), each keeps its local and the edge
/// copies. Either way the functions compute what they did.
/// </summary>
public class PhiLocalTests
{
    private const string Functions =
        """
        target datalayout = "e-m:e-p:32:32-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm32-unknown-unknown"

        ; Two variables of a loop, each computed anew from itself
        define i64 @count(i32 %n) {
        entry:
          br label %loop
        loop:
          %i = phi i32 [ 0, %entry ], [ %next, %loop ]
          %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
          %wide = zext i32 %i to i64
          %more = add i64 %sum, %wide
          %next = add i32 %i, 1
          %again = icmp ult i32 %next, %n
          br i1 %again, label %loop, label %done
        done:
          ret i64 %more
        }

        ; The phi is read after the value that it takes next was computed
        define i32 @last(i32 %n) {
        entry:
          br label %loop
        loop:
          %i = phi i32 [ 0, %entry ], [ %next, %loop ]
          %next = add i32 %i, 1
          %again = icmp ult i32 %next, %n
          br i1 %again, label %loop, label %done
        done:
          %both = mul i32 %i, %next
          ret i32 %both
        }

        ; Two phis that take each other's value
        define i64 @turned(i64 %a, i64 %b, i32 %n) {
        entry:
          br label %loop
        loop:
          %x = phi i64 [ %a, %entry ], [ %y, %loop ]
          %y = phi i64 [ %b, %entry ], [ %x, %loop ]
          %i = phi i32 [ 0, %entry ], [ %next, %loop ]
          %next = add i32 %i, 1
          %again = icmp ult i32 %next, %n
          br i1 %again, label %loop, label %done
        done:
          %high = mul i64 %x, 1000
          %all = add i64 %high, %y
          ret i64 %all
        }

        ; The value is read in the phi's block, which another way reaches with another value for the phi
        define i32 @joined(i32 %a, i32 %c) {
        entry:
          %x = add i32 %a, 1
          %left = icmp eq i32 %c, 0
          br i1 %left, label %other, label %join
        other:
          br label %join
        join:
          %p = phi i32 [ %x, %entry ], [ 7, %other ]
          %s = mul i32 %p, %x
          ret i32 %s
        }

        ; A variable that many blocks pass on: each way assigns it or leaves it
        define i32 @steps(i32 %n, i32 %k) {
        entry:
          br label %loop
        loop:
          %i = phi i32 [ 0, %entry ], [ %next, %latch ]
          %v = phi i32 [ 1, %entry ], [ %w, %latch ]
          %odd = and i32 %i, 1
          %isodd = icmp ne i32 %odd, 0
          br i1 %isodd, label %triple, label %even
        triple:
          %v3 = mul i32 %v, 3
          br label %latch
        even:
          %big = icmp ugt i32 %v, %k
          br i1 %big, label %less, label %latch
        less:
          %v1 = sub i32 %v, %k
          br label %latch
        latch:
          %w = phi i32 [ %v3, %triple ], [ %v, %even ], [ %v1, %less ]
          %next = add i32 %i, 1
          %again = icmp ult i32 %next, %n
          br i1 %again, label %loop, label %done
        done:
          ret i32 %w
        }
        """;

    private static CompiledProgram Build() =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Functions), "phi.ll")]);

    /// <summary>How often a function's code writes a local.</summary>
    private static int Stores(CompiledProgram program, string function) =>
        MethodCode.Of(program, function).Count(static op =>
            op == OpCodes.Stloc || op == OpCodes.Stloc_S || op == OpCodes.Stloc_0 || op == OpCodes.Stloc_1 ||
            op == OpCodes.Stloc_2 || op == OpCodes.Stloc_3);

    [Fact]
    public void AVariableOfALoopIsOneLocalAndTheLoopCopiesNothing()
    {
        // Each variable is written where it begins and where it is computed anew
        using var program = Build();
        Assert.Equal(4, Stores(program, "count"));
        Assert.Equal(0L, program.Call<long>("count", 1));
        Assert.Equal(45L, program.Call<long>("count", 10));
    }

    [Fact]
    public void AVariableThatWaysPassOnIsOneLocal()
    {
        // i: where it begins and its next; v: where it begins, and in the two blocks that compute it
        using var program = Build();
        Assert.Equal(5, Stores(program, "steps"));
        Assert.Equal(Steps(1, 5), program.Call<int>("steps", 1, 5));
        Assert.Equal(Steps(12, 5), program.Call<int>("steps", 12, 5));
        Assert.Equal(Steps(40, 1000), program.Call<int>("steps", 40, 1000));

        static int Steps(int n, int k)
        {
            uint v = 1;
            for (int i = 0; i < n; i++)
            {
                v = (i & 1) != 0 ? v * 3 : v > (uint)k ? v - (uint)k : v;
            }

            return (int)v;
        }
    }

    [Fact]
    public void APhiReadAfterItsNextValueKeepsItsLocal()
    {
        using var program = Build();
        Assert.Equal(3, Stores(program, "last"));
        Assert.Equal(0, program.Call<int>("last", 1));
        Assert.Equal(90, program.Call<int>("last", 10));
    }

    [Fact]
    public void PhisThatTakeEachOthersValueAreExchanged()
    {
        using var program = Build();
        Assert.Equal(1002L, program.Call<long>("turned", 1L, 2L, 1));
        Assert.Equal(2001L, program.Call<long>("turned", 1L, 2L, 2));
        Assert.Equal(1002L, program.Call<long>("turned", 1L, 2L, 3));
    }

    [Fact]
    public void AValueReadInThePhisBlockKeepsItsLocal()
    {
        using var program = Build();
        Assert.Equal(36, program.Call<int>("joined", 5, 1));
        Assert.Equal(42, program.Call<int>("joined", 5, 0));
    }

    /// <summary>
    /// A variable that is assigned under one condition after the other is thousands of phis, each of which takes the one before. They
    /// are one local all the same, and what they are is found in no more time than there are of them.
    /// </summary>
    [Fact]
    public void AVariableOfThousandsOfPhisIsOneLocal()
    {
        const int Conditions = 20_000;
        var code = new StringBuilder(Functions.AsSpan(0, Functions.IndexOf(';', StringComparison.Ordinal)).ToString())
            .AppendLine("define i32 @long(i32 %a, i32 %k) {\nentry:\n%x0 = add i32 %a, 1\nbr label %b0\nb0:");
        for (int i = 0; i < Conditions; i++)
        {
            code.AppendLine($"""
                %t{i} = and i32 %k, {1 << (i % 16)}
                %c{i} = icmp eq i32 %t{i}, 0
                br i1 %c{i}, label %b{i + 1}, label %m{i}
                m{i}:
                %y{i} = mul i32 %x{i}, {(2 * i) + 3}
                br label %b{i + 1}
                b{i + 1}:
                %x{i + 1} = phi i32 [ %x{i}, %b{i} ], [ %y{i}, %m{i} ]
                """);
        }

        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(code.AppendLine($"ret i32 %x{Conditions}\n}}").ToString()), "long.ll")],
            new CompiledProgram.Options { Compile = static options => options.MethodLimits.Split = false });
        Assert.Equal(1 + Conditions, Stores(program, "long"));
        uint expected = 6;
        for (int i = 0; i < Conditions; i++)
        {
            expected = (0x1234 & (1 << (i % 16))) == 0 ? expected : expected * (uint)((2 * i) + 3);
        }

        Assert.Equal((int)expected, program.Call<int>("long", 5, 0x1234));
    }

    [Fact]
    public void ABlockThatNothingLeadsToMayReadAnyValue()
    {
        using var program = CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(string.Concat(
            Functions.AsSpan(0, Functions.IndexOf(';', StringComparison.Ordinal)),
            """
            define i32 @f(i32 %a, i32 %n) {
            entry:
              %x = mul i32 %a, 3
              %c = icmp ugt i32 %n, 5
              br i1 %c, label %left, label %right
            left:
              %l = add i32 %x, %n
              br label %end
            right:
              %r = sub i32 %x, %n
              br label %end
            lost:
              %z = add i32 %l, %r
              %w = mul i32 %z, %z
              br label %end
            end:
              %p = phi i32 [ %l, %left ], [ %r, %right ], [ %w, %lost ]
              %q = xor i32 %p, %x
              ret i32 %q
            }
            """)), "lost.ll")]);
        Assert.Equal(21 ^ 15, program.Call<int>("f", 5, 6));
        Assert.Equal(10 ^ 15, program.Call<int>("f", 5, 5));
    }
}
