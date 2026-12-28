using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.AArch64.Tests;

/// <summary>Exceptions of C++ that pass functions which were machine code.</summary>
public sealed class MachineCodeExceptionTests
{
    private const string Between =
        """
        int destroyed;
        static void destroy(int *n) { destroyed += *n; }
        __attribute__((noinline)) int between(int (*f)(int), int n) { MINE int mine = n; int r = f(n) + 1; return r + mine; }
        """;

    private const string Program =
        """
        extern "C" int between(int (*)(int), int);
        extern "C" int exceptions_alive(void);
        static int f(int n) { if (n > 2) throw n; return n; }
        extern "C" int check() {
          if (between(f, 2) != 5) return 1;
          for (int i = 3; i < 1000; i++)
            try { between(f, i); return 2; } catch (int e) { if (e != i) return 3; }
          return exceptions_alive();
        }
        """;

    private static IR.Module Object(string mine, params string[] options) => MachineCodeObject.Read(
        Clang.Run(Between.Replace("MINE", mine), "between.c", ["-O2", "-fno-pic", .. options], Clang.TripleAArch64), "between.o");

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AnExceptionPassesMachineCode(AddressModel model)
    {
        using var program = MachineCodeProgram.Build([.. ExceptionRuntime.Modules(Program), Object("")], model);
        Assert.Equal(0, program.Call<int>("check"));
    }

    /// <summary>What it would destroy would not be: what an exception enters it by is a table, and it has no function there.</summary>
    [Fact]
    public void MachineCodeThatWouldDestroySomethingIsRefused()
    {
        var problem = Assert.Throws<LinkException>(
            () => MachineCodeProgram.Build([.. ExceptionRuntime.Modules(Program), Object("__attribute__((cleanup(destroy)))", "-fexceptions")]).Dispose());

        // (of the variable that has its personality's address there may be one in each object)
        Assert.Contains("between.o: the section .group", problem.Message, StringComparison.Ordinal);
    }
}
