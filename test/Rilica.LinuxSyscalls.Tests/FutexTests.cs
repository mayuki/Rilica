using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The waits that a program asks the kernel for itself, and not by musl's functions: Rust's standard library makes its locks, its
/// condition variables and <c>thread::park</c> of <c>FUTEX_WAIT_BITSET</c>, whose time is one of a clock.
/// </summary>
public sealed class FutexTests : IDisposable
{
    private const string Heading =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <pthread.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <sys/syscall.h>
        #include <time.h>
        #include <unistd.h>
        #define CHECK(condition) do { if (!(condition)) { printf("line %d: %s (errno %d)\n", __LINE__, #condition, errno); exit(1); } } while (0)
        enum { WAIT = 0, WAKE = 1, REQUEUE = 3, WAIT_BITSET = 9, WAKE_BITSET = 10, PRIVATE = 128, REALTIME = 256, MS = 1000000 };
        static int word;

        static long now(int clock) { struct timespec t; clock_gettime(clock, &t); return t.tv_sec * 1000000000 + t.tv_nsec; }
        static struct timespec *at(long time) { static _Thread_local struct timespec t; t.tv_sec = time / 1000000000; t.tv_nsec = time % 1000000000; return &t; }
        /* 0, or the error that it ends with */
        static int futex(int what, int value, struct timespec *time, unsigned bits) { return syscall(SYS_futex, &word, what | PRIVATE, value, time, 0, bits) < 0 ? errno : 0; }

        """;

    public FutexTests() => LinuxSyscallHost.Default = null;

    public void Dispose() => LinuxSyscallHost.Default = null;

    private static void Check(string source, AddressModel model)
    {
        using var program = LinuxProgram.BuildWithLibc(Heading + source, model);
        int code = -1;
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(() => code = program.Run()), 8 << 20) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), $"The program does not end. It said: {program.Output}");
        Assert.Null(error);
        Assert.Equal(("", "", 0), (program.Output, program.Error, code));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void WaitsUntilATimeOfAClock(AddressModel model) => Check(
        """
        int main(void)
        {
            for (int i = 0; i < 2; i++)
            {
                int clock = i ? CLOCK_REALTIME : CLOCK_MONOTONIC, what = i ? WAIT_BITSET | REALTIME : WAIT_BITSET;
                long begun = now(CLOCK_MONOTONIC);
                CHECK(futex(what, 0, at(now(clock) + 30 * MS), ~0u) == ETIMEDOUT);
                CHECK(now(CLOCK_MONOTONIC) - begun >= 29 * MS);

                /* One that is over (a program's clock may have begun with it), and a word that is another, which is looked at first */
                CHECK(futex(what, 0, at(now(clock) / 2), ~0u) == ETIMEDOUT);
                CHECK(futex(what, 0, at(0), 1) == ETIMEDOUT);
                CHECK(futex(what, 1, at(0), ~0u) == EAGAIN);
                CHECK(futex(what, 1, 0, ~0u) == EAGAIN);
            }

            CHECK(futex(WAIT_BITSET, 0, at(0), 0) == EINVAL && futex(WAKE_BITSET, 1, 0, 0) == EINVAL);
            CHECK(futex(WAIT_BITSET, 0, &(struct timespec) { 0, 1000 * MS }, ~0u) == EINVAL);
            CHECK(syscall(SYS_futex, &word, WAKE_BITSET, 1, 0, 0, ~0u) == 0);
            CHECK(futex(WAIT | REALTIME, 0, at(1), ~0u) == ENOSYS && futex(WAKE | REALTIME, 1, 0, 0) == ENOSYS && futex(WAKE_BITSET | REALTIME, 1, 0, ~0u) == ENOSYS);
            CHECK(futex(WAIT | 512, 0, at(1), ~0u) == ENOSYS && futex(WAKE | 512, 1, 0, 0) == ENOSYS && futex(REQUEUE | 512, 1, 0, 0) == ENOSYS);

            /* What is not aligned as a word is none */
            for (int i = 1; i < 4; i++)
            {
                CHECK(syscall(SYS_futex, (char *)&word + i, WAKE, 1, 0, 0, 0) == -1 && errno == EINVAL);
                CHECK(syscall(SYS_futex, (char *)&word + i, WAIT, 0, at(1), 0, 0) == -1 && errno == EINVAL);
                CHECK(syscall(SYS_futex, &word, REQUEUE, 0, 1l, (char *)&word + i, 0) == -1 && errno == EINVAL);
            }

            CHECK(syscall(SYS_futex, &word, REQUEUE, -1, 1l, &word, 0) == -1 && errno == EINVAL);
            CHECK(syscall(SYS_futex, &word, REQUEUE, 1, -1l, &word, 0) == -1 && errno == EINVAL);

            /* That of the other is how long it takes */
            long begun = now(CLOCK_MONOTONIC);
            CHECK(futex(WAIT, 0, at(20 * MS), 0) == ETIMEDOUT);
            CHECK(now(CLOCK_MONOTONIC) - begun >= 19 * MS);
            return 0;
        }
        """, model);

    [Fact]
    public void WakesThoseThatWaitForSomeOf32Bits() => Check(
        """
        enum { THREADS = 4 };
        static int asleep, awake;
        static void *run(void *bits)
        {
            __atomic_fetch_add(&asleep, 1, __ATOMIC_SEQ_CST);
            /* (a wake may be for nothing, and what it is for is looked at again) */
            while (!(__atomic_load_n(&word, __ATOMIC_SEQ_CST) & (int)(long)bits))
            {
                int seen = __atomic_load_n(&word, __ATOMIC_SEQ_CST);
                if (!(seen & (int)(long)bits)) futex(WAIT_BITSET, seen, (long)bits & 1 ? 0 : at(now(CLOCK_MONOTONIC) + 20000l * MS), (unsigned)(long)bits);
            }
            __atomic_fetch_add(&awake, 1, __ATOMIC_SEQ_CST);
            return 0;
        }

