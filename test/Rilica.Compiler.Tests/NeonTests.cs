using System.Runtime.InteropServices;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The functions of clang's <c>arm_neon.h</c> that are intrinsics of AArch64 to LLVM, each against what Arm says that it
/// computes, written in C for one element (<c>Programs/AArch64/neon.c</c>).
/// </summary>
public class NeonTests
{
    /// <summary>The functions as clang writes them, and as the optimizer leaves them (whose vectors it chooses itself).</summary>
    [Theory]
    [InlineData("-O0", AddressModel.Host, 256)]
    [InlineData("-O2", AddressModel.Host, 256)]
    [InlineData("-O1", AddressModel.Isolated, 128)]
    public void EveryFunctionComputesWhatArmSays(string level, AddressModel addresses, int widestVector)
    {
        using var program = CompiledProgram.Build(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Programs", "AArch64", "neon.c")),
            new CompiledProgram.Options
            {
                Triple = Clang.TripleAArch64,

                // (with what extensions of the architecture have: halves, sums of products of bytes, sqrdmlah. clang has the C library's
                // headers before its own for musl, where there are any)
                ClangOptions = [level, "-march=armv8.1-a+fp16+dotprod+i8mm", "-nostdlibinc", "-ffreestanding"],
                Link = options => options.AddressModel = addresses,
                Compile = options => options.WidestVector = widestVector,
            });

        int count = program.Call<int>("functions");
        string wrong = addresses == AddressModel.Host
            ? Marshal.PtrToStringUTF8(program.Call<nint>("wrong"))!
            : program.Memory.ReadCString(program.Call<long>("wrong"));
        Assert.True(wrong.Length == 0, wrong);
        Assert.True(count > 1150, $"only {count} functions");
    }

    /// <summary>The assembly that xxHash has beside its functions of <c>arm_neon.h</c>.</summary>
    [Theory]
    [InlineData(3, 5, 7, 22)]
    [InlineData(-1, -1, 0, unchecked((long)0xFFFFFFFE00000001))]
    [InlineData(0x100000002, 0x7FFFFFFF_80000000, -1, 0xFFFFFFFF)]
    public void AProductOfLowHalvesAndASumAreCompiled(long left, long right, long sum, long expected)
    {
        using var program = CompiledProgram.Build(
            """
            long product(long left, long right, long sum)
            {
                long result;
                __asm__("umaddl %x0, %w1, %w2, %x3" : "=r" (result) : "r" (left), "r" (right), "r" (sum));
                return result;
            }

            long narrow(unsigned left, unsigned right, long sum)
            {
                long result;
                __asm__("umaddl %x0, %w1, %w2, %x3" : "=r" (result) : "r" (left), "r" (right), "r" (sum));
                return result;
            }
            """,
            new CompiledProgram.Options { Triple = Clang.TripleAArch64 });

        Assert.Equal(expected, program.Call<long>("product", left, right, sum));
        Assert.Equal(expected, program.Call<long>("narrow", (int)left, (int)right, sum));
    }
}
