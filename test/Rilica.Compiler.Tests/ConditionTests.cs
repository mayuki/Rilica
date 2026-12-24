using System.Reflection.Emit;
using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A branch on a condition that is two conditions (both of them, or either) is a jump for each: the second is not
/// computed where the first has decided, and no truth value is made of the two to be tested again. (What such code
/// computes is checked by the conformance program <c>conditions.c</c>.)
/// </summary>
public class ConditionTests
{
    private const string Header =
        """
        target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm64-unknown-unknown"

        declare i32 @told(i32)

        """;

    /// <summary>A function of two numbers that branches on <c>a &gt; 3</c> and <c>b &lt; 7</c>, put together as given.</summary>
    private static string Branch(string name, string condition) =>
        $$"""
        define i32 @{{name}}(i32 %a, i32 %b) {
        entry:
          %x = icmp sgt i32 %a, 3
          %y = icmp slt i32 %b, 7
          {{condition}}
          br i1 %c, label %yes, label %no
        yes:
          ret i32 1
        no:
          ret i32 0
        }

        """;

    private static readonly string s_functions =
        Branch("both", "%c = and i1 %x, %y") +
        Branch("either", "%c = or i1 %x, %y") +
        Branch("both_lazily", "%c = select i1 %x, i1 %y, i1 false") +
        Branch("either_lazily", "%c = select i1 %x, i1 true, i1 %y") +
        Branch("not_both", "%n = and i1 %x, %y\n  %c = xor i1 %n, true") +
        Branch("neither", "%n = or i1 %x, %y\n  %c = xor i1 %n, true") +
        """
        ; Three conditions: (a > 3 and b < 7) or c != 0
        define i32 @nested(i32 %a, i32 %b, i32 %c) {
        entry:
          %x = icmp sgt i32 %a, 3
          %y = icmp slt i32 %b, 7
          %z = icmp ne i32 %c, 0
          %xy = and i1 %x, %y
          %any = or i1 %xy, %z
          br i1 %any, label %yes, label %no
        yes:
          ret i32 1
        no:
          ret i32 0
        }

        ; The targets take values by the way they are reached
        define i32 @chosen(i32 %a, i32 %b) {
        entry:
          %x = icmp sgt i32 %a, 3
          %y = icmp slt i32 %b, 7
          %c = and i1 %x, %y
          br i1 %c, label %yes, label %join
        yes:
          br label %join
        join:
          %r = phi i32 [ 10, %entry ], [ 20, %yes ]
          ret i32 %r
        }

        ; The second condition is of what is read through a pointer, which is read only where the first holds
        define i64 @guarded(ptr %p, i64 %c) {
        entry:
          %x = icmp ne i64 %c, 0
          %a = load i64, ptr %p
          %y = icmp ne i64 %a, 0
          %both = select i1 %x, i1 %y, i1 false
          br i1 %both, label %yes, label %no
        yes:
          %q = getelementptr i8, ptr %p, i32 8
          %b = load i64, ptr %q
          ret i64 %b
        no:
          %r = getelementptr i8, ptr %p, i32 16
          %d = load i64, ptr %r
          %s = getelementptr i8, ptr %p, i32 24
          %e = load i64, ptr %s
          %t = add i64 %d, %e
          ret i64 %t
        }

        ; A condition that is used again is a value, and so is one whose second half does something
        define i32 @kept(i32 %a, i32 %b) {
        entry:
          %x = icmp sgt i32 %a, 3
          %y = icmp slt i32 %b, 7
          %c = and i1 %x, %y
          br i1 %c, label %yes, label %no
        yes:
          %w = zext i1 %c to i32
          ret i32 %w
        no:
          ret i32 0
        }

        define i32 @telling(i32 %a, i32 %b) {
        entry:
          %x = icmp sgt i32 %a, 3
          %t = call i32 @told(i32 %b)
          %y = icmp slt i32 %t, 7
          %c = and i1 %x, %y
          br i1 %c, label %yes, label %no
        yes:
          ret i32 1
        no:
          ret i32 0
        }
        """;

