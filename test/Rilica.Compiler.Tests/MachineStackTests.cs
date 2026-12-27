using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The stack that code has which was machine code (<c>rilica.machine.stack.enter</c>, <c>rilica.machine.stack</c>,
/// <c>rilica.machine.stack.set</c>), asked for by C here. That such code works on it is checked where it is translated.
/// </summary>
public class MachineStackTests
{
    private const string Heading =
        """
        long enter(void) __asm__("rilica.machine.stack.enter");
        long position(void) __asm__("rilica.machine.stack");
        void set(long) __asm__("rilica.machine.stack.set");
        #define NOINLINE __attribute__((noinline))

        """;

    public static TheoryData<AddressModel, StateMode> Models => new()
    {
        { AddressModel.Isolated, StateMode.Static },
        { AddressModel.Isolated, StateMode.Instance },
        { AddressModel.Host, StateMode.Static },
        { AddressModel.Host, StateMode.Instance },
    };

    private static CompiledProgram Build(string source, AddressModel model, StateMode mode = StateMode.Static, string[]? options = null) =>
        CompiledProgram.Build(Heading + source, new CompiledProgram.Options
        {
            ClangOptions = options ?? ["-O1"],
            Triple = Clang.TripleAArch64,
            Link = link => link.AddressModel = model,
            Compile = compile => compile.StateMode = mode,
        });

    [Theory]
    [MemberData(nameof(Models))]
    public void ACalledFunctionFindsWhatItsCallerPutThere(AddressModel model, StateMode mode)
    {
        using var program = Build(
            """
            // (without variables of its own in memory: what it writes below the position is all there is)
            NOINLINE void pushes(void)
            {
                long *at = (long *)position();
                at[-1] = at[0] * 2 + at[1];
                set((long)(at - 2));
            }

            long calls(long a, long b)
            {
                long *at = (long *)enter() - 2;
                at[0] = a;
                at[1] = b;
                set((long)at);
                pushes();
                return position() == (long)(at - 2) ? at[-1] : -1;
            }
            """,
            model, mode);
        Assert.Equal(27, program.Call<long>("calls", 10L, 7L));
        Assert.Equal(27, program.Call<long>("calls", 10L, 7L));
    }

    /// <summary>On a processor the frame of the caller is there, whatever it has.</summary>
    [Theory]
    [MemberData(nameof(Models))]
    public void AFunctionMayReadMoreThanItsCallerPutThere(AddressModel model, StateMode mode)
    {
        using var program = Build(
            """
            long reads(void)
            {
                volatile long *at = (long *)enter();
                for (int i = 0; i < 64; i++)
                    at[i];
                return 1;
            }
            """,
            model, mode);
        Assert.Equal(1, program.Call<long>("reads"));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void AFunctionThatEntersGivesBackWhatItTook(AddressModel model, StateMode mode)
    {
        using var program = Build(
            """
            NOINLINE long inner(void)
            {
                long at = enter();
                set(at - 4096);
                return at;
            }

            long outer(void)
            {
                long at = enter();
                set(at - 64);
                long first = inner(), second = inner();
                return first <= at - 64 && first == second && position() == at - 64;
            }

            // (which returns from more than one place)
            long either(long a)
            {
                long at = enter();
                if (a > 5)
                {
                    set(at - 32);
                    return at;
                }

                set(at - 16);
                return at + inner() * 0;
            }

            void nothing(void) { set(enter() - 128); }
            """,
            model, mode);
        Assert.Equal(1, program.Call<long>("outer"));
        long at = program.Call<long>("either", 1L);
        Assert.Equal(0, at % 16);
        program.Call<object?>("nothing");
        Assert.Equal(at, program.Call<long>("either", 9L));
        Assert.Equal(at, program.Call<long>("either", 1L));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void TheVariablesOfAFunctionAreNotOnIt(AddressModel model)
    {
        using var program = Build(
            """
            NOINLINE void fill(char *from, char *to) { while (from < to) *from++ = 0x55; }

            long keeps(long a, int size)
            {
                char *at = (char *)enter();
                volatile long room[20], other[size];
                for (int i = 0; i < 20; i++) room[i] = a + i;
                for (int i = 0; i < size; i++) other[i] = a - i;
                fill(at - 512, at);
                long sum = 0;
                for (int i = 0; i < 20; i++) sum += room[i];
                for (int i = 0; i < size; i++) sum += other[i];
                return sum;
            }

            // (calls nothing)
            long alone(long a)
            {
                long *at = (long *)enter();
                volatile long room[4] = { a, a, a, a };
                for (int i = 1; i <= 16; i++) ((volatile long *)at)[-i] = -1;
                return room[0] + room[1] + room[2] + room[3];
            }
            """,
            model);
        Assert.Equal((20 * 100) + 190, program.Call<long>("keeps", 100L, 0));
        Assert.Equal(12, program.Call<long>("alone", 3L));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AJumpGivesItBack(AddressModel model)
    {
        using var program = Build(
            """
            int setjmp(long *) __attribute__((returns_twice));
            _Noreturn void longjmp(long *, int);
            static long place[64];

            NOINLINE void leaves(int depth)
            {
                set(enter() - 256);
                if (depth) leaves(depth - 1);
                longjmp(place, 5);
            }

            long comes_back(void)
            {
                long at = position();
                int value = setjmp(place);
                if (!value) leaves(3);
                return value == 5 && position() == at;
            }

            long calls(void) { set(enter() - 64); return comes_back() + 2 * comes_back(); }
            """,
            model);
        Assert.Equal(3, program.Call<long>("calls"));
        Assert.Equal(3, program.Call<long>("calls"));
    }

    [Fact]
    public void AnExceptionThatLeavesTheProgramGivesItBack()
    {
        using var program = Build(
            """
            NOINLINE void traps(void) { set(enter() - 1024); __builtin_trap(); }
            long begins(void) { return enter(); }
            void calls(void) { set(enter() - 1024); traps(); }
            """,
            AddressModel.Host);
        long at = program.Call<long>("begins");
        for (int i = 0; i < 3; i++)
        {
            Assert.Throws<TrapException>(() => program.Call<object?>("calls"));
        }

        Assert.Equal(at, program.Call<long>("begins"));
    }

    [Fact]
    public void AThreadHasItsOwn()
    {
        using var program = Build(
            """
            long begins(long a, long size)
            {
                volatile long *at = (volatile long *)enter();
                long last = -(size / 8);
                at[-1] = a;
                at[last] = a;
                return at[-1] == a && at[last] == a ? (long)at : 0;
            }
            """,
            AddressModel.Host);
        long here = program.Call<long>("begins", 1L, (long)MachineStack.Size), there = 0;
        var thread = new Thread(() => there = program.Call<long>("begins", 2L, (long)MachineStack.Size));
        thread.Start();
        thread.Join();
        Assert.NotEqual(0, here);
        Assert.NotEqual(0, there);
        Assert.NotEqual(here, there);
        Assert.Equal(here, program.Call<long>("begins", 1L, (long)MachineStack.Size));
        Assert.Equal(OperatingSystem.IsWindows() ? 1 << 20 : 1 << 23, MachineStack.Size);
    }
}
