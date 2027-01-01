using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// NEON has no instruction that makes an integer of a comparison's result, so programs cut it to four bits for each byte (<c>vshrn_n_u16(..., 4)</c>), and ask
/// which of them are set. x64 has one bit for each byte instead (<c>BitsOfFoundBytes</c>): the results are the same.
/// </summary>
public unsafe class BitsOfFoundBytesTests
{
    private const string Compared = """
          %row = load <16 x i8>, ptr %bytes, align 1
          %one = insertelement <16 x i8> poison, i8 %byte, i64 0
          %all = shufflevector <16 x i8> %one, <16 x i8> poison, <16 x i32> zeroinitializer
          %is = icmp eq <16 x i8> %row, %all
          %mask = sext <16 x i1> %is to <16 x i8>
          %pairs = bitcast <16 x i8> %mask to <8 x i16>
          %shifted = lshr <8 x i16> %pairs, splat (i16 4)
          %cut = trunc <8 x i16> %shifted to <8 x i8>
          %bits = bitcast <8 x i8> %cut to i64
        """;

    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            {{functions}}
            declare i64 @llvm.fshr.i64(i64, i64, i64)
            declare i64 @llvm.cttz.i64(i64, i1)
            declare i64 @llvm.ctpop.i64(i64)
            """), "found.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>Rows of bytes of which none, one, some, or all are 7.</summary>
    private static IEnumerable<byte[]> Rows()
    {
        yield return new byte[16];
        yield return [.. Enumerable.Repeat((byte)7, 16)];
        for (int i = 0; i < 16; i++)
        {
            var row = new byte[16];
            row[i] = 7;
            yield return row;
        }

        var random = new Random(1);
        for (int i = 0; i < 50; i++)
        {
            yield return [.. Enumerable.Range(0, 16).Select(_ => (byte)random.Next(6, 9))];
        }
    }

    /// <summary>What the 64 bits are that NEON makes of a row.</summary>
    private static ulong BitsOf(byte[] row) => row.Select(static (value, at) => value == 7 ? 15UL << (4 * at) : 0).Aggregate(static (left, right) => left | right);

    private static bool IsByBytes(CompiledProgram program, string function) => MethodCode.CallsOf(program, function).Contains("FoundBytes");

    /// <summary>The places of all bytes that are equal, from one on that the program knows by its number, in the order of a ring: a row of Zstandard's match finder.</summary>
    [Theory]
    [InlineData("-8608480567731124088", true)] // 0x8888888888888888
    [InlineData("1229782938247303441", true)] // 0x1111111111111111
    [InlineData("4919131752989213764", true)] // 0x4444444444444444
    [InlineData("1229782938247303440", false)] // (without the first byte)
    public void TakesOneAfterTheOther(string one, bool isByBytes)
    {
        using var program = Build($$"""
            define i64 @run(ptr %bytes, i8 %byte, i8 %from, ptr %to) {
            entry:
              {{Compared}}
              %four = shl i8 %from, 2
              %by = zext i8 %four to i64
              %turned = tail call i64 @llvm.fshr.i64(i64 %bits, i64 %bits, i64 %by)
              %each = and i64 %turned, {{one}}
              %none = icmp eq i64 %each, 0
              br i1 %none, label %done, label %loop
            loop:
              %left = phi i64 [ %each, %entry ], [ %rest, %loop ]
              %n = phi i64 [ 0, %entry ], [ %next, %loop ]
              %at = tail call i64 @llvm.cttz.i64(i64 %left, i1 true)
              %sum = add i64 %at, %by
              %place = lshr i64 %sum, 2
              %ring = and i64 %place, 15
              %p = getelementptr i64, ptr %to, i64 %n
              store i64 %ring, ptr %p, align 8
              %next = add i64 %n, 1
              %less = add i64 %left, -1
              %rest = and i64 %less, %left
              %more = icmp ne i64 %rest, 0
              br i1 %more, label %loop, label %done
            done:
              %count = phi i64 [ 0, %entry ], [ %next, %loop ]
              ret i64 %count
            }
            """);
        Assert.Equal(isByBytes, IsByBytes(program, "run"));
        long* places = stackalloc long[16];
        foreach (var row in Rows())
        {
            for (int from = 0; from < 16; from++)
            {
                var expected = Enumerable.Range(0, 16).Where(i => isByBytes || i > 0).Select(i => (i + from) & 15).Where(i => row[i] == 7).ToArray();
                fixed (byte* bytes = row)
                {
                    int count = (int)program.Call<long>("run", (nint)bytes, 7, from, (nint)places);
                    Assert.Equal(expected, new ReadOnlySpan<long>(places, count).ToArray().Select(static place => (int)place));
                }
            }
        }
    }

    /// <summary>Whether there is one, and the first: a search in memory. clang 18 takes the integer out of a vector of one.</summary>
    [Theory]
    [InlineData("%bits = bitcast <8 x i8> %cut to i64")]
    [InlineData("%only = bitcast <8 x i8> %cut to <1 x i64>\n%bits = extractelement <1 x i64> %only, i64 0")]
    public void FindsTheFirst(string taken)
    {
        using var program = Build($$"""
            define i64 @run(ptr %bytes, i8 %byte) {
              {{Compared.Replace("%bits = bitcast <8 x i8> %cut to i64", taken, StringComparison.Ordinal)}}
              %at = tail call i64 @llvm.cttz.i64(i64 %bits, i1 true)
              %place = lshr i64 %at, 2
              %none = icmp eq i64 %bits, 0
              %result = select i1 %none, i64 -1, i64 %place
              ret i64 %result
            }
            """);
        Assert.True(IsByBytes(program, "run"));
        foreach (var row in Rows())
        {
            fixed (byte* bytes = row)
            {
                Assert.Equal(Array.IndexOf(row, (byte)7), program.Call<long>("run", (nint)bytes, 7));
            }
        }
    }

    /// <summary>Whether any was found is asked of the comparison's integer itself, and not of what is computed of it: the jump waits for less then.</summary>
    [Fact]
    public void AsksForAnySooner()
    {
        static string First(string name, string asked) => $$"""
            define i64 @{{name}}(ptr %bytes, i8 %byte, i8 %from) {
              {{Compared}}
              %four = shl i8 %from, 2
              %by = zext i8 %four to i64
              %turned = tail call i64 @llvm.fshr.i64(i64 %bits, i64 %bits, i64 %by)
              %each = and i64 %turned, -8608480567731124088
              %none = icmp eq i64 {{asked}}, 0
              br i1 %none, label %done, label %some
            some:
              %at = tail call i64 @llvm.cttz.i64(i64 %each, i1 true)
              br label %done
            done:
              %result = phi i64 [ -1, %0 ], [ %at, %some ]
              ret i64 %result
            }
            """;
        using var program = Build(First("late", "%each") + "\n" + First("soon", "%bits"));
        Assert.Contains("FoundBytesTurned", MethodCode.CallsOf(program, "late"));
        Assert.Equal(MethodCode.Of(program, "soon"), MethodCode.Of(program, "late"));
        foreach (var row in Rows())
        {
            fixed (byte* bytes = row)
            {
                for (int from = 0; from < 16; from++)
                {
                    int first = Enumerable.Range(0, 16).FirstOrDefault(i => row[(i + from) & 15] == 7, -1);
                    Assert.Equal(first < 0 ? -1 : (4 * first) + 3, program.Call<long>("late", (nint)bytes, 7, from));
                }
            }
        }
    }

    /// <summary>What a program does with the bits otherwise needs those of NEON.</summary>
    [Theory]
    [InlineData("%r = add i64 %bits, 0")]
    [InlineData("%r = call i64 @llvm.ctpop.i64(i64 %bits)")]
    [InlineData("%r = call i64 @llvm.cttz.i64(i64 %bits, i1 false)")]
    [InlineData("%less = add i64 %bits, -1\n%r = and i64 %less, %bits")]
    [InlineData("%above = icmp ugt i64 %bits, 255\n%r = zext i1 %above to i64")]
    [InlineData("%r = call i64 @llvm.fshr.i64(i64 %bits, i64 %bits, i64 %by)")]
    [InlineData("%t = call i64 @llvm.fshr.i64(i64 %bits, i64 %bits, i64 %by)\n%o = and i64 %t, 1229782938247303441\n%z = icmp eq i64 %o, 0\n%r = zext i1 %z to i64")]
    [InlineData("%f = and i64 %by, 60\n%t = call i64 @llvm.fshr.i64(i64 0, i64 %bits, i64 %f)\n%z = icmp eq i64 %t, 0\n%r = zext i1 %z to i64")]
    public void KeepsTheBitsOfNeon(string body)
    {
        using var program = Build($$"""
            define i64 @run(ptr %bytes, i8 %byte, i64 %by) {
              {{Compared}}
              {{body}}
              ret i64 %r
            }
            """);
        Assert.False(IsByBytes(program, "run"));
        foreach (var row in Rows())
        {
            ulong bits = BitsOf(row);
            foreach (int by in (int[])[0, 1, 6, 20, 63])
            {
                ulong turned = ulong.RotateRight(bits, by);
                ulong expected = body switch
                {
                    _ when body.Contains("ctpop") => ulong.PopCount(bits),
                    _ when body.Contains("cttz") => ulong.TrailingZeroCount(bits),
                    _ when body.Contains("%less") => bits & (bits - 1),
                    _ when body.Contains("ugt") => bits > 255 ? 1UL : 0,
                    _ when body.Contains("i64 0, i64 %bits") => bits >> (by & 60) == 0 ? 1UL : 0,
                    _ when body.Contains("%o =") => (turned & 0x1111111111111111) == 0 ? 1UL : 0,
                    _ when body.Contains("fshr") => turned,
                    _ => bits,
                };
                fixed (byte* bytes = row)
                {
                    Assert.Equal(expected, (ulong)program.Call<long>("run", (nint)bytes, 7, (long)by));
                }
            }
        }
    }

    /// <summary>A number that is of both kinds on some way is one of NEON's on all.</summary>
    [Fact]
    public void KeepsWhatMeetsAnotherNumber()
    {
        using var program = Build($$"""
            define i64 @run(ptr %bytes, i8 %byte, i64 %other) {
            entry:
              {{Compared}}
              %each = and i64 %bits, 1229782938247303441
              %none = icmp eq i64 %each, 0
              br i1 %none, label %else, label %done
            else:
              br label %done
            done:
              %either = phi i64 [ %each, %entry ], [ %other, %else ]
              %at = tail call i64 @llvm.cttz.i64(i64 %either, i1 true)
              ret i64 %at
            }
            """);
        Assert.False(IsByBytes(program, "run"));
        foreach (var row in Rows())
        {
            fixed (byte* bytes = row)
            {
                Assert.Equal(Array.IndexOf(row, (byte)7) is >= 0 and int at ? 4 * at : 6, program.Call<long>("run", (nint)bytes, 7, 64L));
            }
        }
    }
}