    private static CompiledProgram Build(long maxMemory = 0)
    {
        var module = ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + s_functions), "conditions.ll");
        return CompiledProgram.Build([module], new CompiledProgram.Options
        {
            Link = options => options.MaxMemory = maxMemory > 0 ? maxMemory : options.MaxMemory,
            Compile = options => options.ImportBindings["env"] =
                new ImportBinding(typeof(ConditionHost).Assembly.GetName().Name!, typeof(ConditionHost).FullName!),
        });
    }

    private static int Jumps(OpCode[] code) =>
        code.Count(static op => op.FlowControl == FlowControl.Cond_Branch);

    public static TheoryData<string, bool[]> Conditions() => new()
    {
        // By (a > 3, b < 7): neither, the second alone, the first alone, both
        { "both", [false, false, false, true] },
        { "either", [false, true, true, true] },
        { "both_lazily", [false, false, false, true] },
        { "either_lazily", [false, true, true, true] },
        { "not_both", [true, true, true, false] },
        { "neither", [true, false, false, false] },
    };

    [Theory]
    [MemberData(nameof(Conditions))]
    public void ABranchOnTwoConditionsIsAJumpForEach(string function, bool[] expected)
    {
        using var program = Build();
        var code = MethodCode.Of(program, function);
        Assert.Equal(2, Jumps(code));
        Assert.Equal(0, code.CountOf(OpCodes.And) + code.CountOf(OpCodes.Or) + code.CountOf(OpCodes.Xor));

        (int A, int B)[] inputs = [(3, 7), (3, 6), (4, 7), (4, 6)];
        for (int i = 0; i < inputs.Length; i++)
        {
            Assert.Equal(expected[i] ? 1 : 0, program.Call<int>(function, inputs[i].A, inputs[i].B));
        }
    }

    [Fact]
    public void ConditionsOfConditionsAreJumpsAllTheWayDown()
    {
        using var program = Build();
        var code = MethodCode.Of(program, "nested");
        Assert.Equal(3, Jumps(code));
        Assert.Equal(0, code.CountOf(OpCodes.And) + code.CountOf(OpCodes.Or));
        foreach (int a in (int[])[3, 4])
        {
            foreach (int b in (int[])[6, 7])
            {
                foreach (int c in (int[])[0, 5])
                {
                    Assert.Equal((a > 3 && b < 7) || c != 0 ? 1 : 0, program.Call<int>("nested", a, b, c));
                }
            }
        }
    }

    [Fact]
    public void TheTargetsOfSuchABranchTakeTheirValuesByTheWay()
    {
        using var program = Build();
        Assert.Equal(0, MethodCode.Of(program, "chosen").CountOf(OpCodes.And));
        Assert.Equal(10, program.Call<int>("chosen", 3, 6));
        Assert.Equal(10, program.Call<int>("chosen", 4, 7));
        Assert.Equal(20, program.Call<int>("chosen", 4, 6));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L << 32)]
    public void WhatTheSecondConditionReadsIsReadOnlyWhereTheFirstHolds(long maxMemory)
    {
        using var program = Build(maxMemory);
        var code = MethodCode.Of(program, "guarded");

        // The first condition's jump comes before anything is read
        int jump = Array.FindIndex(code, static op => op.FlowControl == FlowControl.Cond_Branch);
        int read = Array.IndexOf(code, OpCodes.Ldind_I8);
        Assert.True(jump >= 0 && jump < read);

        // What is read there is on one way only: the block that the other way leads to has kept nothing of the
        // pointer, and reads through it all the same
        const long address = 0x40000;
        long[] values = [5, 60, 700, 8000];
        for (int i = 0; i < values.Length; i++)
        {
            program.Memory.WriteInt64(address + (8 * i), values[i]);
        }

        Assert.Equal(8700L, program.Call<long>("guarded", address, 0L));
        Assert.Equal(60L, program.Call<long>("guarded", address, 1L));
        program.Memory.WriteInt64(address, 0);
        Assert.Equal(8700L, program.Call<long>("guarded", address, 1L));
    }

    [Fact]
    public void AConditionThatIsUsedAgainIsAValue()
    {
        using var program = Build();
        var code = MethodCode.Of(program, "kept");
        Assert.Equal(1, code.CountOf(OpCodes.And));
        Assert.Equal(1, Jumps(code));
        Assert.Equal(1, program.Call<int>("kept", 4, 6));
        Assert.Equal(0, program.Call<int>("kept", 4, 7));
    }

    [Fact]
    public void ASecondConditionThatDoesSomethingIsComputedWhateverTheFirstIs()
    {
        using var program = Build();
        ConditionHost.Told.Clear();
        Assert.Equal(0, program.Call<int>("telling", 3, 6));
        Assert.Equal(1, program.Call<int>("telling", 4, 6));
        Assert.Equal(0, program.Call<int>("telling", 4, 7));
        Assert.Equal([6, 6, 7], ConditionHost.Told);
    }
}

/// <summary>What the functions of <see cref="ConditionTests"/> call: it says what it was called with.</summary>
public static class ConditionHost
{
    [ThreadStatic]
    private static List<int>? t_told;

    internal static List<int> Told => t_told ??= [];

    public static int told(int value)
    {
        Told.Add(value);
        return value;
    }
}
