using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

public class BasicTests
{
    [Fact]
    public void CompilesAndRunsAFunction()
    {
        using var program = CompiledProgram.Build("int add(int a, int b) { return a + b; }");
        Assert.Equal(5, program.Call<int>("add", 2, 3));
    }

    [Fact]
    public void ReadsAndWritesTheProgramsMemory()
    {
        using var program = CompiledProgram.Build(
            """
            long counter = 40;
            const char message[] = "hello";
            long bump(long by) { counter += by; return counter; }
            char letter(int i) { return message[i]; }
            """);

        Assert.Equal(42L, program.Call<long>("bump", 2L));
        Assert.Equal(42L, program.Memory.ReadInt64(program.AddressOf("counter")));
        Assert.Equal((int)'e', program.Call<int>("letter", 1));
        Assert.Equal("hello", program.Memory.ReadCString(program.AddressOf("message")));
    }

    [Fact]
    public void LoopsAndBranches()
    {
        using var program = CompiledProgram.Build(
            """
            long collatz(long n) { long steps = 0; while (n != 1) { n = (n & 1) ? 3 * n + 1 : n / 2; steps++; } return steps; }
            int classify(int c) { switch (c) { case 1: return 10; case 2: return 20; case 3: return 30; case 4: return 40; case 100: return 7; default: return -1; } }
            """);

        Assert.Equal(111L, program.Call<long>("collatz", 27L));
        Assert.Equal(30, program.Call<int>("classify", 3));
        Assert.Equal(7, program.Call<int>("classify", 100));
        Assert.Equal(-1, program.Call<int>("classify", 5));
    }
}
