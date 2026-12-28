namespace Rilica.Cli.Tests;

// What a program that is all of its process has of the system's: how it is given processors, its limits, and the memory there is.
public sealed partial class ExecutableTests
{
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void HandsOnItsPriorityAndItsLimits(string model)
    {
        const string Source =
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <sys/resource.h>
            #include <unistd.h>
            int main(void)
            {
                struct rlimit none = { 0, 0 }, now;
                char command[100];
                int before = getpriority(PRIO_PROCESS, 0);
                printf("%d", setrlimit(RLIMIT_CORE, &none));
                printf(" %d %d\n", getrlimit(RLIMIT_CORE, &now), now.rlim_cur == 0 && now.rlim_max == 0);
                printf("%d", setpriority(PRIO_PROCESS, getpid(), before + 2));
                printf(" %d\n", getpriority(PRIO_PROCESS, 0) - before);
                fflush(stdout);
                snprintf(command, sizeof command, "test $(ulimit -Hc) = 0 && test $(ps -o nice= -p $$) = %d && echo both", before + 2);
                return system(command);
            }
            """;
        CheckProcesses(model, Source, "", """
            0 0 1
            0 2
            both
            """);
    }

    /// <summary>
    /// A thread's number is none of the system's, which may have it for a thread of .NET's or for another process: one that is
    /// over is nobody. (It may be there for a moment after another has waited for its end, on Linux too.)
    /// </summary>
    [Fact]
    public void LeavesOthersAloneThatHaveTheNumberOfAThreadThatIsOver()
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <pthread.h>
            #include <stdio.h>
            #include <sys/resource.h>
            #include <unistd.h>
            enum { COUNT = 30 };
            static pthread_barrier_t all;
            static int numbers[COUNT];
            static void *run(void *number)
            {
                *(int *)number = gettid();
                pthread_barrier_wait(&all);
                return 0;
            }
            static int is_there(int number)
            {
                errno = 0;
                return getpriority(PRIO_PROCESS, number) != -1 || errno != ESRCH;
            }
            int main(void)
            {
                pthread_t threads[COUNT];
                int found = 0, set = 0, waits = 0, own = getpriority(PRIO_PROCESS, 0);
                pthread_barrier_init(&all, 0, COUNT);
                for (int i = 0; i < COUNT; i++) if (pthread_create(&threads[i], 0, run, &numbers[i])) return 1;
                for (int i = 0; i < COUNT; i++) pthread_join(threads[i], 0);
                for (int i = 0; i < COUNT; i++)
                {
                    while (is_there(numbers[i]) && waits++ < 10000) usleep(1000);
                    found += is_there(numbers[i]);
                    errno = 0;
                    set += setpriority(PRIO_PROCESS, numbers[i], own) != -1 || errno != ESRCH;
                }
                printf("%d %d %d\n", found, set, getpriority(PRIO_PROCESS, getpid()) == own);
                return 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        var (code, output, error) = Run();
        Assert.Equal(("0 0 1\n", "", 0), (output, error, code));
    }

    /// <summary>The lowest is 19 on Linux and 20 on macOS, and no ordinary program comes back from it.</summary>
    [Fact]
    public void StaysAtTheLowestPriority()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no command that starts a program with a priority.");
        const string Source =
            """
            #include <stdio.h>
            #include <sys/resource.h>
            #include <unistd.h>
            int main(void)
            {
                printf("%d", getpriority(PRIO_PROCESS, 0));
                printf(" %d", setpriority(PRIO_PROCESS, 0, 19));
                printf(" %d", setpriority(PRIO_PROCESS, 0, 20));
                printf(" %d", nice(5));
                printf(" %d\n", getpriority(PRIO_PROCESS, 0));
                return 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        var (code, output, error) = RunCommand("nice", "", "-n", "40", Dotnet, At("program.dll"));
        Assert.Equal(("19 0 0 19 19\n", "", 0), (output, error, code));
    }

    /// <summary>Windows has six priorities, for processes alone. A program finds the number that it has said, and may go back.</summary>
    [Fact]
    public void HasAPriorityOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Elsewhere an ordinary user may only go one way.");
        const string Source =
            """
            #include <stdio.h>
            #include <sys/resource.h>
            #include <unistd.h>
            int main(void)
            {
                for (int i = 20; i >= -22; i -= 7)
                {
                    int result = setpriority(PRIO_PROCESS, 0, i);
                    printf("%d %d\n", result, getpriority(PRIO_PROCESS, getpid()));
                }
                printf("%d\n", nice(20));
                return 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        var (code, output, error) = Run();
        Assert.Equal(("0 19\n0 13\n0 6\n0 -1\n0 -8\n0 -15\n0 -20\n0\n", "", 0), (output, error, code));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void KnowsTheMemoryThatThereIs(string model)
    {
        const string Source =
            """
            #include <stdio.h>
            #include <sys/sysinfo.h>
            #include <unistd.h>
            int main(void)
            {
                struct sysinfo s;
                printf("%d %lld %d\n", sysinfo(&s), (long long)sysconf(_SC_PHYS_PAGES) * sysconf(_SC_PAGESIZE), s.uptime > 0 && s.procs > 1 && sysconf(_SC_AVPHYS_PAGES) > 0);
                return 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable", "--address-model", model));
        var (code, output, error) = Run();
        Assert.Equal(("", 0), (error, code));
        string[] told = output.Split(' ');
        Assert.Equal(("0", "1\n"), (told[0], told[2]));

        // (.NET says less where the process may not have all of it, as in a container. A program with a memory of its own has no more
        // than that may grow to)
        long least = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        Assert.InRange(long.Parse(told[1]), model == "host" ? least : Math.Min(least, 1L << 28), 1L << 50);
    }
}
