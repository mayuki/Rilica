using System.Runtime.InteropServices;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Floating point of 16 bits, which CIL has not: C's <c>_Float16</c> by itself, in vectors and in memory, each operation against
/// the exact result rounded once (<c>Programs/AArch64/half.c</c>).
/// </summary>
public class HalfTests
{
    [Theory]
    [InlineData("-O0", AddressModel.Host, 512)]
    [InlineData("-O2", AddressModel.Host, 512)]
    [InlineData("-O2", AddressModel.Host, 128)]
    [InlineData("-O1", AddressModel.Isolated, 256)]
    public void EveryOperationIsRoundedOnce(string level, AddressModel addresses, int widestVector)
    {
        using var program = CompiledProgram.Build(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Programs", "AArch64", "half.c")),
            new CompiledProgram.Options
            {
                Triple = Clang.TripleAArch64,
                ClangOptions = [level, "-ffp-contract=off", "-nostdlibinc", "-ffreestanding"],
                Link = options => options.AddressModel = addresses,
                Compile = options => options.WidestVector = widestVector,
            });

        int count = program.Call<int>("functions");
        string wrong = addresses == AddressModel.Host
            ? Marshal.PtrToStringUTF8(program.Call<nint>("wrong"))!
            : program.Memory.ReadCString(program.Call<long>("wrong"));
        Assert.True(wrong.Length == 0, wrong);
        Assert.True(count > 200, $"only {count} operations");
    }

