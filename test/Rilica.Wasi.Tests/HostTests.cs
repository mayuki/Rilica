using System.Diagnostics;
using System.Text;

namespace Rilica.Wasi.Tests;

/// <summary>The host as a program without a C library sees it: each function of WASI by itself.</summary>
public class HostTests
{
    [Fact]
    public void WritesToTheStandardStreamsAndEndsWithTheCodeOfItsExit()
    {
        using var program = WasiProgram.BuildFreestanding(
            """
            void _start(void)
            {
                print(1, "to the output\n");
                print(2, "to the error\n");
                proc_exit(7);
                print(1, "never\n");
            }

            void quiet(void) { print(1, "returned\n"); }
            """);

        Assert.Equal(7, program.Run());
        Assert.Equal("to the output\n", program.Output);
        Assert.Equal("to the error\n", program.Error);

        // A start that returns is a program that ended well
        Assert.Equal(0, program.Host.Run(() => program.Program.Call("quiet")));
    }

    [Fact]
    public void GivesTheProgramItsArgumentsAndItsEnvironment()
    {
        using var program = WasiProgram.BuildFreestanding(
            """
            static char *pointers[16];
            static char buffer[256];

            void _start(void)
            {
                u32 count, size;
                args_sizes_get(&count, &size);
                args_get(pointers, buffer);
                for (u32 i = 0; i < count; i++) { print(1, pointers[i]); print(1, "|"); }

                environ_sizes_get(&count, &size);
                environ_get(pointers, buffer);
                for (u32 i = 0; i < count; i++) { print(1, pointers[i]); print(1, ";"); }
            }
            """);
        program.Host.Arguments.AddRange(["one", "two words", "日本語"]);
        program.Host.EnvironmentVariables["HOME"] = "/home/rilica";
        program.Host.EnvironmentVariables["LANG"] = "C";

        Assert.Equal(0, program.Run());
        Assert.Equal("program|one|two words|日本語|HOME=/home/rilica;LANG=C;", program.Output);
    }

    [Fact]
    public void ReadsItsStandardInput()
    {
        using var program = WasiProgram.BuildFreestanding(
            """
            void _start(void)
            {
                char text[64];
                iovec v = { text, sizeof text - 1 };
                u32 read;
                while (fd_read(0, &v, 1, &read) == 0 && read > 0)
                {
                    for (u32 i = 0; i < read; i++) if (text[i] >= 'a' && text[i] <= 'z') text[i] -= 32;
                    text[read] = 0;
                    print(1, text);
                }
            }
            """);
        program.Host.StandardInput = new MemoryStream(Encoding.UTF8.GetBytes("shout this\n"));

        Assert.Equal(0, program.Run());
        Assert.Equal("SHOUT THIS\n", program.Output);
    }

    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; set; }

        public override DateTimeOffset GetUtcNow() => new(2026, 12, 23, 1, 2, 3, TimeSpan.Zero);

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public void ReadsTheClocksAndTheRandomBytesItsHostGives()
    {
        using var program = WasiProgram.BuildFreestanding(
            """
            u64 now(int clock) { u64 time = 0; return clock_time_get(clock, 1, &time) == 0 ? time : 0; }
            int no_such_clock(void) { u64 time; return clock_time_get(9, 1, &time); }
            u64 dice(void) { u64 value = 0; random_get(&value, sizeof value); return value; }
            """);
        var clock = new Clock { Ticks = 5000 };
        program.Host.TimeProvider = clock;
        program.Host.Random = static buffer => buffer.Fill(0x2A);

        Assert.Equal(new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.Zero).ToUnixTimeSeconds() * 1_000_000_000, program.Call<long>("now", 0));

        // The clock that only goes forward counts from when the host got it: 250 of its ticks of a millisecond
        Assert.Equal(0, program.Call<long>("now", 1));
        clock.Ticks += 250;
        Assert.Equal(250_000_000, program.Call<long>("now", 1));

        Assert.Equal((int)WasiErrno.Invalid, program.Call<int>("no_such_clock"));
        Assert.Equal(0x2A2A2A2A2A2A2A2A, program.Call<long>("dice"));
    }

    [Fact]
    public void WaitsForATimeToPass()
    {
        using var program = WasiProgram.BuildFreestanding(
            """
            // A subscription to the clock that only goes forward, for a time from now
            typedef struct { u64 userdata; u8 type; u8 pad[7]; u32 clock; u32 pad2; u64 timeout; u64 precision; u16 flags; u8 pad3[6]; } subscription;
            typedef struct { u64 userdata; u16 error; u8 type; u8 pad[5]; u64 bytes; u16 flags; u8 pad2[6]; } event;

            u64 nap(u64 nanoseconds)
            {
                subscription wanted[2] = { { 11, 0, {0}, 1, 0, nanoseconds * 4, 0, 0, {0} }, { 22, 0, {0}, 1, 0, nanoseconds, 0, 0, {0} } };
                event happened[2];
                u32 count = 0;
                if (poll_oneoff(wanted, happened, 2, &count) != 0 || count != 1 || happened[0].type != 0 || happened[0].error != 0) return 0;
                return happened[0].userdata;
            }
            """);
        var slept = new List<TimeSpan>();
        var threadSleep = program.Host.Sleep;
        program.Host.Sleep = slept.Add;

        // The shorter of the two times passes, and is the one that is told
        Assert.Equal(22, program.Call<long>("nap", 30_000_000L));
        Assert.Equal([TimeSpan.FromMilliseconds(30)], slept);

        // (the thread's sleep, which is of whole milliseconds, is no shorter than the time)
        program.Host.Sleep = threadSleep;
        long begin = Stopwatch.GetTimestamp();
        Assert.Equal(22, program.Call<long>("nap", 1_900_000L));
        Assert.True(Stopwatch.GetElapsedTime(begin) >= TimeSpan.FromMicroseconds(1900));
    }

    [Fact]
    public void ACallOutsideAHostSaysSo()
    {
        using var program = WasiProgram.BuildFreestanding("""u64 dice(void) { u64 value = 0; random_get(&value, sizeof value); return value; }""");
        var error = Assert.Throws<InvalidOperationException>(() => program.Program.Call<long>("dice"));
        Assert.Contains("WasiHost.Run", error.Message);
    }
}
