using System.Reflection.Emit;
using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// What is taken out of the way from one instruction of an interpreter to the next (<c>WaysToSwitches</c>, <c>PhisApart</c>,
/// <c>ValuesKnownOnWays</c>), in the form that clang gives such a loop: one block with the jump, and one that leads back to it.
/// </summary>
public class InterpreterLoopTests
{
    private const string Target = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>
    /// An interpreter of three instructions, <c>x += operand</c>, <c>x *= operand</c> and the end, which looks after each whether it is
    /// watched: then <c>watch</c> is told where it is, and says whether to go on so.
    /// </summary>
    private const string Interpreter = """
        @table = internal constant [3 x ptr] [ptr blockaddress(@run, %add), ptr blockaddress(@run, %mul), ptr blockaddress(@run, %end)]
        define i64 @run(ptr %code, i32 %watched, ptr %seen) {
        entry:
          %first = getelementptr i8, ptr %code, i64 4
          br label %start
        start:
          %pc = phi ptr [ %code, %entry ], [ %next, %latch ]
          %next = phi ptr [ %first, %entry ], [ %after, %latch ]
          %x = phi i64 [ 1, %entry ], [ %made, %latch ]
          %trap = phi i32 [ %watched, %entry ], [ %still, %latch ]
          %this = load i32, ptr %pc
          %op = and i32 %this, 3
          %index = zext i32 %op to i64
          %at = getelementptr ptr, ptr @table, i64 %index
          %to = load ptr, ptr %at
          indirectbr ptr %to, [label %add, label %mul, label %end]
        add:
          %by1 = lshr i32 %this, 8
          %wide1 = zext i32 %by1 to i64
          %sum = add i64 %x, %wide1
          %calm1 = icmp eq i32 %trap, 0
          br i1 %calm1, label %join1, label %told1
        told1:
          %w1 = call i32 @watch(ptr %next, ptr %seen)
          br label %join1
        join1:
          %t1 = phi i32 [ 0, %add ], [ %w1, %told1 ]
          %n1 = getelementptr i8, ptr %next, i64 4
          br label %latch
        mul:
          %by2 = lshr i32 %this, 8
          %wide2 = zext i32 %by2 to i64
          %product = mul i64 %x, %wide2
          %loud2 = icmp ne i32 %trap, 0
          br i1 %loud2, label %told2, label %join2
        told2:
          %w2 = call i32 @watch(ptr %next, ptr %seen)
          br label %join2
        join2:
          %t2 = phi i32 [ %w2, %told2 ], [ 0, %mul ]
          %n2 = getelementptr i8, ptr %next, i64 4
          br label %latch
        latch:
          %after = phi ptr [ %n1, %join1 ], [ %n2, %join2 ]
          %made = phi i64 [ %sum, %join1 ], [ %product, %join2 ]
          %still = phi i32 [ %t1, %join1 ], [ %t2, %join2 ]
          br label %start
        end:
          ret i64 %x
        }
        define i32 @watch(ptr %next, ptr %seen) noinline {
          %count = load i32, ptr %seen
          %more = add i32 %count, 1
          store i32 %more, ptr %seen
          %back = getelementptr i8, ptr %next, i64 -4
          %code = load i32, ptr %back
          %last = getelementptr i8, ptr %seen, i64 4
          store i32 %code, ptr %last
          %on = icmp ult i32 %more, 2
          %result = zext i1 %on to i32
          ret i32 %result
        }
        """;

