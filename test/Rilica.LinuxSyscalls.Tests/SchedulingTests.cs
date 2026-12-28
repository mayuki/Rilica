using System.Diagnostics;
using Rilica.Linker;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// What a program asks of the system that it runs on, and of its share of that: the memory there is, how it is given processors, who
/// it is, and what limits it has.
/// </summary>
public abstract class SchedulingTests(AddressModel model)
{
    private const string Calls =
        """
        struct system { long up; unsigned long loads[3], total, free, shared, buffers, total_swap, free_swap; unsigned short processes, pad; unsigned long total_high, free_high; unsigned unit; };
        static struct system s;
        static long priority(void) { return 20 - CALL(141, 0, 0, 0, 0, 0); }
        static long set_priority(long to) { return CALL(140, 0, 0, to, 0, 0); }
        static long schedule(long who, long policy, int given) { return CALL(119, who, policy, &given, 0, 0); }

        """;

    private LinuxProgram Build(string source) => LinuxProgram.BuildFreestanding($"#define NOWHERE {LinuxProgram.NoAddress(model)}L\n" + Calls + source, model);

    [Fact]
    public void TellsTheMemoryOfTheMachine()
    {
        using var program = Build(
            """
            long total(void) { return CALL(179, &s, 0, 0, 0, 0) || s.free * s.unit > s.total * s.unit || s.processes == 0 || s.up < 0 ? -1 : s.total * s.unit; }
            long nowhere(void) { return CALL(179, NOWHERE, 0, 0, 0, 0); }
            """);
        long total = program.Call<long>("total");
        if (model == AddressModel.Isolated)
        {
            // What a program has a memory of its own for is all that there is
            Assert.Equal(program.Program.Memory.Maximum, total);
        }
        else
        {
            // (.NET says less where the process may not have all of it, as in a container)
            Assert.InRange(total, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, 1L << 50);
        }

        Assert.Equal(-14, program.Call<long>("nowhere"));
    }

    [Fact]
    public void TellsForHowLongTheSystemRunsByTheClockOfTheHost()
    {
        using var program = Build("long up(void) { return CALL(179, &s, 0, 0, 0, 0) ? -1 : s.up * 1000 + s.processes; }");
        var time = new LaterTime();
        program.Host.TimeProvider = time;
        Assert.Equal(1, program.Call<long>("up"));
        time.Seconds = 90;
        Assert.Equal(90_001, program.Call<long>("up"));

        // As a part of a process it is told of the system's own
        program.Host.TimeProvider = TimeProvider.System;
        program.Host.TakeSurroundings();
        Assert.InRange(program.Call<long>("up"), 1002, long.MaxValue);
    }

    private sealed class LaterTime : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public void HasAPriorityOfItsOwnThatItCanOnlyLower()
    {
        using var program = Build(
            """
            long check(void)
            {
                if (priority() != 0 || set_priority(0) || set_priority(5) || priority() != 5 || set_priority(4) != -13 || priority() != 5) return 1;
                if (set_priority(100) || priority() != 19 || set_priority(-100) != -13) return 2;
                if (CALL(141, 3, 0, 0, 0, 0) != -22 || CALL(140, -1, 0, 0, 0, 0) != -22 || CALL(141, 0, 999999999, 0, 0, 0) != -3 || CALL(140, 0, -1, 0, 0, 0) != -3) return 3;

                // Its group and its user have no other process
                return CALL(141, 1, 0, 0, 0, 0) != 1 || CALL(141, 2, 0, 0, 0, 0) != 1 || CALL(141, 2, 12345, 0, 0, 0) != -3;
            }
            """);
        var before = Process.GetCurrentProcess().PriorityClass;
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal(before, Process.GetCurrentProcess().PriorityClass);
    }

    [Fact]
    public async Task HasThatOfItsThreadAsAPartOfAProcess()
    {
        using var program = Build(
            """
            long lower(void) { long before = priority(); return set_priority(before + 1) ? -1 : priority() - before; }
            """);
        program.Host.TakeSurroundings();

        // (a thread that is not for others to use after this)
        Assert.Equal(1, await OwnThread.Run(() =>
        {
            Assert.SkipWhen(OperatingSystem.IsLinux() && NiceOf() > 18, "There is no lower priority.");
            long result = program.Call<long>("lower");
            Assert.True(!OperatingSystem.IsLinux() || NiceOf() > 0);
            return result;
        }));

        static int NiceOf() => int.Parse(File.ReadAllText("/proc/thread-self/stat").Split(") ")[^1].Split(' ')[16]);
    }

