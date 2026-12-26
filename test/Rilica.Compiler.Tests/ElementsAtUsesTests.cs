using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A load and a store of one element of a table have an address each (<c>ElementsAtUses</c>), and the index is computed in 64
/// bits: that the code has them so, which addresses stay one value, and that the element is the one that the IR says.
/// </summary>
public unsafe class ElementsAtUsesTests
{
    private const string Target = "target datalayout = \"e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128\"\ntarget triple = \"aarch64-unknown-linux-musl\"\n";

    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + functions), "elements.ll")], new CompiledProgram.Options
        {
            Link = options => options.AddressModel = model,
        });

    /// <summary>A function that adds to an element of the table in its first argument, by an index computed of the second.</summary>
    private static string Adding(string index, string type) => $$"""
        define void @add(ptr %table, i32 %x, i64 %y) {
          {{index.Replace("; ", "\n  ")}}
          %element = getelementptr inbounds {{type}}, ptr %table, i64 %i
          %before = load {{type}}, ptr %element, align 1
          %after = add {{type}} %before, 3
          store {{type}} %after, ptr %element, align 1
          ret void
        }
        """;

    public static TheoryData<string, Func<uint, long, long>> Indices => new()
    {
        { "%n = lshr i32 %x, 24; %i = zext i32 %n to i64", static (x, _) => x >> 24 },
        { "%a = lshr i32 %x, 16; %n = and i32 %a, 255; %i = zext i32 %n to i64", static (x, _) => (x >> 16) & 255 },
        { "%a = lshr i32 %x, 8; %b = and i32 %a, 255; %n = or i32 %b, 256; %i = zext i32 %n to i64", static (x, _) => ((x >> 8) & 255) | 256 },
        { "%a = lshr i32 %x, 8; %b = or i32 %a, 256; %n = and i32 %b, 511; %i = zext i32 %n to i64", static (x, _) => ((x >> 8) | 256) & 511 },
        { "%a = lshr i32 %x, 3; %n = and i32 %a, 255; %i = zext i32 %n to i64", static (x, _) => (x >> 3) & 255 },
        { "%a = lshr i32 %x, 2; %n = and i32 %a, 127; %i = zext i32 %n to i64", static (x, _) => (x >> 2) & 127 },
        { "%a = lshr i32 %x, 1; %n = and i32 %a, 85; %i = zext i32 %n to i64", static (x, _) => (x >> 1) & 85 },
        { "%a = lshr i32 %x, 10; %b = and i32 %a, 1023; %n = lshr i32 %b, 2; %i = zext i32 %n to i64", static (x, _) => ((x >> 10) & 1023) >> 2 },
        { "%n = and i32 %x, 255; %i = zext i32 %n to i64", static (x, _) => x & 255 },
        { "%a = and i32 %x, 255; %b = shl i32 %a, 1; %n = or i32 %b, 1; %i = zext i32 %n to i64", static (x, _) => ((x & 255) << 1) | 1 },
        { "%a = lshr i32 %x, 23; %n = sub i32 %a, 256; %i = sext i32 %n to i64", static (x, _) => (long)(x >> 23) - 256 },
        { "%i = and i64 %y, 511", static (_, y) => y & 511 },
        { "%a = trunc i64 %y to i32; %n = lshr i32 %a, 23; %i = zext i32 %n to i64", static (_, y) => (uint)y >> 23 },
        { "%a = trunc i64 %y to i32; %b = mul i32 %a, %x; %c = lshr i32 %b, 20; %n = and i32 %c, 511; %i = zext i32 %n to i64", static (x, y) => (unchecked((uint)y * x) >> 20) & 511 },
    };

    [Theory]
    [MemberData(nameof(Indices))]
    public void ALoadAndAStoreHaveTheAddressOfTheElement(string index, Func<uint, long, long> expected)
    {
        foreach (int bytes in (int[])[1, 2, 4, 8])
        {
            using var program = Build(Adding(index, $"i{8 * bytes}"));
            Assert.Equal(2, MethodCode.Of(program, "add").CountOf(OpCodes.Ldarg_0));
            byte[] table = new byte[8 * 1024];
            uint x = 0x9E3779B9;
            fixed (byte* start = table)
            {
                for (int turn = 0; turn < 200; turn++)
                {
                    x = unchecked((x * 0x01000193) + 0x9E3779B9);
                    long y = unchecked((long)(x * 0xD6E8FEB86659FD93));
                    table.AsSpan().Clear();
                    program.Call("add", (nint)(start + 4096), unchecked((int)x), y);
                    Assert.Equal(4096 + (expected(x, y) * bytes), table.AsSpan().IndexOfAnyExcept((byte)0));
                    Assert.Equal(3, table.Sum(static each => each));
                }
            }
        }
    }

    [Theory]
    [InlineData("an address that is given away", """
        %e = getelementptr inbounds i32, ptr %t, i64 %i
          %a = load i32, ptr %e, align 4
          store i32 7, ptr %e, align 4
          store ptr %e, ptr %q, align 8
        """)]
    [InlineData("a field behind the element", """
        %e = getelementptr inbounds { i32, i32 }, ptr %t, i64 %i
          %a = load i32, ptr %e, align 4
          %f = getelementptr inbounds i8, ptr %e, i64 4
          store i32 7, ptr %f, align 4
        """)]
    [InlineData("a part of an element of another size", """
        %e = getelementptr inbounds i64, ptr %t, i64 %i
          %a = load i32, ptr %e, align 4
          store i32 7, ptr %e, align 4
        """)]
    [InlineData("a size that no address has", """
        %e = getelementptr inbounds [3 x i32], ptr %t, i64 %i
          %a = load i32, ptr %e, align 4
          store i32 7, ptr %e, align 4
        """)]
    [InlineData("a volatile element", """
        %e = getelementptr inbounds i32, ptr %t, i64 %i
          %a = load volatile i32, ptr %e, align 4
          store volatile i32 7, ptr %e, align 4
        """)]
    [InlineData("a store in another block", """
        %e = getelementptr inbounds i32, ptr %t, i64 %i
          %a = load i32, ptr %e, align 4
          %is = icmp eq i32 %a, 7
          br i1 %is, label %end, label %more
        more:
          store i32 7, ptr %e, align 4
          br label %end
        end:
        """)]
    public void AnAddressThatIsNeededOtherwiseIsOneValue(string what, string code)
    {
        using var program = Build($$"""
            define void @f(ptr %t, i64 %i, ptr %q) {
              {{code}}
              ret void
            }
            """);
        Assert.True(MethodCode.Of(program, "f").CountOf(OpCodes.Ldarg_0) == 1, what);
        long* table = stackalloc long[16];
        new Span<long>(table, 16).Clear();
        long other;
        program.Call("f", (nint)table, 3L, (nint)(&other));
        int[] expected = what switch
        {
            "a field behind the element" => [7],
            "a part of an element of another size" => [6],
            "a size that no address has" => [9],
            _ => [3],
        };
        for (int i = 0; i < 32; i++)
        {
            Assert.Equal(i == expected[0] ? 7 : 0, ((int*)table)[i]);
        }
    }

    [Fact]
    public void APointerThatIsComputedForTheAccessIsNotComputedTwice()
    {
        // The start of a table in a structure, and a table of the program itself
        using var program = Build("""
            @count = internal global [8 x i32] zeroinitializer, align 4
            define void @field(ptr %state, i64 %i) {
              %table = getelementptr inbounds i8, ptr %state, i64 1032
              %e = getelementptr inbounds i32, ptr %table, i64 %i
              %a = load i32, ptr %e, align 4
              %b = add i32 %a, 1
              store i32 %b, ptr %e, align 4
              ret void
            }
            define i32 @variable(i64 %i) {
              %e = getelementptr inbounds i32, ptr @count, i64 %i
              %a = load i32, ptr %e, align 4
              %b = add i32 %a, 1
              store i32 %b, ptr %e, align 4
              ret i32 %b
            }
            """);
        Assert.Equal(1, MethodCode.Of(program, "field").CountOf(OpCodes.Ldarg_0));
        Assert.Equal(1, MethodCode.Of(program, "variable").CountOf(OpCodes.Ldarg_0));
        int* state = stackalloc int[270];
        new Span<int>(state, 270).Clear();
        program.Call("field", (nint)state, 5L);
        Assert.Equal(1, state[258 + 5]);
        Assert.Equal((1, 2, 1), (program.Call<int>("variable", 5L), program.Call<int>("variable", 5L), program.Call<int>("variable", 6L)));
    }

    [Fact]
    public void AnIndexThatSomethingElseNeedsIsComputedOnce()
    {
        using var program = Build("""
            define i32 @f(ptr %t, i32 %x) {
              %a = lshr i32 %x, 16
              %n = and i32 %a, 7
              %i = zext i32 %n to i64
              %e = getelementptr inbounds i32, ptr %t, i64 %i
              %b = load i32, ptr %e, align 4
              %c = add i32 %b, 1
              store i32 %c, ptr %e, align 4
              %r = mul i32 %n, 1000
              ret i32 %r
            }
            """);
        var code = MethodCode.Of(program, "f");
        Assert.Equal((2, 1), (code.CountOf(OpCodes.Ldarg_0), code.CountOf(OpCodes.Shr_Un)));
        int* table = stackalloc int[8];
        new Span<int>(table, 8).Clear();
        Assert.Equal(5000, program.Call<int>("f", (nint)table, 0x7FFD_1234));
        Assert.Equal([0, 0, 0, 0, 0, 1, 0, 0], new Span<int>(table, 8).ToArray());
    }

    [Fact]
    public void WithAMemoryOfItsOwnTheAccessesShareTheAddress()
    {
        using var program = Build(Adding("%n = lshr i32 %x, 24; %i = zext i32 %n to i64", "i32"), AddressModel.Isolated);
        Assert.Equal(1, MethodCode.Of(program, "add").CountOf(OpCodes.Ldarg_0));
    }
}