    private static Module Load(string functions) => ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + functions), "interpreter.ll");

    private static CompiledProgram Build(string functions, AddressModel model) =>
        CompiledProgram.Build([Load(functions)], new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>The function <c>run</c> as it is read, with the names that its text has, a line for each instruction (LLVM drops them).</summary>
    private static Function FunctionOf(string functions)
    {
        var function = Load(functions).Functions.Single(static function => function.Name == "run");
        int block = -1, instruction = 0;
        foreach (string line in functions.Split('\n').SkipWhile(static line => !line.Contains("@run(", StringComparison.Ordinal) || !line.StartsWith("define", StringComparison.Ordinal)).Skip(1).TakeWhile(static line => line != "}"))
        {
            if (line.EndsWith(':'))
            {
                (function.Blocks[++block].Name, instruction) = (line[..^1], 0);
            }
            else
            {
                function.Blocks[block].Instructions[instruction++].Name = line.Contains(" = ", StringComparison.Ordinal) ? line.Trim().Split(' ')[0][1..] : null;
            }
        }

        return function;
    }

    private static BasicBlock BlockOf(Function function, string name) => function.Blocks.Single(block => block.Name == name);

    private static T ValueOf<T>(Function function, string name) where T : Instruction =>
        Assert.IsType<T>(function.Blocks.SelectMany(static block => block.Instructions).Single(instruction => instruction.Name == name), exactMatch: false);

    /// <summary>What a phi is on the way from a block.</summary>
    private static Value From(PhiInst phi, string block) => phi.Operands[Array.FindIndex(phi.IncomingBlocks, from => from.Name == block)];

    [Theory]
    [InlineData(AddressModel.Host, 0)]
    [InlineData(AddressModel.Host, 1)]
    [InlineData(AddressModel.Isolated, 0)]
    [InlineData(AddressModel.Isolated, 1)]
    public unsafe void ItRunsAsWritten(AddressModel model, int watched)
    {
        // ((1 + 5) * 3 + 1000000) * 7, and of the four instructions the first two are watched, if any
        int[] code = [(5 << 8) | 0, (3 << 8) | 1, (1000000 << 8) | 0, (7 << 8) | 1, 2, 0, 0];
        using var program = Build(Interpreter, model);
        fixed (int* here = code)
        {
            long at = (long)here;
            if (model == AddressModel.Isolated)
            {
                at = 1 << 20;
                program.Memory.GetSpan(at, code.Length * sizeof(int)).Clear();
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(code.AsSpan()).CopyTo(program.Memory.GetSpan(at, code.Length * sizeof(int)));
            }

            Assert.Equal(7000126, model == AddressModel.Host ? program.Call<long>("run", (nint)at, watched, (nint)at + 20) : program.Call<long>("run", at, watched, at + 20));
            if (model == AddressModel.Isolated)
            {
                program.Memory.GetSpan(at, code.Length * sizeof(int)).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(code.AsSpan()));
            }
        }

        Assert.Equal(watched == 0 ? (0, 0) : (2, (3 << 8) | 1), (code[5], code[6]));
    }

    [Fact]
    public void EachInstructionLeadsToTheStartByItself()
    {
        var function = FunctionOf(Interpreter);
        BlockTables.Run(function);
        WaysToSwitches.Run(function);

        Assert.DoesNotContain(function.Blocks, static block => block.Name == "latch");
        Assert.Equal(Enumerable.Range(0, function.Blocks.Count), function.Blocks.Select(static block => block.Index));
        var start = BlockOf(function, "start");
        Assert.IsType<SwitchInst>(start.Terminator);
        Assert.Equal([start, start], new[] { "join1", "join2" }.Select(name => Assert.IsType<BranchInst>(BlockOf(function, name).Terminator).TrueTarget));
        var x = ValueOf<PhiInst>(function, "x");
        Assert.Equal(["entry", "join1", "join2"], x.IncomingBlocks.Select(static block => block.Name));
        Assert.Equal((ValueOf<Instruction>(function, "sum"), ValueOf<Instruction>(function, "product")), (From(x, "join1"), From(x, "join2")));
        Assert.Equal(ValueOf<PhiInst>(function, "next"), From(ValueOf<PhiInst>(function, "pc"), "join2"));
    }

    /// <summary>The block between stays where the start uses its values other than as its own phis', where a way leads to both, and where the start ends without a switch.</summary>
    [Theory]
    [InlineData("""
        define i32 @run(i1 %c) {
        entry:
          br i1 %c, label %one, label %two
        one:
          br label %between
        two:
          br label %between
        between:
          %v = phi i32 [ 1, %one ], [ 2, %two ]
          br label %start
        start:
          switch i32 %v, label %end [ i32 1, label %a ]
        a:
          ret i32 10
        end:
          ret i32 %v
        }
        """)]
    [InlineData("""
        define i32 @run(i1 %c) {
        entry:
          br i1 %c, label %between, label %start
        between:
          %v = phi i32 [ 1, %entry ]
          br label %start
        start:
          %x = phi i32 [ 0, %entry ], [ %v, %between ]
          switch i32 %x, label %end [ i32 1, label %end ]
        end:
          ret i32 %x
        }
        """)]
    [InlineData("""
        define i32 @run(i1 %c) {
        entry:
          br label %start
        start:
          %x = phi i32 [ 0, %entry ], [ %v, %between ]
          %d = icmp eq i32 %x, 1
          br i1 %d, label %end, label %a
        a:
          br label %between
        between:
          %v = phi i32 [ 1, %a ]
          br label %start
        end:
          ret i32 %x
        }
        """)]
    public void ABlockBetweenThatIsNeededStays(string function)
    {
        var read = FunctionOf(function);
        WaysToSwitches.Run(read);
        Assert.Contains(read.Blocks, static block => block.Name == "between");
    }

    /// <summary>Where an instruction is read is 4 less than where the next is, from the beginning and after each.</summary>
    [Fact]
    public void APointerIsComputedFromTheOneItIsAlwaysAsFarFrom()
    {
        var function = FunctionOf(Interpreter);
        BlockTables.Run(function);
        WaysToSwitches.Run(function);
        PhisApart.Run(function);

        Assert.DoesNotContain(BlockOf(function, "start").Instructions, static instruction => instruction.Name == "pc");
        var address = Assert.IsType<GetElementPtrInst>(ValueOf<LoadInst>(function, "this").Operands[0]);
        Assert.Equal((ValueOf<PhiInst>(function, "next"), -4), (address.Operands[0], FunctionCompiler.OffsetOf(address).Constant));
    }

    [Theory]
    // (both steps are the same; the first is not used for an access; one step differs; one way brings them from elsewhere)
    [InlineData("%p1 = getelementptr i8, ptr %p, i64 8", "%q1 = getelementptr i8, ptr %q, i64 8", "ptr %p", "12", true)]
    [InlineData("%p1 = getelementptr i8, ptr %p, i64 8", "%q1 = getelementptr i8, ptr %q, i64 8", "ptr %at", "12", false)]
    [InlineData("%p1 = getelementptr i8, ptr %p, i64 8", "%q1 = getelementptr i8, ptr %q, i64 4", "ptr %p", "12", false)]
    [InlineData("%p1 = getelementptr i8, ptr %p, i64 8", "%q1 = getelementptr i8, ptr %q, i64 8", "ptr %p", "%n", false)]
    [InlineData("%p1 = getelementptr i8, ptr %q, i64 -4", "%q1 = getelementptr i8, ptr %q, i64 8", "ptr %p", "12", true)]
    public void PointersAreApartOnlyIfTheyAreOnEachWay(string first, string second, string read, string between, bool apart)
    {
        string text = $$"""
            define i64 @run(ptr %at, i64 %n) {
            entry:
              %far = getelementptr i8, ptr %at, i64 {{between}}
              br label %loop
            loop:
              %p = phi ptr [ %at, %entry ], [ %p1, %loop ]
              %q = phi ptr [ %far, %entry ], [ %q1, %loop ]
              %sum = phi i64 [ 0, %entry ], [ %sum1, %loop ]
              %i = phi i64 [ 0, %entry ], [ %i1, %loop ]
              %a = load i32, {{read}}
              %b = load i32, ptr %q
              %wa = zext i32 %a to i64
              %wb = zext i32 %b to i64
              %wide = mul i64 %wa, 1000
              %both = add i64 %wide, %wb
              %sum0 = mul i64 %sum, 10
              %sum1 = add i64 %sum0, %both
              {{first}}
              {{second}}
              %i1 = add i64 %i, 1
              %last = getelementptr i8, ptr %q1, i64 0
              %again = icmp ult i64 %i1, 3
              br i1 %again, label %loop, label %end
            end:
              ret i64 %sum1
            }
            """;
        var function = FunctionOf(text);
        PhisApart.Run(function);
        Assert.Equal(apart ? 3 : 4, BlockOf(function, "loop").Instructions.OfType<PhiInst>().Count());

        using var program = Build(text, AddressModel.Host);
        int[] numbers = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        long sum = 0;
        for (int i = 0, p = 0, q = 3; i < 3; i++)
        {
            sum = (sum * 10) + (numbers[read == "ptr %p" ? p : 0] * 1000) + numbers[q];
            (p, q) = (first.Contains("%q", StringComparison.Ordinal) ? q - 1 : p + 2, q + (second.EndsWith('4') ? 1 : 2));
        }

        unsafe
        {
            fixed (int* at = numbers)
            {
                Assert.Equal(sum, program.Call<long>("run", (nint)at, 12L));
            }
        }
    }

    /// <summary>What a branch has found to be 0 is not assigned 0, whichever way it goes there.</summary>
    [Fact]
    public void AValueThatIsKnownStaysWhatItIs()
    {
        var function = FunctionOf(Interpreter);
        ValuesKnownOnWays.Run(function);
        var trap = ValueOf<PhiInst>(function, "trap");
        Assert.Equal((trap, trap), (From(ValueOf<PhiInst>(function, "t1"), "add"), From(ValueOf<PhiInst>(function, "t2"), "mul")));
    }

    [Theory]
    [InlineData("eq", "0", "0", "%t", true)]
    [InlineData("ne", "0", "0", "%t", false)]
    [InlineData("eq", "0", "1", "%t", false)]
    [InlineData("eq", "7", "7", "%t", true)]
    [InlineData("eq", "0", "0", "5", false)]
    [InlineData("ult", "1", "0", "%t", false)]
    public void AValueIsKnownOnTheWayOfOneBranchOnly(string predicate, string compared, string assigned, string carried, bool known)
    {
        // (where what is assigned is not the variable's next value, it is another local's, and assigned in any case)
        string text = $$"""
            define i32 @run(i32 %first) {
            entry:
              br label %loop
            loop:
              %v = phi i32 [ %first, %entry ], [ {{carried}}, %join ]
              %i = phi i32 [ 0, %entry ], [ %i1, %join ]
              %is = icmp {{predicate}} i32 %v, {{compared}}
              br i1 %is, label %join, label %other
            other:
              %less = sub i32 %v, 1
              br label %join
            join:
              %t = phi i32 [ {{assigned}}, %loop ], [ %less, %other ]
              %i1 = add i32 %i, 1
              %again = icmp ult i32 %i1, 3
              br i1 %again, label %loop, label %end
            end:
              ret i32 %t
            }
            """;
        var function = FunctionOf(text);
        ValuesKnownOnWays.Run(function);
        Assert.Equal(known, From(ValueOf<PhiInst>(function, "t"), "loop") is PhiInst { Name: "v" });

        using var program = Build(text, AddressModel.Host);
        foreach (int first in (int[])[0, 1, 2, 7, 9])
        {
            int v = first, t = 0;
            for (int i = 0; i < 3; i++)
            {
                int with = int.Parse(compared);
                t = (predicate switch { "eq" => v == with, "ne" => v != with, _ => (uint)v < (uint)with }) ? int.Parse(assigned) : v - 1;
                v = carried == "%t" ? t : 5;
            }

            Assert.Equal(t, program.Call<int>("run", first));
        }
    }

    /// <summary>An element of 16 bytes by some bits of an instruction: the bits are taken to where the size puts them, and not multiplied.</summary>
    [Theory]
    [InlineData("i32", 16, 0xFF, 16, true)]
    [InlineData("i32", 7, 0xFF, 16, true)]
    [InlineData("i32", 4, 0xFF, 16, true)]
    [InlineData("i32", 20, 0xFFFF, 16, true)]
    [InlineData("i32", 5, 0x7FFFFFF, 32, true)]
    [InlineData("i64", 40, 0xFFFFF, 64, true)]
    [InlineData("i64", 6, -1, 64, true)]
    [InlineData("i32", 3, 0xFF, 16, true)]
    [InlineData("i32", 3, 0x1FF, 16, false)]
    [InlineData("i32", 16, 0xFF, 24, false)]
    [InlineData("i32", 16, 0xFF, 8, false)]
    public void BitsAreAnIndexWithoutAMultiplication(string type, int shift, long mask, int size, bool folded)
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            using var program = Build($$"""
                define i64 @run(i64 %base, {{type}} %code) {
                  %p = inttoptr i64 %base to ptr
                  %shifted = lshr {{type}} %code, {{shift}}
                  %bits = and {{type}} %shifted, {{mask}}
                  {{(type == "i32" ? "%index = zext i32 %bits to i64" : "")}}
                  %at = getelementptr [{{size}} x i8], ptr %p, i64 {{(type == "i32" ? "%index" : "%bits")}}
                  %result = ptrtoint ptr %at to i64
                  ret i64 %result
                }
                """, model);
            foreach (long code in (long[])[0, -1, 0x12345678, unchecked((long)0xFEDCBA9876543210), 0x4000000180000001])
            {
                long expected = 1000 + ((type == "i32" ? (long)((uint)code >> shift) & mask : (long)((ulong)code >> shift) & mask) * size);
                Assert.Equal(expected, type == "i32" ? program.Call<long>("run", 1000L, (int)code) : program.Call<long>("run", 1000L, code));
            }

            Assert.Equal(!folded, MethodCode.Of(program, "run").Contains(OpCodes.Mul));
        }
    }
}
