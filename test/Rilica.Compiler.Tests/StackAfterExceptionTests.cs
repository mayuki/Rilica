using Rilica.Runtime;
using Rilica.TestSupport;
using Xunit;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The stack of a program with a memory of its own after an exception that left the program: the functions that it passed
/// gave nothing back, and whoever caught it calls the program again.
/// </summary>
public sealed class StackAfterExceptionTests
{
    private const string Failing =
        """
        __attribute__((noinline)) static void fill(volatile char *p, long n) { for (long i = 0; i < n; i++) p[i] = (char)n; }
        __attribute__((noinline)) static long deeper(long n) {
            volatile char room[4096];
            fill(room, sizeof room);
            if (n == 0) __builtin_trap();
            return deeper(n - 1) + room[n];
        }
        long fail(long n) { return deeper(n); }
        void fail_with_nothing(long n) { deeper(n); }
        long top(void) { return (long)__builtin_frame_address(0); }
        """;

    private static CompiledProgram Build(string source, StateMode state) =>
        CompiledProgram.Build(source, new() { Compile = options => options.StateMode = state });

    [Theory]
    [InlineData(StateMode.Static)]
    [InlineData(StateMode.Instance)]
    public void TheStackIsWhereItWasWhenACallFailed(StateMode state)
    {
        using var program = Build(Failing, state);
        long top = program.Call<long>("top");
        Assert.Throws<TrapException>(() => program.Call("fail", 0L));
        Assert.Equal(top, program.Call<long>("top"));
        Assert.Throws<TrapException>(() => program.Call("fail_with_nothing", 5L));
        Assert.Equal(top, program.Call<long>("top"));
    }

    [Fact]
    public void AProgramCanFailMoreOftenThanItsStackHasRoomFor()
    {
        // (the stack has 1 MiB, and each call takes 8 KiB of it)
        using var program = Build(Failing, StateMode.Static);
        for (int i = 0; i < 1_000; i++)
        {
            Assert.Throws<TrapException>(() => program.Call("fail", 1L));
        }
    }

    [Theory]
    [InlineData(StateMode.Static)]
    [InlineData(StateMode.Instance)]
    public void ACallOfTheHostsThatFailsLeavesTheVariablesOfItsCallerAlone(StateMode state)
    {
        using var program = Build(
            Failing +
            """

            __attribute__((import_module("host"), import_name("try_it"))) extern long try_it(void);
            long outer(void) {
                volatile char mine[4096];
                fill(mine, sizeof mine);
                long before = top(), failed = try_it(), wrong = before != top();
                fill(mine, 77);
                for (int i = 0; i < 4096; i++) wrong += mine[i] != (i < 77 ? 77 : (char)4096);
                return failed * 1000 + wrong;
            }
            """,
            state);
        s_program = program;
        program.BindImport("host", "try_it", typeof(StackAfterExceptionTests).GetMethod(state == StateMode.Static ? nameof(TryIt) : nameof(TryItOn))!);
        Assert.Equal(1000L, program.Call<long>("outer"));
    }

    private static CompiledProgram? s_program;

    public static long TryItOn(object state) => TryIt();

    public static long TryIt()
    {
        try
        {
            s_program!.Call("fail", 2L);
            return 0;
        }
        catch (TrapException)
        {
            return 1;
        }
    }

    [Theory]
    [InlineData(StateMode.Static)]
    [InlineData(StateMode.Instance)]
    public void AFunctionThatTakesStackForItsCallerKeepsIt(StateMode state)
    {
        // What a host asks to have room on the program's stack for what it passes, and gives back itself
        using var program = Build(
            Failing +
            """

            long stack_take(long size) {
                long v;
                __asm__ volatile("global.get __stack_pointer\n\tlocal.set %0" : "=r"(v));
                v -= size;
                __asm__ volatile("local.get %0\n\tglobal.set __stack_pointer" : : "r"(v) : "memory");
                return v;
            }
            """,
            state);
        long top = program.Call<long>("top");
        Assert.Equal(top - 64, program.Call<long>("stack_take", 64L));
        Assert.Equal(top - 64, program.Call<long>("top"));
        Assert.Throws<TrapException>(() => program.Call("fail", 0L));
        Assert.Equal(top - 64, program.Call<long>("top"));
        Assert.Equal(top, program.Call<long>("stack_take", -64L));
    }

    [Theory]
    [InlineData(StateMode.Static)]
    [InlineData(StateMode.Instance)]
    public void SoDoesOneOfAProgramThatThrows(StateMode state)
    {
        // (its exports have a landing pad around them, which is not to have the stack pointer back where nothing was thrown)
        using var program = CompiledProgram.Build(
            ExceptionRuntime.Modules(
                """
                long stack(void) __asm__("rilica.global.get.__stack_pointer");
                void set_stack(long) __asm__("rilica.global.set.__stack_pointer");
                extern "C" long stack_take(long size) { set_stack(stack() - size); return stack(); }
                extern "C" long top(void) { return stack(); }
                __attribute__((noinline)) static void fill(volatile char *p, long n) { for (long i = 0; i < n; i++) p[i] = (char)n; }
                extern "C" long fail(long n) { volatile char room[4096]; fill(room, sizeof room); if (n == 0) throw 1; return fail(n - 1) + room[n]; }
                """),
            new() { Compile = options => options.StateMode = state });
        long top = program.Call<long>("top");
        Assert.Equal(top - 64, program.Call<long>("stack_take", 64L));
        Assert.Equal(top - 64, program.Call<long>("top"));
        Assert.Throws<UnwindException>(() => program.Call("fail", 3L));
        Assert.Equal(top - 64, program.Call<long>("top"));
        Assert.Equal(top, program.Call<long>("stack_take", -64L));
        Assert.Equal(top, program.Call<long>("top"));
    }
}
