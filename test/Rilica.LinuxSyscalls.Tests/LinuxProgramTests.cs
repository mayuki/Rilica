using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What the other tests rely on when a program does not do as they expect.</summary>
public sealed class LinuxProgramTests
{
    private const string Source =
        """
        static volatile int is_there, is_over;
        static volatile char *page;
        int is_waiting(void) { return is_there; }
        void end(void) { is_over = 1; }

        long wait_for_end(void)
        {
            page = map(4096);
            page[0] = 7;
            is_there = 1;
            while (!is_over) if (page[0] != 7) return -1;
            return page[0];
        }

        void _start_c(long *arguments) { CALL(94, wait_for_end(), 0, 0, 0, 0); }
        """;

    /// <summary>
    /// A test fails when its program has not ended in time, and disposes of it as any test does. The program goes on, since
    /// nothing stops a thread of .NET. If its memory were gone, it would take the whole test run with it.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Isolated, true)]
    [InlineData(AddressModel.Isolated, false)]
    [InlineData(AddressModel.Host, true)]
    [InlineData(AddressModel.Host, false)]
    public void AProgramThatIsDisposedOfAsItRunsKeepsItsMemory(AddressModel model, bool isStarted)
    {
        var program = LinuxProgram.BuildFreestanding(Source, model);
        long result = 0;
        var error = default(Exception);
        var thread = new Thread(() => error = Record.Exception(() => { result = isStarted ? program.Run() : program.Call<long>("wait_for_end"); })) { IsBackground = true };
        thread.Start();
        Assert.True(SpinWait.SpinUntil(() => program.Call<int>("is_waiting") != 0, TimeSpan.FromSeconds(30)));

        program.Dispose();
        Assert.False(program.IsDisposed);
        Assert.False(thread.Join(50));
        program.Call<object?>("end");
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(error);
        Assert.Equal(7, result);

        // Once nobody is in it, it is given back
        program.Dispose();
        Assert.True(program.IsDisposed);
    }
}