    private const string Header =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>Functions that have halves only as their bits, so that a test can call them.</summary>
    private static CompiledProgram Build(string ir) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "half.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
        });

    private static int Bits(double value) => BitConverter.HalfToUInt16Bits((Half)value);

    /// <summary>
    /// For a processor that computes with none of them, C has them in memory only (<c>__fp16</c>): an intrinsic converts their bits,
    /// each way, and a double in one step.
    /// </summary>
    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.Triple32)]
    public void HalvesThatAreOnlyStoredAreConverted(string triple)
    {
        using var program = CompiledProgram.Build(
            """
            typedef unsigned short bits;
            double widened(int from) { bits at = from; return *(__fp16 *)&at; }
            int of_float(float from) { __fp16 to = from; return *(bits *)&to; }
            int of_double(double from) { __fp16 to = from; return *(bits *)&to; }
            void scaled(__fp16 *v, int n, float by) { for (int i = 0; i < n; i++) v[i] = v[i] * by; }
            bits numbers[20];
            int at(int i) { return numbers[i]; }
            void scale(float by) { scaled((__fp16 *)numbers, 20, by); }
            void put(int i, int to) { numbers[i] = to; }
            """,
            new CompiledProgram.Options { Triple = triple, ClangOptions = ["-O2", "-fno-strict-aliasing", "-msimd128"] });

        for (int bits = 0; bits <= 0xFFFF; bits += 7)
        {
            double expected = (double)BitConverter.UInt16BitsToHalf((ushort)bits);
            Assert.Equal(expected, program.Call<double>("widened", bits));
            if (!double.IsNaN(expected))
            {
                Assert.Equal(bits, program.Call<int>("of_float", (float)expected));
                Assert.Equal(bits, program.Call<int>("of_double", expected));
            }
        }

        // The nearest float lies in the middle of two halves, of which the even one is further from the double
        double above = 1 + Math.ScaleB(1, -11) + Math.ScaleB(1, -40);
        Assert.Equal(0x3C01, program.Call<int>("of_double", above));
        Assert.Equal(0x3C00, program.Call<int>("of_float", (float)above));

        for (int i = 0; i < 20; i++)
        {
            program.Call("put", i, Bits(i * 1.5));
        }

        program.Call("scale", 3f);
        Assert.Equal(Enumerable.Range(0, 20).Select(static i => Bits(i * 4.5)), Enumerable.Range(0, 20).Select(i => program.Call<int>("at", i)));
    }

    [Fact]
    public void AFunctionOfTheLibraryIsTheOneOfFloats()
    {
        // (the program's own, so that it is seen which one is called. clang computes the sine of a constant itself)
        using var program = CompiledProgram.Build(
            """
            typedef _Float16 half;
            typedef half halves __attribute__((vector_size(16)));
            float sinf(float x) { return x * 3; }
            float powf(float x, float y) { return x + y; }
            int sine(int from) { half to = __builtin_sinf16((half)from); return to; }
            int power(int from, int by) { half to = __builtin_powf16((half)from, (half)by); return to; }
            int sines(int from, int step)
            {
                halves v = { from, from + step, from + 2 * step, from + 3 * step, from + 4 * step, from + 5 * step, from + 6 * step, from + 7 * step };
                v = __builtin_elementwise_sin(v);
                return v[0] + 10 * v[7];
            }
            """,
            new CompiledProgram.Options { Triple = Clang.TripleAArch64, ClangOptions = ["-O2", "-fno-math-errno"] });

        Assert.Equal(15, program.Call<int>("sine", 5));
        Assert.Equal(12, program.Call<int>("power", 5, 7));
        Assert.Equal(15 + (10 * 57), program.Call<int>("sines", 5, 2));
    }

    /// <summary>
    /// What clang makes of <c>vcvth_n_s64_f16</c> and <c>vcvth_n_f16_s64</c>, whose instructions have an integer of 16 bits
    /// (<c>Programs/AArch64/neon.c</c>): a longer one has zeros above them, also where they are a negative number.
    /// </summary>
    [Fact]
    public void AnIntegerWithDigitsAfterThePointHas16Bits()
    {
        using var program = Build(
            """
            declare i64 @llvm.aarch64.neon.vcvtfp2fxs.i64.f16(half, i32)
            declare i32 @llvm.aarch64.neon.vcvtfp2fxu.i32.f16(half, i32)
            declare half @llvm.aarch64.neon.vcvtfxs2fp.f16.i64(i64, i32)
            define i64 @signed(i32 %a) {
              %x = trunc i32 %a to i16
              %f = bitcast i16 %x to half
              %r = call i64 @llvm.aarch64.neon.vcvtfp2fxs.i64.f16(half %f, i32 1)
              ret i64 %r
            }
            define i32 @unsigned(i32 %a) {
              %x = trunc i32 %a to i16
              %f = bitcast i16 %x to half
              %r = call i32 @llvm.aarch64.neon.vcvtfp2fxu.i32.f16(half %f, i32 1)
              ret i32 %r
            }
            define i32 @back(i64 %a) {
              %f = call half @llvm.aarch64.neon.vcvtfxs2fp.f16.i64(i64 %a, i32 1)
              %x = bitcast half %f to i16
              %r = zext i16 %x to i32
              ret i32 %r
            }
            """);

        Assert.Equal([65531L, 32767L, 32768L], new[] { -2.5, 20000, -20000 }.Select(x => program.Call<long>("signed", Bits(x))));
        Assert.Equal([0, 40000, 65535], new[] { -2.5, 20000, 60000 }.Select(x => program.Call<int>("unsigned", Bits(x))));
        Assert.Equal([Bits(-2.5), Bits(3), Bits(-0.5)], new[] { -5L, 65542, 65535 }.Select(x => program.Call<int>("back", x)));
    }

    [Fact]
    public void OperationsWithARoundingModeAreCompiled()
    {
        using var program = Build(
            """
            define i32 @sum(i32 %a, i32 %b) strictfp {
              %x = trunc i32 %a to i16
              %y = trunc i32 %b to i16
              %f = bitcast i16 %x to half
              %g = bitcast i16 %y to half
              %h = call half @llvm.experimental.constrained.fadd.f16(half %f, half %g, metadata !"round.tonearest", metadata !"fpexcept.strict")
              %d = call double @llvm.experimental.constrained.fpext.f64.f16(half %h, metadata !"fpexcept.strict")
              %e = fmul double %d, 2.0
              %i = call half @llvm.experimental.constrained.fptrunc.f16.f64(double %e, metadata !"round.tonearest", metadata !"fpexcept.strict")
              %less = call i1 @llvm.experimental.constrained.fcmp.f16(half %f, half %i, metadata !"olt", metadata !"fpexcept.strict")
              %bits = bitcast half %i to i16
              %r = zext i16 %bits to i32
              %s = select i1 %less, i32 %r, i32 -1
              ret i32 %s
            }

            declare half @llvm.experimental.constrained.fadd.f16(half, half, metadata, metadata)
            declare double @llvm.experimental.constrained.fpext.f64.f16(half, metadata)
            declare half @llvm.experimental.constrained.fptrunc.f16.f64(double, metadata, metadata)
            declare i1 @llvm.experimental.constrained.fcmp.f16(half, half, metadata, metadata)
            """);

        Assert.Equal(Bits(7.5), program.Call<int>("sum", Bits(1.25), Bits(2.5)));
        Assert.Equal(-1, program.Call<int>("sum", Bits(1.25), Bits(-2.5)));
    }

    [Fact]
    public unsafe void ConstantsAndWhatIsMadeOfAllElementsAreCompiled()
    {
        using var program = Build(
            """
            @numbers = constant [4 x half] [half 1.0, half 0xHFE01, half 0xH7C00, half 0xH8001]

            define void @constants(ptr %to) {
              store <4 x half> <half 0xH7E01, half undef, half -2.0, half 0xH0001>, ptr %to
              %from = load <4 x half>, ptr @numbers
              %next = getelementptr i8, ptr %to, i64 8
              store <4 x half> %from, ptr %next
              ret void
            }

            define i32 @chosen(i32 %a, i1 %which) {
            entry:
              br i1 %which, label %one, label %two
            one:
              br label %two
            two:
              %half = phi half [ 0xH7E05, %entry ], [ 0.5, %one ]
              %bits = bitcast half %half to i16
              %r = zext i16 %bits to i32
              ret i32 %r
            }

            define i32 @in_order(ptr %from, i32 %start) {
              %v = load <8 x half>, ptr %from
              %s = trunc i32 %start to i16
              %f = bitcast i16 %s to half
              %sum = call half @llvm.vector.reduce.fadd.v8f16(half %f, <8 x half> %v)
              %bits = bitcast half %sum to i16
              %r = zext i16 %bits to i32
              ret i32 %r
            }

            define i32 @times(ptr %from) {
              %v = load <8 x half>, ptr %from
              %all = call half @llvm.vector.reduce.fmul.v8f16(half 1.0, <8 x half> %v)
              %most = call half @llvm.vector.reduce.fmax.v8f16(<8 x half> %v)
              %sum = fadd half %all, %most
              %r = fptoui half %sum to i32
              ret i32 %r
            }

            define i32 @added(i32 %a) {
              %x = trunc i32 %a to i16
              %f = bitcast i16 %x to half
              %v = insertelement <4 x half> poison, half %f, i64 0
              %all = shufflevector <4 x half> %v, <4 x half> poison, <4 x i32> zeroinitializer
              %sums = fadd <4 x half> %all, <half 1.0, half 0x3FF8000000000000, half -0.0, half 0xH7BFF>
              %third = extractelement <4 x half> %sums, i64 3
              %second = extractelement <4 x half> %sums, i64 1
              %is = call i1 @llvm.is.fpclass.f16(half %third, i32 512)
              %d = fpext half %second to double
              %i = fptosi double %d to i32
              %r = select i1 %is, i32 %i, i32 -1
              ret i32 %r
            }

            declare half @llvm.vector.reduce.fadd.v8f16(half, <8 x half>)
            declare half @llvm.vector.reduce.fmul.v8f16(half, <8 x half>)
            declare half @llvm.vector.reduce.fmax.v8f16(<8 x half>)
            declare i1 @llvm.is.fpclass.f16(half, i32)
            """);

        ushort* made = stackalloc ushort[8];
        program.Call("constants", (nint)made);
        Assert.Equal((ushort)0x7E01, made[0]);
        Assert.Equal([0xC000, 0x0001, 0x3C00, 0xFE01, 0x7C00, 0x8001], new ReadOnlySpan<ushort>(made + 2, 6).ToArray());
        Assert.Equal(0x7E05, program.Call<int>("chosen", 0, 0));
        Assert.Equal(Bits(0.5), program.Call<int>("chosen", 0, 1));

        // Each sum is rounded: 2048 and one is 2048, seven times
        for (int i = 0; i < 8; i++)
        {
            made[i] = (ushort)Bits(i == 7 ? 16 : 1);
        }

        Assert.Equal(Bits(2064), program.Call<int>("in_order", (nint)made, Bits(2048)));
        Assert.Equal(32, program.Call<int>("times", (nint)made));
        Assert.Equal(32752, program.Call<int>("added", Bits(32752)));
    }

    [Theory]
    [InlineData("{ half, half }", "@llvm.sincos.f16")]
    [InlineData("{ half, i32 }", "@llvm.frexp.f16.i32")]
    public void AnIntrinsicThatIsNotSupportedIsNamed(string type, string name)
    {
        var error = Assert.Throws<CompileException>(() => Build(
            $$"""
            define i32 @asks(i32 %a) {
              %x = trunc i32 %a to i16
              %f = bitcast i16 %x to half
              %made = call {{type}} {{name}}(half %f)
              ret i32 0
            }

            declare {{type}} {{name}}(half)
            """));

        var problem = Assert.Single(error.Problems);
        Assert.Equal("asks", problem.Function);
        Assert.Contains(name[1..], problem.Message);
    }
}
