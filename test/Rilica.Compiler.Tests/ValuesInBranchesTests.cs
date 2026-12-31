using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// What only one way behind a jump uses is computed there (<c>ValuesInBranches</c>): that it is, that what is not to be moved
/// stays, and that the functions compute what the IR says.
/// </summary>
public unsafe class ValuesInBranchesTests
{
    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            """ + functions), "branches.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>Whether a function has its only instruction of a kind behind its first jump.</summary>
    private static bool IsBehindAJump(CompiledProgram program, string function, OpCode code)
    {
        var codes = MethodCode.Of(program, function);
        Assert.Single(codes, code);
        return Array.IndexOf(codes, code) > Array.FindIndex(codes, static c => c.FlowControl == FlowControl.Cond_Branch);
    }

    /// <summary>A function with a product before its first jump: what is behind that, whether the product goes there, and what the function returns.</summary>
    public static TheoryData<string, bool, Func<long, long, long>> Products => new()
    {
        // One way uses it, once or more
        {
            """
              br i1 %c, label %one, label %end
            one:
              %x = add i64 %v, %b
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %x, %one ]
              ret i64 %r
            """, true, static (a, b) => a < b ? (a * b) + b : a
        },
        {
            """
              br i1 %c, label %one, label %two
            one:
              %x = add i64 %v, %b
              %y = xor i64 %v, %x
              ret i64 %y
            two:
              ret i64 %b
            """, true, static (a, b) => a < b ? (a * b) ^ ((a * b) + b) : b
        },

        // A block that nothing leads to is no way: a phi takes the product from it beside the way that does use it, beside the
        // block of the product, and alone
        {
            """
              br i1 %c, label %one, label %end
            one:
              %x = add i64 %v, %b
              br label %end
            dead:
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %x, %one ], [ %v, %dead ]
              ret i64 %r
            """, true, static (a, b) => a < b ? (a * b) + b : a
        },
        {
            """
              br i1 %c, label %end, label %one
            one:
              br label %end
            dead:
              br label %end
            end:
              %r = phi i64 [ %v, %0 ], [ %b, %one ], [ %v, %dead ]
              ret i64 %r
            """, false, static (a, b) => a < b ? a * b : b
        },
        {
            """
              br i1 %c, label %one, label %end
            one:
              br label %end
            dead:
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %b, %one ], [ %v, %dead ]
              ret i64 %r
            """, false, static (a, b) => a < b ? b : a
        },

        // Two blocks behind one jump, and behind a second
        {
            """
              br i1 %c, label %one, label %end
            one:
              %d = icmp eq i64 %a, 3
              br i1 %d, label %two, label %three
            two:
              %x = add i64 %v, %b
              br label %end
            three:
              %y = sub i64 %v, %b
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %x, %two ], [ %y, %three ]
              ret i64 %r
            """, true, static (a, b) => a < b ? a == 3 ? (a * b) + b : (a * b) - b : a
        },

        // A phi takes it on the way from a block of its own
        {
            """
              br i1 %c, label %one, label %end
            one:
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %v, %one ]
              ret i64 %r
            """, true, static (a, b) => a < b ? a * b : a
        },

        // On the way from the block that computes it, on both ways, and where both meet again: computed whatever the condition is
        {
            """
              br i1 %c, label %one, label %end
            one:
              br label %end
            end:
              %r = phi i64 [ %v, %0 ], [ %a, %one ]
              ret i64 %r
            """, false, static (a, b) => a < b ? a : a * b
        },
        {
            """
              br i1 %c, label %one, label %two
            one:
              %x = add i64 %v, %b
              ret i64 %x
            two:
              %y = sub i64 %v, %b
              ret i64 %y
            """, false, static (a, b) => a < b ? (a * b) + b : (a * b) - b
        },
        {
            """
              br i1 %c, label %one, label %end
            one:
              br label %end
            end:
              %w = phi i64 [ %b, %0 ], [ %a, %one ]
              %r = add i64 %w, %v
              ret i64 %r
            """, false, static (a, b) => (a < b ? a : b) + (a * b)
        },

        // A loop uses it: it is computed before that, once
        {
            """
              br i1 %c, label %loop, label %end
            loop:
              %i = phi i64 [ 0, %0 ], [ %j, %loop ]
              %s = phi i64 [ 0, %0 ], [ %t, %loop ]
              %t = add i64 %s, %v
              %j = add i64 %i, 1
              %d = icmp ult i64 %j, 5
              br i1 %d, label %loop, label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %t, %loop ]
              ret i64 %r
            """, false, static (a, b) => a < b ? 5 * a * b : a
        },
        {
            """
              br i1 %c, label %before, label %end
            before:
              br label %loop
            loop:
              %i = phi i64 [ 0, %before ], [ %j, %loop ]
              %s = phi i64 [ 0, %before ], [ %t, %loop ]
              %t = add i64 %s, %v
              %j = add i64 %i, 1
              %d = icmp ult i64 %j, 5
              br i1 %d, label %loop, label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %t, %loop ]
              ret i64 %r
            """, true, static (a, b) => a < b ? 5 * a * b : a
        },
    };

    [Theory]
    [MemberData(nameof(Products))]
    public void AProductIsComputedWhereItIsUsed(string rest, bool isMoved, Func<long, long, long> expected)
    {
        using var program = Build($$"""
            define i64 @run(i64 %a, i64 %b) {
              %c = icmp slt i64 %a, %b
              %v = mul i64 %a, %b
            {{rest}}
            }
            """);
        Assert.Equal(isMoved, IsBehindAJump(program, "run", OpCodes.Mul));
        foreach (var (a, b) in ((long, long)[])[(3, 7), (5, 7), (7, 5), (-9, 1L << 40)])
        {
            Assert.Equal(expected(a, b), program.Call<long>("run", a, b));
        }
    }

    [Fact]
    public void WhatOnlyAMovedValueNeedsGoesWithIt()
    {
        using var program = Build("""
            define i64 @run(i64 %a, i64 %b) {
              %c = icmp slt i64 %a, %b
              %u = mul i64 %a, %b
              %w = call i64 @llvm.umax.i64(i64 %u, i64 77)
              %v = xor i64 %w, 5
              br i1 %c, label %one, label %end
            one:
              %x = add i64 %v, %w
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %x, %one ]
              ret i64 %r
            }
            declare i64 @llvm.umax.i64(i64, i64)
            """);
        Assert.True(IsBehindAJump(program, "run", OpCodes.Mul));
        Assert.True(IsBehindAJump(program, "run", OpCodes.Xor));
        Assert.Equal((77 ^ 5) + 77, program.Call<long>("run", 2L, 3L));
        Assert.Equal((200 ^ 5) + 200, program.Call<long>("run", 10L, 20L));
        Assert.Equal(9, program.Call<long>("run", 9L, 3L));
    }

    [Fact]
    public void ABackEdgeAndAnExitBothNeedTheProduct()
    {
        using var program = Build("""
            define i64 @run(i64 %n, i64 %factor) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %next, %loop ]
              %acc = phi i64 [ 1, %entry ], [ %product, %loop ]
              %product = mul i64 %acc, %factor
              %next = add i64 %i, 1
              %again = icmp ult i64 %next, %n
              br i1 %again, label %loop, label %done
            done:
              %r = add i64 %product, 7
              ret i64 %r
            }
            """);
        Assert.False(IsBehindAJump(program, "run", OpCodes.Mul));
        Assert.Equal(10, program.Call<long>("run", 1L, 3L));
        Assert.Equal(88, program.Call<long>("run", 4L, 3L));
    }

    [Fact]
    public void WhatALoopComputesForBehindItIsComputedThere()
    {
        // (the product of the last turn)
        using var program = Build("""
            define i64 @run(i64 %n) {
              br label %loop
            loop:
              %i = phi i64 [ 1, %0 ], [ %j, %loop ]
              %j = add i64 %i, %i
              %v = mul i64 %i, %n
              %c = icmp ult i64 %j, %n
              br i1 %c, label %loop, label %end
            end:
              ret i64 %v
            }
            """);
        Assert.True(IsBehindAJump(program, "run", OpCodes.Mul));
        Assert.Equal(64 * 100, program.Call<long>("run", 100L));
        Assert.Equal(1, program.Call<long>("run", 1L));
    }

    /// <summary>A load goes over one jump, and over nothing that writes; one that a program wants to see stays.</summary>
    [Theory]
    [InlineData("load i64", "", "one", true)]
    [InlineData("load i64", "store i64 %a, ptr %q, align 8", "one", false)]
    [InlineData("load i64", "call void @write(ptr %q, i64 %a)", "one", false)]
    [InlineData("load i64", "%o = atomicrmw xchg ptr %q, i64 %a seq_cst, align 8", "one", false)]
    [InlineData("load volatile i64", "", "one", false)]
    [InlineData("load atomic i64", "", "one", false)]
    [InlineData("load i64", "", "far", false)]
    public void ALoadGoesOverNothingThatWrites(string load, string between, string first, bool isMoved)
    {
        // The two pointers are the same: what is loaded is what was there before it is written. The far way writes too.
        // (A volatile load that says it is aligned is a call of the runtime, which looks whether it is)
        using var program = Build($$"""
            define i64 @run(ptr %p, ptr %q, i64 %a) {
              %v = {{load}}, ptr %p {{(load.Contains("atomic", StringComparison.Ordinal) ? "seq_cst" : "")}}, align {{(load.Contains("volatile", StringComparison.Ordinal) ? 1 : 8)}}
              {{between}}
              %c = icmp slt i64 %a, 10
              br i1 %c, label %{{first}}, label %end
            far:
              store i64 1234, ptr %q, align 8
              br label %one
            one:
              %x = add i64 %v, 1
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %x, %one ]
              ret i64 %r
            }
            define void @write(ptr %q, i64 %a) noinline {
              store i64 %a, ptr %q, align 8
              ret void
            }
            """);
        if (!load.Contains("atomic", StringComparison.Ordinal))
        {
            Assert.Equal(isMoved, IsBehindAJump(program, "run", OpCodes.Ldind_I8));
        }

        foreach (long a in (long[])[4, 40])
        {
            long at = 700;
            Assert.Equal(a < 10 ? 701 : a, program.Call<long>("run", (nint)(&at), (nint)(&at), a));
        }
    }

    [Fact]
    public void AMemoryOfTheProgramsOwnKeepsItsValuesWhereTheyWere()
    {
        using var program = Build("""
            define i64 @run(i64 %a, i64 %b) {
              %c = icmp slt i64 %a, %b
              %v = mul i64 %a, %b
              %u = xor i64 %v, %a
              br i1 %c, label %one, label %end
            one:
              %x = add i64 %v, %u
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %x, %one ]
              ret i64 %r
            }
            """, AddressModel.Isolated);
        Assert.False(IsBehindAJump(program, "run", OpCodes.Mul));
        Assert.Equal(6 + (6 ^ 2), program.Call<long>("run", 2L, 3L));
    }
}
