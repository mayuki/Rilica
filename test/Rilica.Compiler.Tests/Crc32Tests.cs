using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The checksum instructions of AArch64, as intrinsics and as the assembly that zlib and others write
/// (<c>Programs/AArch64/crc32.c</c>).
/// </summary>
public class Crc32Tests
{
    private static CompiledProgram.Options Options(string level, AddressModel addresses = AddressModel.Host) => new()
    {
        Triple = Clang.TripleAArch64,
        ClangOptions = [level, "-march=armv8-a+crc", "-nostdlibinc", "-ffreestanding"],
        Link = options => options.AddressModel = addresses,
    };

    [Theory]
    [InlineData("-O0", AddressModel.Host)]
    [InlineData("-O2", AddressModel.Host)]
    [InlineData("-O1", AddressModel.Isolated)]
    public void EveryFormGivesTheRemainder(string level, AddressModel addresses)
    {
        using var program = CompiledProgram.Build(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Programs", "AArch64", "crc32.c")), Options(level, addresses));

        int line = program.Call<int>("wrong");
        Assert.True(line == 0, $"crc32.c, line {line}");
    }

    /// <summary>What is no instruction of these, or has its registers otherwise, is an error, as other assembly is.</summary>
    [Theory]
    [InlineData("""__asm__("crc32b %w0, %w0, %w0" : "+r"(sum));""")]
    [InlineData("""__asm__("crc32b %w0, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32x %w0, %w0, %w1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32x %x0, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32x %w1, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32x %w0, %w0, %x1" : "=r"(sum) : "r"(data), "r"(sum));""")]
    [InlineData("""__asm__("crc32x %w0, %w0, %x1" : "+r"(sum) : "m"(data));""")]
    [InlineData("""__asm__("crc32x %w0, %w0, %x1; crc32x %w0, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32q %w0, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    public void AnotherFormIsReported(string assembly)
    {
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            $"unsigned checksum(unsigned sum, unsigned long data) {{ {assembly} return sum; }}", Options("-O2")));
        Assert.Contains("inline assembly that is not supported: \"crc32", error.Message);
    }
}