        int main(void)
        {
            pthread_t threads[THREADS];
            long begun = now(CLOCK_MONOTONIC);
            for (long i = 0; i < THREADS; i++) CHECK(!pthread_create(&threads[i], 0, run, (void *)(1l << i)));
            while (__atomic_load_n(&asleep, __ATOMIC_SEQ_CST) < THREADS) usleep(1000);
            usleep(20000);
            for (int i = THREADS; i-- > 0;)
            {
                __atomic_fetch_or(&word, 1 << i, __ATOMIC_SEQ_CST);
                CHECK(!futex(WAKE_BITSET, 1, 0, 1u << i));
                pthread_join(threads[i], 0);
                CHECK(__atomic_load_n(&awake, __ATOMIC_SEQ_CST) == THREADS - i);
            }
            CHECK(now(CLOCK_MONOTONIC) - begun < 15000l * MS);
            return 0;
        }
        """, AddressModel.Host);

    [Fact]
    public void WakesAsManyAsItSays() => Check(
        """
        static void *wait(void *bits)
        {
            while (!__atomic_load_n(&word, __ATOMIC_SEQ_CST) && futex(WAIT_BITSET, 0, 0, (unsigned)(long)bits)) { }
            return 0;
        }

        /* (a thread may not wait yet) */
        static long wake(long count, unsigned bits)
        {
            long woken;
            while (!(woken = syscall(SYS_futex, &word, WAKE_BITSET | PRIVATE, count, 0, 0, bits))) usleep(1000);
            return woken;
        }

        int main(void)
        {
            enum { THREADS = 6 };
            long bits[] = { 2, 1, 1, 1, 1, 1 };
            pthread_t threads[THREADS];
            for (int i = 0; i < THREADS; i++) CHECK(!pthread_create(&threads[i], 0, wait, (void *)bits[i]));
            CHECK(wake(THREADS, 2 | 8) == 1 && !pthread_join(threads[0], 0));

            /* A number of 32 bits, and one is woken in any case */
            CHECK(wake(1, 1) == 1 && wake(0x100000001, 1) == 1 && wake(0, 1) == 1 && wake(-1, 1) == 1);
            CHECK(syscall(SYS_futex, &word, WAKE_BITSET | PRIVATE, THREADS, 0, 0, ~1u) == 0);
            CHECK(wake(THREADS, ~0u) == 1);
            for (int i = 1; i < THREADS; i++) CHECK(!pthread_join(threads[i], 0));
            CHECK(syscall(SYS_futex, &word, WAKE, THREADS, 0, 0, 0) == 0);
            return 0;
        }
        """, AddressModel.Host);
}
