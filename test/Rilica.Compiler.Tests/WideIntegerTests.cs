using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Integers of more than 128 bits, which LLVM's passes make of vectors (a part of <c>&lt;32 x i32></c> is a shift and a
/// truncation of an <c>i1024</c> to them), and those of any other width that no processor has, against <see cref="BigInteger"/>.
/// </summary>
public abstract unsafe class WideIntegerTests(int widest)
{
    private const string Header =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private static Module Read(string ir) => ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "wide.ll");

    /// <summary>A program that is called with addresses of the host, so that a test has its numbers in its own memory.</summary>
    private CompiledProgram Build(string ir) =>
        CompiledProgram.Build([Read(ir)], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options => options.WidestVector = widest,
        });

    /// <summary>Calls a function with the address of so many bytes for what it makes, and then of what it takes.</summary>
    private static byte[] Made(CompiledProgram program, string function, int size, params object[] taken)
    {
        byte[] made = [.. Enumerable.Repeat((byte)0xA5, size + 16)];
        var pins = new List<GCHandle>();
        nint Pinned(byte[] bytes)
        {
            pins.Add(GCHandle.Alloc(bytes, GCHandleType.Pinned));
            return pins[^1].AddrOfPinnedObject();
        }

        try
        {
            program.Call(function, [(object)Pinned(made), .. taken.Select(each => each is byte[] bytes ? Pinned(bytes) : each)]);
        }
        finally
        {
            pins.ForEach(static pin => pin.Free());
        }

        // (nothing is written past the end)
        Assert.All(made[size..], static each => Assert.Equal(0xA5, each));
        return made[..size];
    }

    private static int SizeOf(int bits) => (bits + 7) / 8;

    /// <summary>The bits of a number as it lies in memory.</summary>
    private static byte[] BytesOf(BigInteger value, int bits)
    {
        var bytes = new byte[SizeOf(bits)];
        (value & ((BigInteger.One << bits) - 1)).TryWriteBytes(bytes, out _, isUnsigned: true);
        return bytes;
    }

    private static BigInteger Signed(BigInteger value, int bits) => value >> (bits - 1) == 0 ? value : value - (BigInteger.One << bits);

    /// <summary>Numbers of a width: at the ends, with a carry through all of them, with one bit, and any.</summary>
    private static BigInteger[] Numbers(int bits)
    {
        var random = new Random(bits);
        var bytes = new byte[SizeOf(bits)];
        var most = (BigInteger.One << bits) - 1;
        var numbers = new List<BigInteger> { 0, 1, most, most - 1, most >> 1, (most >> 1) + 1, ulong.MaxValue, BigInteger.One << 64, (BigInteger.One << 128) - 1 };
        for (int i = 0; i < 4; i++)
        {
            random.NextBytes(bytes);
            numbers.Add(new BigInteger(bytes, isUnsigned: true) & most);
            numbers.Add(BigInteger.One << random.Next(bits));
        }

        return [.. numbers.Select(each => each & most).Distinct()];
    }

    [Theory]
    [InlineData(17)]
    [InlineData(24)]
    [InlineData(33)]
    [InlineData(40)]
    [InlineData(48)]
    [InlineData(56)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(72)]
    [InlineData(80)]
    [InlineData(88)]
    [InlineData(96)]
    [InlineData(100)]
    [InlineData(104)]
    [InlineData(112)]
    [InlineData(120)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(160)]
    [InlineData(192)]
    [InlineData(200)]
    [InlineData(256)]
    [InlineData(1000)]
    [InlineData(1024)]
    public void ComputesAsNumbersOfAnyWidth(int bits)
    {
        string[] operations = ["add", "sub", "and", "or", "xor"], shifts = ["shl", "lshr", "ashr"];
        string[] divisions = ["udiv", "urem", "sdiv", "srem"];
        if (bits <= 128)
        {
            operations = [.. operations, "mul", .. divisions];
        }

        string[] comparisons = ["eq", "ne", "ult", "ule", "ugt", "uge", "slt", "sle", "sgt", "sge"];
        int[] counts = [1, 7, 64, 65, 128, bits - 1], narrower = [8, 64, 100, 128, 129], from = [1, 32, 64, 100, 128];
        counts = [.. counts.Where(count => count < bits).Distinct()];
        (narrower, from) = ([.. narrower.Where(width => width < bits)], [.. from.Where(width => width < bits)]);
        string type = $"i{bits}";
        var ir = new StringBuilder();
        foreach (string operation in operations)
        {
            ir.Append(
                $$"""
                define void @{{operation}}(ptr %to, ptr %p, ptr %q) {
                  %a = load {{type}}, ptr %p, align 1
                  %b = load {{type}}, ptr %q, align 1
                  %c = {{operation}} {{type}} %a, %b
                  store {{type}} %c, ptr %to, align 1
                  ret void
                }

                """);
        }

        foreach (string shift in shifts)
        {
            ir.Append(
                $$"""
                define void @{{shift}}(ptr %to, ptr %p, i32 %count) {
                  %a = load {{type}}, ptr %p, align 1
                  %by = {{(bits < 32 ? "trunc" : "zext")}} i32 %count to {{type}}
                  %c = {{shift}} {{type}} %a, %by
                  store {{type}} %c, ptr %to, align 1
                  ret void
                }

                """);
            foreach (int count in counts)
            {
                ir.Append(
                    $$"""
                    define void @{{shift}}_{{count}}(ptr %to, ptr %p) {
                      %a = load {{type}}, ptr %p, align 1
                      %c = {{shift}} {{type}} %a, {{count}}
                      store {{type}} %c, ptr %to, align 1
                      ret void
                    }

                    """);
            }
        }

        ir.Append($"define void @compare(ptr %to, ptr %p, ptr %q) {{\n  %a = load {type}, ptr %p, align 1\n  %b = load {type}, ptr %q, align 1\n");
        foreach (var (i, comparison) in comparisons.Index())
        {
            ir.Append(
                $"""
                  %is.{comparison} = icmp {comparison} {type} %a, %b
                  %byte.{comparison} = zext i1 %is.{comparison} to i8
                  %at.{comparison} = getelementptr i8, ptr %to, i64 {i}
                  store i8 %byte.{comparison}, ptr %at.{comparison}

                """);
        }

        ir.Append("  ret void\n}\n");
        foreach (int width in narrower)
        {
            ir.Append(
                $$"""
                define void @trunc_{{width}}(ptr %to, ptr %p) {
                  %a = load {{type}}, ptr %p, align 1
                  %c = trunc {{type}} %a to i{{width}}
                  store i{{width}} %c, ptr %to, align 1
                  ret void
                }

                """);
        }

        foreach (int width in from)
        {
            foreach (string extension in (string[])["zext", "sext"])
            {
                ir.Append(
                    $$"""
                    define void @{{extension}}_{{width}}(ptr %to, ptr %p) {
                      %a = load i{{width}}, ptr %p, align 1
                      %c = {{extension}} i{{width}} %a to {{type}}
                      store {{type}} %c, ptr %to, align 1
                      ret void
                    }

                    """);
            }
        }

        using var program = Build(ir.ToString());
        int size = SizeOf(bits);
        var numbers = Numbers(bits);
        foreach (var a in numbers)
        {
            byte[] bytes = BytesOf(a, bits);
            foreach (var b in numbers)
            {
                foreach (string operation in operations)
                {
                    // (a quotient that has no room is undefined, as that by zero is)
                    var (left, right) = (Signed(a, bits), Signed(b, bits));
                    if (divisions.Contains(operation) && (b == 0 || (right == -1 && left == -(BigInteger.One << (bits - 1)))))
                    {
                        continue;
                    }

                    var expected = operation switch
                    {
                        "add" => a + b,
                        "sub" => a - b,
                        "and" => a & b,
                        "or" => a | b,
                        "mul" => a * b,
                        "udiv" => a / b,
                        "urem" => a % b,
                        "sdiv" => left / right,
                        "srem" => left % right,
                        _ => a ^ b,
                    };
                    Assert.Equal(BytesOf(expected, bits), Made(program, operation, size, bytes, BytesOf(b, bits)));
                }

                var (order, signed) = (a.CompareTo(b), Signed(a, bits).CompareTo(Signed(b, bits)));
                bool[] holds = [order == 0, order != 0, order < 0, order <= 0, order > 0, order >= 0, signed < 0, signed <= 0, signed > 0, signed >= 0];
                Assert.Equal(holds.Select(static each => (byte)(each ? 1 : 0)), Made(program, "compare", holds.Length, bytes, BytesOf(b, bits)));
            }

            foreach (string shift in shifts)
            {
                BigInteger By(int count) => shift switch { "shl" => a << count, "lshr" => a >> count, _ => Signed(a, bits) >> count };
                for (int count = 0; count < bits; count += count < 66 ? 1 : 31)
                {
                    Assert.Equal(BytesOf(By(count), bits), Made(program, shift, size, bytes, count));
                }

                foreach (int count in counts)
                {
                    Assert.Equal(BytesOf(By(count), bits), Made(program, $"{shift}_{count}", size, bytes));
                }
            }

            foreach (int width in narrower)
            {
                var narrow = a & ((BigInteger.One << width) - 1);
                Assert.Equal(BytesOf(narrow, width), Made(program, $"trunc_{width}", SizeOf(width), bytes));
            }

            foreach (int width in from)
            {
                var narrow = a & ((BigInteger.One << width) - 1);
                Assert.Equal(BytesOf(narrow, bits), Made(program, $"zext_{width}", size, BytesOf(narrow, width)));
                Assert.Equal(BytesOf(Signed(narrow, width), bits), Made(program, $"sext_{width}", size, BytesOf(narrow, width)));
            }
        }
    }

    /// <summary>What instcombine makes of the shuffles in Zstandard's ZSTD_rescaleFreqs once it is inlined.</summary>
    [Fact]
    public void TakesPartsOfAVectorAsLLVMDoes()
    {
        using var program = Build(
            """
            define void @parts(ptr %to, ptr %p) {
              %v = load <32 x i32>, ptr %p, align 4
              %all = bitcast <32 x i32> %v to i1024
              %high = lshr i1024 %all, 928
              %two = trunc i1024 %high to i64
              %c2 = bitcast i64 %two to <2 x i32>
              store <2 x i32> %c2, ptr %to, align 4
              %middle = lshr i1024 %all, 800
              %four = trunc i1024 %middle to i128
              %c4 = bitcast i128 %four to <4 x i32>
              %at4 = getelementptr i8, ptr %to, i64 8
              store <4 x i32> %c4, ptr %at4, align 4
              %quarters = bitcast <32 x i32> %v to <4 x i256>
              %last = extractelement <4 x i256> %quarters, i64 3
              %c8 = bitcast i256 %last to <8 x i32>
              %at8 = getelementptr i8, ptr %to, i64 24
              store <8 x i32> %c8, ptr %at8, align 4
              ret void
            }
            """);
        int[] numbers = [.. Enumerable.Range(1, 32).Select(static i => i * 0x01020304)];
        byte[] bytes = MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray();
        Assert.Equal([.. numbers[29..31], .. numbers[25..29], .. numbers[24..32]], MemoryMarshal.Cast<byte, int>(Made(program, "parts", 56, bytes)).ToArray());
    }

    /// <summary>The same bits as vectors of every shape, there and back.</summary>
    [Theory]
    [InlineData(256, "<4 x i64>")]
    [InlineData(256, "<32 x i8>")]
    [InlineData(256, "<8 x float>")]
    [InlineData(256, "<2 x i128>")]
    [InlineData(160, "<5 x i32>")]
    [InlineData(144, "<9 x i16>")]
    [InlineData(192, "<3 x double>")]
    [InlineData(256, "<2 x fp128>")]
    [InlineData(800, "<4 x i200>")]
    [InlineData(136, "<17 x i8>")]
    [InlineData(256, "<256 x i1>")]
    [InlineData(1024, "<32 x i32>")]
    [InlineData(1024, "<128 x i8>")]
    [InlineData(1024, "<16 x double>")]
    [InlineData(1024, "<4 x i256>")]
    [InlineData(1024, "<8 x i128>")]
    [InlineData(288, "<3 x i96>")]
    [InlineData(192, "<2 x i96>")]
    [InlineData(144, "<2 x i72>")]
    [InlineData(480, "<4 x i120>")]
    public void IsTheBitsOfAVector(int bits, string vector)
    {
        // (a vector of truth values is not loaded: it is made of the bytes)
        bool isMask = vector.EndsWith("i1>", StringComparison.Ordinal);
        using var program = Build(isMask
            ? $$"""
                define void @there(ptr %to, ptr %p) {
                  %bytes = load <{{bits}} x i8>, ptr %p, align 1
                  %v = icmp ne <{{bits}} x i8> %bytes, zeroinitializer
                  %n = bitcast {{vector}} %v to i{{bits}}
                  store i{{bits}} %n, ptr %to, align 1
                  ret void
                }
                """
            : $$"""
                define void @there(ptr %to, ptr %p) {
                  %v = load {{vector}}, ptr %p, align 1
                  %n = bitcast {{vector}} %v to i{{bits}}
                  %m = xor i{{bits}} %n, -1
                  store i{{bits}} %m, ptr %to, align 1
                  ret void
                }
                define void @back(ptr %to, ptr %p) {
                  %n = load i{{bits}}, ptr %p, align 1
                  %m = xor i{{bits}} %n, -1
                  %v = bitcast i{{bits}} %m to {{vector}}
                  store {{vector}} %v, ptr %to, align 1
                  ret void
                }
                """);
        var random = new Random(bits);
        byte[] bytes = new byte[isMask ? bits : bits / 8];
        random.NextBytes(bytes);
        if (isMask)
        {
            bytes = [.. bytes.Select(static each => (byte)(each % 2))];
            var expected = new byte[bits / 8];
            foreach (var (i, each) in bytes.Index())
            {
                expected[i / 8] |= (byte)(each << (i % 8));
            }

            Assert.Equal(expected, Made(program, "there", bits / 8, bytes));
            return;
        }

        byte[] opposite = [.. bytes.Select(static each => (byte)~each)];
        Assert.Equal(opposite, Made(program, "there", bytes.Length, bytes));
        Assert.Equal(opposite, Made(program, "back", bytes.Length, bytes));
    }

    /// <summary>A value of a function like any other: passed, returned, chosen, carried around a loop, a constant, in a structure.</summary>
    [Fact]
    public void IsAValueLikeOthers()
    {
        using var program = Build(
            """
            @numbers = internal constant [2 x i256] [i256 1606938044258990275541962092341162602522202993782792835301377, i256 -2]
            @pair = internal constant { i8, i200 } { i8 3, i200 -5 }

            define internal i256 @next(i256 %a, i1 %twice, i256 %b) noinline {
              %sum = add i256 %a, %b
              %double = shl i256 %sum, 1
              %made = select i1 %twice, i256 %double, i256 %sum
              ret i256 %made
            }

            define void @loop(ptr %to, i32 %count) {
            entry:
              br label %body
            body:
              %i = phi i32 [ 0, %entry ], [ %j, %body ]
              %n = phi i256 [ 340282366920938463463374607431768211455, %entry ], [ %m, %body ]
              %odd = trunc i32 %i to i1
              %m = call i256 @next(i256 %n, i1 %odd, i256 18446744073709551616)
              %j = add i32 %i, 1
              %more = icmp ult i32 %j, %count
              br i1 %more, label %body, label %done
            done:
              store i256 %m, ptr %to, align 16
              ret void
            }

            define void @constants(ptr %to, i64 %i) {
              %at = getelementptr [2 x i256], ptr @numbers, i64 0, i64 %i
              %n = load i256, ptr %at, align 16
              store i256 %n, ptr %to, align 1
              ret void
            }

            define void @member(ptr %to) {
              %both = load { i8, i200 }, ptr @pair
              %n = extractvalue { i8, i200 } %both, 1
              %frozen = freeze i200 %n
              store i200 %frozen, ptr %to, align 1
              ret void
            }

            define void @elements(ptr %to, ptr %p, i32 %i, i32 %j) {
              %v = load <4 x i256>, ptr %p, align 1
              %a = extractelement <4 x i256> %v, i32 %i
              %w = insertelement <4 x i256> %v, i256 %a, i32 %j
              %x = shufflevector <4 x i256> %w, <4 x i256> %v, <4 x i32> <i32 3, i32 2, i32 5, i32 0>
              store <4 x i256> %x, ptr %to, align 1
              ret void
            }
            """);
        var expected = (BigInteger.One << 128) - 1;
        for (int i = 0; i < 9; i++)
        {
            expected = (expected + (BigInteger.One << 64)) * (i % 2 + 1);
        }

        Assert.Equal(BytesOf(expected, 256), Made(program, "loop", 32, 9));
        Assert.Equal(BytesOf((BigInteger.One << 200) + 1, 256), Made(program, "constants", 32, 0L));
        Assert.Equal(BytesOf(-2, 256), Made(program, "constants", 32, 1L));
        Assert.Equal(BytesOf(-5, 200), Made(program, "member", 25));

        byte[] four = [.. Enumerable.Range(0, 128).Select(static i => (byte)(i * 7))];
        byte[][] each = [.. four.Chunk(32)];
        Assert.Equal((byte[])[.. each[3], .. each[1], .. each[1], .. each[0]], Made(program, "elements", 128, four, 1, 2));
        Assert.Equal((byte[])[.. each[0], .. each[2], .. each[1], .. each[0]], Made(program, "elements", 128, four, 0, 3));
    }

    [Fact]
    public void SaysWhatIsNotCompiled()
    {
        (string Function, string Message, string Ir)[] cases =
        [
            ("divided", "i256", "%c = udiv i256 %a, %b\n  store i256 %c, ptr %p"),
            ("counted", "llvm.ctpop", "%c = call i256 @llvm.ctpop.i256(i256 %a)\n  store i256 %c, ptr %p"),
            ("converted", "i256", "%c = uitofp i256 %a to double\n  store double %c, ptr %p"),
            ("in_vectors_of_no_whole_bytes", "<2 x i129>", "%v = load <2 x i129>, ptr %p\n  %w = xor <2 x i129> %v, %v\n  store <2 x i129> %w, ptr %p"),
            ("switched", "i256", "switch i256 %a, label %other [ i256 5, label %other ]\nother:"),
        ];
        var error = Assert.Throws<CompileException>(() => Build("declare i256 @llvm.ctpop.i256(i256)\n" + string.Concat(cases.Select(static each =>
            $"define void @{each.Function}(ptr %p) {{\n  %a = load i256, ptr %p\n  %b = add i256 %a, 7\n  {each.Ir}\n  ret void\n}}\n"))));
        Assert.Equal(cases.Select(static each => each.Function).Order(), error.Problems.Select(static p => p.Function).Distinct().Order());
        Assert.All(cases, each =>
            Assert.Contains(each.Message, string.Join('\n', error.Problems.Where(p => p.Function == each.Function).Select(static p => p.Message))));
    }
}

public class WideIntegerTestsWith128Bits() : WideIntegerTests(128);

public class WideIntegerTestsWith256Bits() : WideIntegerTests(256);

public class WideIntegerTestsWith512Bits() : WideIntegerTests(512);
