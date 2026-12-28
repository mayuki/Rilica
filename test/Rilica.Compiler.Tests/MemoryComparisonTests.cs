using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary><c>rilica.memory.compare</c>, by which a C library defines <c>memcmp</c>: a call of the runtime's comparison.</summary>
public class MemoryComparisonTests
{
    [Theory]
    [InlineData(AddressModel.Host, "CompareBlocks")]
    [InlineData(AddressModel.Isolated, "MemoryCompare")]
    public void IsAComparisonOfTheRuntimes(AddressModel model, string method)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"
                @a = internal global [16 x i8] c"0123456789abcdef"
                @b = internal global [16 x i8] c"0123456789abcxef"

                declare i32 @rilica.memory.compare(ptr, ptr, i64)

                define i32 @compare(i64 %n) {
                  %r = call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 %n)
                  ret i32 %r
                }

                ; What is compared is what was there before the store, though the result is used after it
                define i32 @before(i64 %n) {
                  %r = call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 %n)
                  store i8 57, ptr @a, align 1
                  %s = call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 %n)
                  store i8 48, ptr @a, align 1
                  %c = icmp sgt i32 %s, 0
                  %t = select i1 %c, i32 100, i32 0
                  %x = add i32 %t, %r
                  ret i32 %x
                }

                ; No one asks for the result
                define void @nothing(i64 %n) {
                  call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 %n)
                  ret void
                }
                """), "compare.ll")],
            new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });
        Assert.Contains(method, MethodCode.CallsOf(program, "compare"));
        Assert.Equal(0, program.Call<int>("compare", 0L));
        Assert.Equal(0, program.Call<int>("compare", 13L));
        Assert.InRange(program.Call<int>("compare", 14L), int.MinValue, -1);
        Assert.Equal(100, program.Call<int>("before", 5L));
        program.Call("nothing", 5L);
    }

    /// <summary>
    /// Comparisons of a constant number of bytes, by <c>memcmp</c> and by <c>bcmp</c>, which calls it: in place where there are few, for
    /// equality, for which is less, and for the number itself, with bytes at any address and with those of a constant.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void AFewBytesAreComparedInPlace(AddressModel model)
    {
        const int Most = 40, MostForEquality = 32, MostForOrder = 8;
        const string Text = "a name that is long enough for all of these";
        var code = new StringBuilder($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            @x = global [64 x i8] zeroinitializer
            @y = global [64 x i8] zeroinitializer
            @text = private unnamed_addr constant [{{Text.Length}} x i8] c"{{Text}}"

            declare i32 @rilica.memory.compare(ptr, ptr, i64)

            define i32 @memcmp(ptr %a, ptr %b, i64 %n) {
              %r = tail call i32 @rilica.memory.compare(ptr %a, ptr %b, i64 %n)
              ret i32 %r
            }

            define i32 @bcmp(ptr %a, ptr %b, i64 %n) {
              %r = tail call i32 @memcmp(ptr %a, ptr %b, i64 %n)
              ret i32 %r
            }

            define void @put(ptr %to, i64 %i, i8 %byte) {
              %p = getelementptr i8, ptr %to, i64 %i
              store i8 %byte, ptr %p, align 1
              ret void
            }

            define void @put.x(i64 %i, i8 %byte) {
              call void @put(ptr @x, i64 %i, i8 %byte)
              ret void
            }

            define void @put.y(i64 %i, i8 %byte) {
              call void @put(ptr @y, i64 %i, i8 %byte)
              ret void
            }

            """);
        string[] kinds = ["eq", "ne", "slt", "sle", "sgt", "sge"];
        for (int n = 0; n <= Most; n++)
        {
            foreach (string kind in kinds)
            {
                foreach (var (name, other) in ((string, string)[])[(kind, "@y"), (kind + "text", "@text")])
                {
                    code.AppendLine($"define i32 @{name}{n}() {{\n%a = getelementptr i8, ptr @x, i64 1\n%c = call i32 @{(kind is "eq" or "ne" ? "bcmp" : "memcmp")}(ptr %a, ptr {other}, i64 {n})\n%t = icmp {kind} i32 %c, 0\n%r = zext i1 %t to i32\nret i32 %r\n}}");
                }
            }

            code.AppendLine($"define i32 @number{n}() {{\n%a = getelementptr i8, ptr @x, i64 1\n%c = call i32 @memcmp(ptr %a, ptr @y, i64 {n})\nret i32 %c\n}}");
            code.AppendLine($"define i32 @both{n}() {{\n%a = getelementptr i8, ptr @x, i64 1\n%c = call i32 @memcmp(ptr %a, ptr @y, i64 {n})\n%t = icmp eq i32 %c, 0\n%r = select i1 %t, i32 77, i32 %c\nret i32 %r\n}}");
        }

        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(code.ToString()), "few.ll")],
            new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });
        var random = new Random(3);
        for (int n = 0; n <= Most; n++)
        {
            foreach (string name in (string[])["eq", "slt", "number", "both", "eqtext"])
            {
                bool isInPlace = n <= (name.StartsWith("eq", StringComparison.Ordinal) ? MostForEquality : MostForOrder);
                Assert.True(isInPlace != MethodCode.CallsOf(program, name + n).Any(static call => call is "bcmp" or "memcmp" or "CompareBlocks" or "MemoryCompare"), $"{name} of {n} bytes");
            }

            for (int round = 0; round < 12; round++)
            {
                // Equal but for one byte, which is there or behind what is compared, or for that and any after it
                byte[] text = Encoding.ASCII.GetBytes(Text), other = [.. text.AsSpan(0, Most)];
                int at = round == 0 ? Most - 1 : random.Next(Math.Min(Most, n + 2));
                other[at] ^= (byte)random.Next(1, 256);
                if (round % 3 == 0)
                {
                    random.NextBytes(other.AsSpan(at));
                }

                for (int i = 0; i < Most; i++)
                {
                    program.Call("put.x", i + 1L, (int)other[i]);
                    program.Call("put.y", (long)i, (int)text[i]);
                }

                int expected = Math.Sign(other.AsSpan(0, n).SequenceCompareTo(text.AsSpan(0, n)));
                bool[] holds = [expected == 0, expected != 0, expected < 0, expected <= 0, expected > 0, expected >= 0];
                for (int kind = 0; kind < kinds.Length; kind++)
                {
                    Assert.Equal(holds[kind] ? 1 : 0, program.Call<int>(kinds[kind] + n));
                    Assert.Equal(holds[kind] ? 1 : 0, program.Call<int>(kinds[kind] + "text" + n));
                }

                Assert.Equal(expected, Math.Sign(program.Call<int>("number" + n)));
                Assert.Equal(expected == 0 ? 77 : expected, program.Call<int>("both" + n) is var both && both == 77 && expected == 0 ? both : Math.Sign(both));
            }
        }
    }

    /// <summary>
    /// A comparison is of what was there at its place, also where the answer is taken behind a store. One whose answer nothing takes
    /// is nothing, and a variable that is written is not taken for what it is at the start.
    /// </summary>
    [Fact]
    public void TheBytesAreThoseOfTheirTime()
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"
                @a = internal global [4 x i8] c"abcd"
                @b = internal constant [4 x i8] c"abcd"

                declare i32 @rilica.memory.compare(ptr, ptr, i64)

                define i32 @before() {
                  %c = call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 4)
                  call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 3)
                  store i8 98, ptr @a, align 1
                  %d = call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 4)
                  store i8 97, ptr @a, align 1
                  %e = icmp eq i32 %c, 0
                  %f = icmp eq i32 %d, 0
                  %x = zext i1 %e to i32
                  %y = zext i1 %f to i32
                  %z = shl i32 %y, 1
                  %r = or i32 %x, %z
                  ret i32 %r
                }
                """), "time.ll")],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        Assert.Equal(1, program.Call<int>("before"));
        Assert.Empty(MethodCode.CallsOf(program, "before"));
    }
}
