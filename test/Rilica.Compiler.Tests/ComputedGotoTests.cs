using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The address of a block and the jump to one (<c>&amp;&amp;label</c> and <c>goto *</c>), by which interpreters go from one
/// instruction to the next: however many blocks there are, it is one jump by a table. What such programs compute is in the
/// conformance programs <c>control.c</c> and <c>jumps.c</c>.
/// </summary>
public class ComputedGotoTests
{
    private static CompiledProgram Build(string functions, AddressModel model) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            """ + functions), "goto.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>
    /// A function that jumps to the block of a table, each of which gives a number, with blocks between them that no table has.
    /// The table is a variable that the program may change (<c>global</c>), or a <c>constant</c>.
    /// </summary>
    private static string Table(int count, string kind)
    {
        string addresses = string.Join(", ", Enumerable.Range(0, count).Select(static i => $"ptr blockaddress(@run, %b{i})"));
        var code = new StringBuilder($$"""
            @table = {{kind}} [{{count}} x ptr] [{{addresses}}]
            define i32 @run(i64 %i, i1 %c) {
              %at = getelementptr ptr, ptr @table, i64 %i
              %to = load ptr, ptr %at
              indirectbr ptr %to, [{{string.Join(", ", Enumerable.Range(0, count).Reverse().Select(static i => $"label %b{i}"))}}]

            """);
        for (int i = 0; i < count; i++)
        {
            code.AppendLine($"b{i}:\n  br i1 %c, label %t{i}, label %f{i}\nt{i}:\n  ret i32 {i * 3}\nf{i}:\n  ret i32 {-i - 1}");
        }

        return code.Append("}\n").ToString();
    }

    [Theory]
    [InlineData(AddressModel.Host, 1)]
    [InlineData(AddressModel.Host, 3)]
    [InlineData(AddressModel.Host, 90)]
    [InlineData(AddressModel.Isolated, 90)]
    public void ABlockOfManyIsFoundByOneJump(AddressModel model, int count)
    {
        using var program = Build(Table(count, "global"), model);
        for (long i = 0; i < count; i++)
        {
            Assert.Equal(((int)i * 3, (int)-i - 1), (program.Call<int>("run", i, 1), program.Call<int>("run", i, 0)));
        }

        // One jump by a table, and each block's own; the table has a place for each block and for no block, whose address is null
        var code = MethodCode.Of(program, "run");
        Assert.Single(code, static op => op == OpCodes.Switch);
        Assert.Equal(count, code.Count(static op => op.FlowControl == FlowControl.Cond_Branch) - 1);
        Assert.Equal(count + 1, PlacesOfSwitch(program));
    }

    /// <summary>The places of the only jump by a table that a function has.</summary>
    private static int PlacesOfSwitch(CompiledProgram program)
    {
        byte[] bytes = program.Type("F0").GetMethod("run")!.GetMethodBody()!.GetILAsByteArray()!;
        return BitConverter.ToInt32(bytes, Array.IndexOf(bytes, (byte)OpCodes.Switch.Value) + 1);
    }

    private static bool ReadsMemory(OpCode op) => op.Name!.StartsWith("ldind", StringComparison.Ordinal);

    /// <summary>Of a table that is constant the jump is by the index, and nothing is loaded.</summary>
    [Theory]
    [InlineData(AddressModel.Host, 1)]
    [InlineData(AddressModel.Host, 3)]
    [InlineData(AddressModel.Host, 90)]
    [InlineData(AddressModel.Isolated, 90)]
    public void ATableThatIsConstantIsNotRead(AddressModel model, int count)
    {
        using var program = Build(Table(count, "constant"), model);
        for (long i = 0; i < count; i++)
        {
            Assert.Equal(((int)i * 3, (int)-i - 1), (program.Call<int>("run", i, 1), program.Call<int>("run", i, 0)));
        }

        var code = MethodCode.Of(program, "run");
        Assert.DoesNotContain(code, ReadsMemory);
        if (count > 3)
        {
            Assert.Single(code, static op => op == OpCodes.Switch);
            Assert.Equal(count, PlacesOfSwitch(program));
        }

        // (undefined in C)
        Assert.All([count, count + 6, -1L], index => Assert.Throws<TrapException>(() => program.Call<int>("run", index, 1)));
    }

    /// <summary>The index may be narrower than an address, with a sign or without, and may count from the middle of the table.</summary>
    [Theory]
    [InlineData("i8", "%w = zext i8 %i to i64", "ptr, ptr @table, i64 %w", 0)]
    [InlineData("i8", "%w = sext i8 %i to i64", "ptr, ptr @table, i64 %w", 0)]
    [InlineData("i32", "%w = sext i32 %i to i64", "ptr, ptr @table, i64 %w", 0)]
    [InlineData("i32", "", "ptr, ptr @table, i32 %i", 0)]
    [InlineData("i16", "", "[6 x ptr], ptr @table, i64 0, i16 %i", 0)]
    [InlineData("i64", "", "[2 x ptr], ptr @table, i64 1, i64 %i", 2)]
    [InlineData("i8", "%w = sext i8 %i to i64", "[2 x ptr], ptr @table, i64 2, i64 %w", 4)]
    public void TheIndexOfATableIsOfAnyWidth(string type, string widened, string address, int first)
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            // (the blocks are named twice over: a few places would be comparisons)
            const string Six = "ptr blockaddress(@run, %a), ptr blockaddress(@run, %b), ptr blockaddress(@run, %c), " +
                "ptr blockaddress(@run, %a), ptr blockaddress(@run, %d), ptr blockaddress(@run, %b)";
            using var program = Build($$"""
                @table = internal constant [12 x ptr] [{{Six}}, {{Six}}]
                define i32 @run({{type}} %i) {
                entry:
                  {{widened}}
                  %at = getelementptr {{address}}
                  %to = load ptr, ptr %at
                  indirectbr ptr %to, [label %a, label %b, label %c, label %d]
                a:
                  %x = phi i32 [ 10, %entry ]
                  ret i32 %x
                b:
                  ret i32 20
                c:
                  ret i32 30
                d:
                  ret i32 40
                }
                """, model);
            int[] expected = [10, 20, 30, 10, 40, 20, 10, 20, 30, 10, 40, 20];
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i], type == "i64" ? program.Call<int>("run", (long)(i - first)) : program.Call<int>("run", i - first));
            }

            Assert.DoesNotContain(MethodCode.Of(program, "run"), ReadsMemory);
            Assert.Equal(12, PlacesOfSwitch(program));
        }
    }

    /// <summary>
    /// What is loaded may be of use to others too; an element may be no address of a block that the jump names; and a program
    /// may have several jumps by one table, as an interpreter has where each instruction goes to the next by itself.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void SeveralJumpsGoByOneTable(AddressModel model)
    {
        // (the blocks are named three times over: a few places would be comparisons)
        const string Six = "ptr blockaddress(@run, %inc), ptr null, ptr blockaddress(@run, %double), " +
            "ptr blockaddress(@run, %end), ptr blockaddress(@run, %inc), ptr blockaddress(@run, %other)";
        using var program = Build($$"""
            @table = internal constant [18 x ptr] [{{Six}}, {{Six}}, {{Six}}]
            define i64 @run(i64 %code) {
            entry:
              %i0 = and i64 %code, 31
              %at0 = getelementptr ptr, ptr @table, i64 %i0
              %to0 = load ptr, ptr %at0
              %seen = ptrtoint ptr %to0 to i64
              indirectbr ptr %to0, [label %inc, label %double, label %end]
            inc:
              %x1 = phi i64 [ 1, %entry ], [ %y1, %inc ], [ %y2, %double ]
              %c1 = phi i64 [ %code, %entry ], [ %d1, %inc ], [ %d2, %double ]
              %y1 = add i64 %x1, 1
              %d1 = lshr i64 %c1, 5
              %i1 = and i64 %d1, 31
              %at1 = getelementptr ptr, ptr @table, i64 %i1
              %to1 = load ptr, ptr %at1
              indirectbr ptr %to1, [label %inc, label %double, label %end]
            double:
              %x2 = phi i64 [ 1, %entry ], [ %y1, %inc ], [ %y2, %double ]
              %c2 = phi i64 [ %code, %entry ], [ %d1, %inc ], [ %d2, %double ]
              %y2 = mul i64 %x2, 2
              %d2 = lshr i64 %c2, 5
              %i2 = and i64 %d2, 31
              %at2 = getelementptr ptr, ptr @table, i64 %i2
              %to2 = load ptr, ptr %at2
              indirectbr ptr %to2, [label %inc, label %double, label %end]
            end:
              %x3 = phi i64 [ 1, %entry ], [ %y1, %inc ], [ %y2, %double ]
              %same = icmp eq i64 %seen, ptrtoint (ptr blockaddress(@run, %double) to i64)
              %less = sub i64 0, %x3
              %result = select i1 %same, i64 %less, i64 %x3
              ret i64 %result
            other:
              ret i64 0
            }
            """, model);

        // The codes are 0 and 4 for the first block, 2 for the second and 3 for the last, or 6 or 12 more, five bits for each
        Assert.Equal(5, program.Call<long>("run", 0L | (2 << 5) | (16 << 10) | (3 << 15)));
        Assert.Equal(-6, program.Call<long>("run", 2L | (6 << 5) | (14 << 10) | (9 << 15)));
        Assert.Equal(3, MethodCode.Of(program, "run").Count(static op => op == OpCodes.Switch));
        Assert.Single(MethodCode.Of(program, "run"), ReadsMemory);
    }

    /// <summary>A table of how far each block is from the first (<c>&amp;&amp;b - &amp;&amp;a</c>), which needs no pointers in the program's data.</summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void ABlockIsFoundByHowFarItIsFromAnother(AddressModel model)
    {
        using var program = Build("""
            @table = constant [3 x i32] [i32 0,
              i32 trunc (i64 sub (i64 ptrtoint (ptr blockaddress(@run, %b) to i64), i64 ptrtoint (ptr blockaddress(@run, %a) to i64)) to i32),
              i32 trunc (i64 sub (i64 ptrtoint (ptr blockaddress(@run, %c) to i64), i64 ptrtoint (ptr blockaddress(@run, %a) to i64)) to i32)]
            define i32 @run(i64 %i) {
              %at = getelementptr i32, ptr @table, i64 %i
              %far = load i32, ptr %at
              %wide = sext i32 %far to i64
              %to = getelementptr i8, ptr blockaddress(@run, %a), i64 %wide
              indirectbr ptr %to, [label %c, label %a, label %b]
            a:
              ret i32 10
            b:
              ret i32 20
            c:
              ret i32 30
            }
            """, model);
        Assert.Equal((10, 20, 30), (program.Call<int>("run", 0L), program.Call<int>("run", 1L), program.Call<int>("run", 2L)));
    }

    /// <summary>A block that is named by the jump and whose address nothing takes cannot be meant, and phis have what the jump's block gives them.</summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void OnlyBlocksWithAnAddressAreJumpedTo(AddressModel model)
    {
        using var program = Build("""
            define i32 @run(i1 %c, i32 %n) {
            entry:
              %to = select i1 %c, ptr blockaddress(@run, %a), ptr blockaddress(@run, %b)
              indirectbr ptr %to, [label %other, label %a, label %b, label %a]
            other:
              ret i32 -1
            a:
              %x = phi i32 [ %n, %entry ], [ %n, %entry ]
              ret i32 %x
            b:
              %y = phi i32 [ 7, %entry ]
              ret i32 %y
            }
            define i32 @none(ptr %to) {
              indirectbr ptr %to, [label %other]
            other:
              ret i32 1
            }
            """, model);
        Assert.Equal((5, 7), (program.Call<int>("run", 1, 5), program.Call<int>("run", 0, 5)));
        Assert.DoesNotContain(MethodCode.Of(program, "none"), static op => op == OpCodes.Switch);
    }
}
