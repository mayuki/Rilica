using System.Reflection;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Atomic accesses to more than 8 bytes: a pointer with a counter beside it, <c>_Atomic __int128</c>. .NET has nothing that
/// reads or changes so many in one step, and an access in two halves, between which another thread writes, gives a value that
/// was never there. So a program that several threads run is not compiled with one.
/// </summary>
public class WideAtomicTests
{
    private const string Header =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
        target triple = "aarch64-unknown-linux-musl"


        """;

    private static CompiledProgram Build(string ir, AddressModel model, bool atomics) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "wide.ll")], new CompiledProgram.Options
        {
            Link = options => options.AddressModel = model,
            Compile = options => options.Atomics = atomics,
        });

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void EachFunctionThatHasOneIsNamedWhereThreadsRun(AddressModel model)
    {
        (string Name, string Says, string Ir)[] functions =
        [
            ("loaded", "an atomic load of i128", "define i128 @loaded(ptr %p) { %v = load atomic i128, ptr %p acquire, align 16\n ret i128 %v }"),
            ("unordered", "an atomic load of i128", "define i128 @unordered(ptr %p) { %v = load atomic i128, ptr %p monotonic, align 16\n ret i128 %v }"),
            ("dropped", "an atomic load of i128", "define void @dropped(ptr %p) { %v = load atomic i128, ptr %p seq_cst, align 16\n ret void }"),
            ("half", "an atomic load of i128", "define i64 @half(ptr %p) { %v = load atomic i128, ptr %p seq_cst, align 16\n %h = trunc i128 %v to i64\n ret i64 %h }"),
            ("number", "an atomic load of fp128", "define fp128 @number(ptr %p) { %v = load atomic fp128, ptr %p seq_cst, align 16\n ret fp128 %v }"),
            ("wider", "an atomic load of i256", "define void @wider(ptr %p, ptr %q) { %v = load atomic i256, ptr %p seq_cst, align 32\n store i256 %v, ptr %q\n ret void }"),
            ("vector", "an atomic load of <2 x i64>", "define <2 x i64> @vector(ptr %p) { %v = load atomic <2 x i64>, ptr %p seq_cst, align 16\n ret <2 x i64> %v }"),
            ("stored", "an atomic store of i128", "define void @stored(ptr %p, i128 %v) { store atomic i128 %v, ptr %p release, align 16\n ret void }"),
            ("zeroed", "an atomic store of i128", "define void @zeroed(ptr %p) { store atomic i128 0, ptr %p monotonic, align 16\n ret void }"),
            ("exchanged", "cmpxchg of i128", "define i1 @exchanged(ptr %p, i128 %a, i128 %b) { %r = cmpxchg ptr %p, i128 %a, i128 %b seq_cst seq_cst\n %s = extractvalue { i128, i1 } %r, 1\n ret i1 %s }"),
            ("added", "atomicrmw Add of i128", "define i128 @added(ptr %p, i128 %v) { %r = atomicrmw add ptr %p, i128 %v seq_cst\n ret i128 %r }"),
        ];

        // (what is no more than 8 bytes, and what is no atomic access)
        const string Fine =
            """
            define i64 @word(ptr %p) { %v = load atomic i64, ptr %p seq_cst, align 8
             ret i64 %v }
            define i128 @plain(ptr %p) { %v = load i128, ptr %p, align 16
             ret i128 %v }
            define <2 x i32> @pair(ptr %p) { %v = load atomic <2 x i32>, ptr %p seq_cst, align 8
             ret <2 x i32> %v }
            """;

        string ir = string.Join("\n", functions.Select(function => function.Ir)) + "\n" + Fine;
        var error = Assert.Throws<CompileException>(() => Build(ir, model, atomics: true));
        Assert.All(functions, function =>
        {
            var problem = Assert.Single(error.Problems, problem => problem.Function == function.Name);
            Assert.StartsWith(function.Says + " is not supported", problem.Message);
            Assert.Contains(".NET has nothing", problem.Message);
            Assert.Contains("A lock in the program", problem.Message);

            // (those that read and write are refused for one thread as well)
            Assert.Equal(function.Says.StartsWith("an atomic"), problem.Message.EndsWith("without --atomics"));
        });
        Assert.Equal(functions.Length, error.Problems.Count);
    }

    [Fact]
    public void AStructureOfAPointerAndACounterIsSuchAValue()
    {
        // As a list without a lock is written in C
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            typedef struct { void *first; long changes; } head;
            _Atomic head free_ones;
            void *first(void) { head now = __c11_atomic_load(&free_ones, __ATOMIC_ACQUIRE); return now.first; }
            void set(void *first, long changes) { __c11_atomic_store(&free_ones, ((head){ first, changes }), __ATOMIC_RELEASE); }
            """,
            new CompiledProgram.Options
            {
                Triple = Clang.TripleAArch64,
                Link = options => options.AddressModel = AddressModel.Host,
            }));

        Assert.Contains(error.Problems, p => p.Function == "first" && p.Message.Contains("an atomic load of i128") && p.Message.EndsWith("with --address-model isolated"));
        Assert.Contains(error.Problems, p => p.Function == "set" && p.Message.Contains("an atomic store of i128"));
    }

    /// <summary>
    /// Rust's library has a function that prints an atomic number of 128 bits, which comes into every program with others of its
    /// object. What nothing calls, exports or has the address of is not run.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void OneInAFunctionThatNothingUsesIsNoError(AddressModel model)
    {
        const string Load = "(ptr %p) { %v = load atomic i128, ptr %p seq_cst, align 16\n %h = trunc i128 %v to i64\n ret i64 %h }\n";
        const string Unused =
            "define internal i64 @unused" + Load +
            "define internal void @unused_store(ptr %p) { store atomic i128 0, ptr %p seq_cst, align 16\n ret void }\n" +
            "define i32 @seven() { ret i32 7 }\n";
        using (var program = Build(Unused, model, atomics: true))
        {
            Assert.Equal(7, program.Call("seven"));

            // (and were it run after all, it would end the program and not read in halves)
            foreach (string name in (string[])["unused", "unused_store"])
            {
                var method = program.Type("F0").GetMethod(name)!;
                Assert.IsType<Runtime.TrapException>(Assert.Throws<TargetInvocationException>(() => method.Invoke(null, [0L])).InnerException);
            }
        }

        var error = Assert.Throws<CompileException>(() => Build(
            Unused +
            "define internal i64 @called" + Load +
            "define i64 @calls(ptr %p) { %v = call i64 @called(ptr %p)\n ret i64 %v }\n" +
            "define internal i64 @pointed_to" + Load +
            "@pointer = global ptr @pointed_to\n" +
            "define internal i64 @given" + Load +
            "define void @gives(ptr %to) { store ptr @given, ptr %to\n ret void }\n" +
            "define i64 @exported" + Load,
            model,
            atomics: true));
        Assert.Equal(["called", "exported", "given", "pointed_to"], error.Problems.Select(static problem => problem.Function).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void OneThreadReadsAndWritesSuchAValueAsAnyOther()
    {
        using var program = Build(
            """
            @value = global i128 0, align 16
            define i64 @turned(i64 %a, i64 %b)
            {
              %low = zext i64 %a to i128
              %wide = zext i64 %b to i128
              %high = shl i128 %wide, 64
              %both = or i128 %low, %high
              store atomic i128 %both, ptr @value seq_cst, align 16
              %back = load atomic i128, ptr @value seq_cst, align 16
              %upper = lshr i128 %back, 64
              %first = trunc i128 %upper to i64
              %second = trunc i128 %back to i64
              %result = sub i64 %first, %second
              ret i64 %result
            }
            """,
            AddressModel.Isolated,
            atomics: false);

        Assert.Equal(58L, program.Call("turned", 42L, 100L));
    }
}
