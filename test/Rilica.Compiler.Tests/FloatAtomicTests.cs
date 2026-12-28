using System.Text;
using Rilica.Compiler;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;
using Xunit;

namespace Rilica.Compiler.Tests;

/// <summary>
/// <c>atomicrmw</c> of floating point: C's <c>atomic_fetch_add</c> of a <c>double</c>, and <c>#pragma omp atomic</c>. What C
/// writes of it is in <c>Programs/atomic_floats.c</c>; here is what C has no word for, and what only the bits show.
/// </summary>
public sealed class FloatAtomicTests
{
    private const double NotANumber = double.NaN;

    /// <summary>With several threads, and with one, for which the operation is a load and a store.</summary>
    private static readonly bool[] s_threads = [true, false];

    private static CompiledProgram Build(string operation, string type, bool threads) => CompiledProgram.Build(
        [
            ModuleLoader.Load(
                Encoding.UTF8.GetBytes($$"""
                    target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
                    target triple = "aarch64-unknown-linux-musl"

                    @cell = global i64 0, align 8

                    define void @set(i64 %bits) {
                      store i64 %bits, ptr @cell, align 8
                      ret void
                    }

                    define i64 @get() {
                      %bits = load i64, ptr @cell, align 8
                      ret i64 %bits
                    }

                    define i64 @change(i64 %bits) {
                      %narrow = {{(type == "double" ? "add i64 %bits, 0" : $"trunc i64 %bits to {Integer(type)}")}}
                      %value = bitcast {{Integer(type)}} %narrow to {{type}}
                      %old = atomicrmw {{operation}} ptr @cell, {{type}} %value seq_cst, align 8
                      %found = bitcast {{type}} %old to {{Integer(type)}}
                      %wide = {{(type == "double" ? "add i64 %found, 0" : $"zext {Integer(type)} %found to i64")}}
                      ret i64 %wide
                    }
                    """),
                "float.ll"),
        ],
        new CompiledProgram.Options { Compile = options => options.Atomics = threads });

    private static string Integer(string type) => type switch { "double" => "i64", "float" => "i32", _ => "i16" };

    private static long BitsOf(string type, double value) => type switch
    {
        "double" => BitConverter.DoubleToInt64Bits(value),
        "float" => BitConverter.SingleToUInt32Bits((float)value),
        _ => BitConverter.HalfToUInt16Bits((Half)value),
    };

    private static double NumberOf(string type, long bits) => type switch
    {
        "double" => BitConverter.Int64BitsToDouble(bits),
        "float" => BitConverter.UInt32BitsToSingle((uint)bits),
        _ => (double)BitConverter.UInt16BitsToHalf((ushort)bits),
    };

    public static TheoryData<string, double, double, double> Operations() => new()
    {
        { "fadd", 1.5, 2.25, 3.75 },
        { "fsub", 1.5, 2.25, -0.75 },
        { "fsub", 0.0, 0.0, 0.0 },
        { "fmax", 1.5, -2.25, 1.5 },
        { "fmin", 1.5, -2.25, -2.25 },
        { "xchg", 1.5, -2.25, -2.25 },

        // The first two take the number where the other is none, as C's fmax does; the last two do not
        { "fmax", NotANumber, 2, 2 },
        { "fmin", 2, NotANumber, 2 },
        { "fmaximum", NotANumber, 2, NotANumber },
        { "fminimum", 2, NotANumber, NotANumber },
        { "fmaximum", -0.0, 0.0, 0.0 },
        { "fminimum", 0.0, -0.0, -0.0 },
        { "fmaximum", 3, 4, 4 },
        { "fminimum", 3, 4, 3 },

        // No number is equal to itself, and the zeros are equal: what is compared for the exchange is the bits
        { "fadd", NotANumber, 1, NotANumber },
        { "xchg", NotANumber, 1, 1 },
        { "xchg", -0.0, 0.0, 0.0 },
        { "fadd", -0.0, -0.0, -0.0 },
    };

    [Theory]
    [MemberData(nameof(Operations))]
    public void ChangesTheNumberAndGivesTheOldOne(string operation, double old, double value, double expected)
    {
        foreach (string type in (string[])["double", "float", "half"])
        {
            foreach (bool threads in s_threads)
            {
                using var program = Build(operation, type, threads);

                // (with something above a short one, which is to stay)
                long above = type switch { "double" => 0, "float" => 0x7EDCBA98L << 32, _ => 0x7EDCBA987654L << 16 };
                program.Call("set", above | BitsOf(type, old));
                Assert.Equal(BitsOf(type, old), program.Call<long>("change", BitsOf(type, value)));

                long after = program.Call<long>("get"), mask = type switch { "double" => -1, "float" => uint.MaxValue, _ => ushort.MaxValue };
                Assert.Equal(above, after & ~mask);

                // (what is no number has more than one form)
                if (double.IsNaN(expected))
                {
                    Assert.True(double.IsNaN(NumberOf(type, after & mask)));
                }
                else
                {
                    Assert.Equal(BitsOf(type, expected), after & mask);
                }
            }
        }
    }

    [Theory]
    [InlineData("double")]
    [InlineData("float")]
    public void NoSumOfSeveralThreadsIsLost(string type)
    {
        using var program = CompiledProgram.Build(
            $$"""
            typedef {{type}} number;
            static number sum, most;
            void add(int times, number each)
            {
                for (int i = 0; i < times; i++) {
                    __atomic_fetch_add(&sum, each, __ATOMIC_RELAXED);
                    __atomic_fetch_max(&most, i * each, __ATOMIC_RELAXED);
                }
            }
            double total(void) { return sum; }
            double greatest(void) { return most; }
            """,
            new CompiledProgram.Options { Triple = Clang.TripleAArch64, Link = static options => options.AddressModel = AddressModel.Host });

        // (every sum on the way is one that a float has, too)
        const int Times = 100_000;
        var threads = Enumerable.Range(1, 4).Select(i => new Thread(() =>
        {
            object each = type == "double" ? (object)(i * 0.25) : i * 0.25f;
            program.Call("add", Times, each);
        })).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());
        Assert.Equal(Times * 0.25 * (1 + 2 + 3 + 4), program.Call<double>("total"));
        Assert.Equal((Times - 1) * 1.0, program.Call<double>("greatest"));
    }

    /// <summary>.NET exchanges 8 bytes at most.</summary>
    [Fact]
    public void OneOfSixteenBytesIsNamed()
    {
        var module = ModuleLoader.Load(
            """
            define void @add(ptr %p, fp128 %x) {
              %old = atomicrmw fadd ptr %p, fp128 %x seq_cst, align 16
              ret void
            }
            """u8.ToArray(),
            "long.ll");
        var exception = Assert.ThrowsAny<CompileException>(() => CompiledProgram.Build([module], new CompiledProgram.Options { Compile = static options => options.Atomics = true }));
        Assert.Contains("atomicrmw FAdd of fp128 is not supported", exception.Message);
    }
}