    [Fact]
    public void IsScheduledAsAnyOther()
    {
        using var program = Build(
            """
            long check(void)
            {
                int given = 7;
                long time[2] = { -1, -1 };
                if (CALL(120, 0, 0, 0, 0, 0) != 0 || CALL(121, 0, &given, 0, 0, 0) || given != 0 || schedule(0, 0, 0) || CALL(118, 0, &given, 0, 0, 0)) return 1;
                if (schedule(0, 1, 1) != -1 || schedule(0, 2, 99) != -1 || schedule(0, 3, 0) != -1) return 2;
                if (schedule(0, 0, 1) != -22 || schedule(0, 1, 0) != -22 || schedule(0, 1, 100) != -22 || schedule(0, 4, 0) != -22 || schedule(-1, 0, 0) != -22) return 3;
                if (CALL(120, -1, 0, 0, 0, 0) != -22 || CALL(120, 999999999, 0, 0, 0, 0) != -3 || CALL(121, 0, 0, 0, 0, 0) != -22 || CALL(119, 0, 0, 0, 0, 0) != -22) return 4;
                if (CALL(125, 1, 0, 0, 0, 0) != 99 || CALL(126, 2, 0, 0, 0, 0) != 1 || CALL(125, 0, 0, 0, 0, 0) || CALL(126, 3, 0, 0, 0, 0) || CALL(125, 4, 0, 0, 0, 0) != -22) return 5;
                return CALL(127, 0, time, 0, 0, 0) || time[0] != 0 || time[1] < 0 || CALL(127, -1, time, 0, 0, 0) != -22;
            }
            long processor(void) { unsigned one = 77, node = 77; return CALL(168, &one, &node, 0, 0, 0) || node || CALL(168, 0, 0, 0, 0, 0) ? -1 : one; }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.InRange(program.Call<long>("processor"), 0, model == AddressModel.Isolated ? 0 : Environment.ProcessorCount - 1);
    }

    /// <summary>What the barrier does cannot be seen by a test, but that a program which asks for one finds it.</summary>
    [Fact]
    public void HasABarrierForAllThreads()
    {
        using var program = Build(
            """
            static long barrier(long command, long flags) { return CALL(283, command, flags, 0, 0, 0); }
            long check(void) { return barrier(0, 0) != (8 | 16) || barrier(16, 0) || barrier(8, 0) || barrier(8, 1) != -22 || barrier(1, 0) != -22; }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void KnowsWhoItIs()
    {
        using var program = Build(
            """
            static unsigned id[3];
            long user(void) { return CALL(148, &id[0], &id[1], &id[2], 0, 0) || id[1] != id[2] || CALL(174, 0, 0, 0, 0, 0) != id[0] || CALL(175, 0, 0, 0, 0, 0) != id[1] ? -1 : id[0]; }
            long group(void) { return CALL(150, &id[0], &id[1], &id[2], 0, 0) || id[1] != id[2] || CALL(176, 0, 0, 0, 0, 0) != id[0] || CALL(177, 0, 0, 0, 0, 0) != id[1] ? -1 : id[0]; }
            long nowhere(void) { return CALL(148, NOWHERE, &id[1], &id[2], 0, 0); }
            """);
        Assert.Equal((1000, 1000, -14), (program.Call<long>("user"), program.Call<long>("group"), program.Call<long>("nowhere")));
    }

    [Fact]
    public void KeepsTheLimitOfWhatIsLeftWhenItFails()
    {
        using var program = Build(
            """
            static unsigned long now[2], none[2], some[2] = { 5, 10 }, more[2] = { 5, 11 };
            static long limit(long which, unsigned long *to, unsigned long *before) { return CALL(261, 0, which, to, before, 0); }
            long check(void)
            {
                if (limit(4, some, 0) || limit(4, 0, now) || now[0] != 5 || now[1] != 10 || limit(4, more, 0) != -1) return 1;
                if (limit(4, none, now) || now[0] != 5 || limit(4, 0, now) || now[0] || now[1] || limit(4, some, 0) != -1) return 2;

                // Any limit may stay as it is, and that is all that can be done with the others
                return limit(3, 0, now) || limit(3, now, 0) || limit(9, 0, now) || limit(9, now, 0) || limit(9, some, 0) != -1;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void AreCalledByTheFunctionsOfTheLibrary()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <pthread.h>
            #include <sched.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <sys/resource.h>
            #include <sys/sysinfo.h>
            #include <time.h>
            #include <unistd.h>
            int main(void)
            {
                struct sysinfo s;
                struct sched_param given;
                struct rlimit none = { 0, 0 };
                struct timespec time;
                double loads[3] = { -1, -1, -1 };
                uid_t user[3];
                int policy;
                if (sysinfo(&s) || sysconf(_SC_PHYS_PAGES) != s.totalram * s.mem_unit / sysconf(_SC_PAGESIZE) || sysconf(_SC_AVPHYS_PAGES) <= 0 || get_phys_pages() <= 0) return 1;
                if (getloadavg(loads, 3) != 3 || loads[0] < 0 || loads[2] < 0) return 2;
                errno = 0;
                if (nice(3) != 3 || getpriority(PRIO_PROCESS, 0) != 3 || setpriority(PRIO_PROCESS, 0, 4) || errno || nice(-1) != -1 || errno != EPERM && errno != EACCES) return 3;
                if (getresuid(&user[0], &user[1], &user[2]) || user[2] != geteuid() || sched_getcpu() < 0 || setrlimit(RLIMIT_CORE, &none)) return 4;
                if (pthread_getschedparam(pthread_self(), &policy, &given) || policy != SCHED_OTHER || given.sched_priority) return 5;
                if (pthread_setschedparam(pthread_self(), policy, &given) || pthread_setschedprio(pthread_self(), 0)) return 6;
                given.sched_priority = sched_get_priority_min(SCHED_FIFO);
                if (pthread_setschedparam(pthread_self(), SCHED_FIFO, &given) != EPERM) return 7;
                return sched_rr_get_interval(0, &time) ? 8 : 0;
            }
            """, model);
        Assert.Equal(0, program.Run());
        Assert.Empty(program.Logged);
        Assert.Empty(program.Warnings);
    }
}

public sealed class IsolatedSchedulingTests() : SchedulingTests(AddressModel.Isolated);

public sealed class HostAddressSchedulingTests() : SchedulingTests(AddressModel.Host)
{
    /// <summary>A thread of the program is one of the system's, which another thread names by the program's number.</summary>
    /// <param name="isPartOfTheProcess">Whether it asks the system, or has a priority by which nothing is done.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HasThreadsWithPrioritiesOfTheirOwn(bool isPartOfTheProcess)
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #define _GNU_SOURCE
            #include <pthread.h>
            #include <sys/resource.h>
            #include <unistd.h>
            static pthread_barrier_t barrier;
            static int number, before, after;
            static void *run(void *argument)
            {
                number = gettid();
                pthread_barrier_wait(&barrier);
                pthread_barrier_wait(&barrier);
                after = getpriority(PRIO_PROCESS, 0);
                return 0;
            }
            int main(void)
            {
                pthread_t thread;
                struct sched_param given;
                int policy;
                pthread_barrier_init(&barrier, 0, 2);
                if (pthread_create(&thread, 0, run, 0) || pthread_getschedparam(thread, &policy, &given) || policy) return 101;
                pthread_barrier_wait(&barrier);
                before = getpriority(PRIO_PROCESS, 0);
                if (getpriority(PRIO_PROCESS, number) != before || setpriority(PRIO_PROCESS, number, before + 2)) return 102;
                pthread_barrier_wait(&barrier);
                pthread_join(thread, 0);
                return after == before + 2 ? getpriority(PRIO_PROCESS, 0) - before : 103;
            }
            """, AddressModel.Host);
        if (isPartOfTheProcess)
        {
            program.Host.TakeSurroundings();
        }

        // On Linux a thread has one of its own. (Elsewhere it is the process's, and here that of the part of it that the program is)
        Assert.Equal(OperatingSystem.IsLinux() && isPartOfTheProcess ? 0 : 2, await OwnThread.Run(program.Run));
    }
}
