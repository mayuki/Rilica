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

        Assert.Contains("between.o: the section .gcc_except_table: landing pads", problem.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A function that Rust makes for C, as all of its <c>compiler_builtins</c> are, which no compiler gives as bitcode: an exception
    /// may not leave it, and its landing pad ends the program.
    /// </summary>
    private static string OfRust(string clauses) =>
        $$"""
        declare i32 @rust_eh_personality(...)
        declare void @stop() noreturn
        define i32 @between(ptr %f, i32 %n) personality ptr @rust_eh_personality {
          %r = invoke i32 %f(i32 %n) to label %again unwind label %pad
        again:
          %second = invoke i32 %f(i32 1) to label %done unwind label %pad
        done:
          %one = call i32 %f(i32 1)
          %s = add i32 %r, %second
          %t = add i32 %s, %one
          %u = add i32 %t, 1
          ret i32 %u
        pad:
          %l = landingpad { ptr, i32 } {{clauses}}
          call void @stop()
          unreachable
        }
        """;

    /// <summary>
    /// A function of C++ that lets no exception pass (<c>throw()</c> before C++17) has a table like that of Rust, but its pad
    /// calls the destructors of the function before it ends the program.
    /// </summary>
    [Fact]
    public void APadOfCppWithAnEmptyFilterIsRefused()
    {
        const string Source =
            """
            struct Guard { int n; ~Guard(); };
            extern "C" int between(int (*f)(int), int n) throw() { Guard guard{n}; return f(n) + 1; }
            """;
        byte[] code = Clang.Run(Source, "between.cc", ["-x", "c++", "-O2", "-std=c++14"], Clang.TripleAArch64);
        var problem = Assert.Throws<LinkException>(
            () => MachineCodeProgram.Build([.. ExceptionRuntime.Modules(Program + "extern \"C\" void _ZN5GuardD1Ev() { }"), MachineCodeObject.Read(code, "between.o")]).Dispose());
        Assert.Contains("between.o: the section .gcc_except_table: landing pads", problem.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("FF 9C 0D 01 08 0C 08 20 01 14 10 00 00 7F 00 00 00 00 00 00", true)]
    [InlineData("FF 9B 05 01 01 00 00 00 00", false)] // (the call sites end within an entry)
    public void ATableIsReadOnlyIfItIsWellFormed(string table, bool isAccepted)
    {
        var section = new ElfSection
        {
            Index = 1,
            Name = ".gcc_except_table",
            Type = ElfSectionType.ProgBits,
            Flags = ElfSectionFlags.Allocate,
            Data = Convert.FromHexString(table.Replace(" ", "", StringComparison.Ordinal)),
            Size = 0,
            Alignment = 4,
            ElementSize = 0,
            Link = 0,
            Info = 0,
        };
        Assert.Equal(isAccepted, ExceptionTable.HasOnlyEmptyFilters(section));
    }

    private const string OfRustToo = """extern "C" [[noreturn]] void stop() { __builtin_trap(); }""";

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void PadsThatOnlyEndTheProgramAreNoObstacle(AddressModel model)
    {
        // Two objects have the variable with the personality's address, of which a program has one
        byte[] rust = Clang.Run(OfRust("filter [0 x ptr] zeroinitializer"), "between.ll", ["-O2"], Clang.TripleAArch64);
        byte[] other = Clang.Run(
            OfRust("filter [0 x ptr] zeroinitializer").Replace("@between", "@other", StringComparison.Ordinal), "other.ll", ["-O2", "-ffunction-sections"], Clang.TripleAArch64);
        using var program = MachineCodeProgram.Build(
            [
                .. ExceptionRuntime.Modules(Program + OfRustToo + """extern "C" int other(int (*)(int), int); extern "C" int both() { return 10 * between(f, 1) + other(f, 2); }"""),
                MachineCodeObject.Read(rust, "between.o"),
                MachineCodeObject.Read(other, "other.o"),
            ],
            model);
        Assert.Equal(45, program.Call<int>("both"));
    }

    [Theory]
    [InlineData("cleanup")]
    [InlineData("catch ptr null")]
    [InlineData("catch ptr @stop filter [0 x ptr] zeroinitializer")]
    [InlineData("filter [1 x ptr] [ptr @rust_eh_personality]")]
    public void AnyOtherPadIsRefused(string clauses)
    {
        byte[] rust = Clang.Run(OfRust(clauses), "between.ll", ["-O2"], Clang.TripleAArch64);
        var problem = Assert.Throws<LinkException>(
            () => MachineCodeProgram.Build([.. ExceptionRuntime.Modules(Program + OfRustToo), MachineCodeObject.Read(rust, "between.o")]).Dispose());
        Assert.Contains("between.o: the section .gcc_except_table: landing pads", problem.Message, StringComparison.Ordinal);
    }
}
