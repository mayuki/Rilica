using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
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

    /// <summary>A function that jumps to the block of a table, each of which gives a number, with blocks between them that no table has.</summary>
    private static string Table(int count)
    {
        string addresses = string.Join(", ", Enumerable.Range(0, count).Select(static i => $"ptr blockaddress(@run, %b{i})"));
        var code = new StringBuilder($$"""
            @table = constant [{{count}} x ptr] [{{addresses}}]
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
        using var program = Build(Table(count), model);
        for (long i = 0; i < count; i++)
        {
            Assert.Equal(((int)i * 3, (int)-i - 1), (program.Call<int>("run", i, 1), program.Call<int>("run", i, 0)));
        }

        // One jump by a table, and each block's own; the table has a place for each block and for no block, whose address is null
        var code = MethodCode.Of(program, "run");
        Assert.Single(code, static op => op == OpCodes.Switch);
        Assert.Equal(count, code.Count(static op => op.FlowControl == FlowControl.Cond_Branch) - 1);
        byte[] bytes = program.Type("F0").GetMethod("run")!.GetMethodBody()!.GetILAsByteArray()!;
        Assert.Equal(count + 1, BitConverter.ToInt32(bytes, Array.IndexOf(bytes, (byte)OpCodes.Switch.Value) + 1));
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
