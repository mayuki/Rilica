using System.Diagnostics;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Threads that a program starts itself (<c>pthread_create</c>), which programs do whose pointers are addresses of the
/// host: that they do what they do natively, how they end, and how the program ends with them.
/// </summary>
[Collection(typeof(DefaultHostCollection))]
public sealed class StartedThreadTests : IDisposable
{
    private const string Heading =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <limits.h>
        #include <pthread.h>
        #include <sched.h>
        #include <semaphore.h>
        #include <signal.h>
        #include <stdint.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/prctl.h>
        #include <threads.h>
        #include <time.h>
        #include <unistd.h>
        #define CHECK(condition) do { if (!(condition)) { printf("line %d: %s (errno %d)\n", __LINE__, #condition, errno); exit(1); } } while (0)

        """;

    public StartedThreadTests() => LinuxSyscallHost.Default = null;

    public void Dispose() => LinuxSyscallHost.Default = null;

    private static LinuxProgram Build(string source, params string[] clangOptions) => LinuxProgram.BuildWithLibc(Heading + source, AddressModel.Host, clangOptions);

    /// <summary>Runs a program, which is to end by itself: one that waits for ever fails the test, and does not hang it.</summary>
    private static int Run(LinuxProgram program)
    {
        int code = -1;
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(() => code = program.Run()), 8 << 20) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), $"The program does not end. It said: {program.Output}");
        return error is null ? code : throw error;
    }

    /// <summary>Runs a program that says nothing unless something is wrong.</summary>
    private static void Check(string source, params string[] clangOptions)
    {
        using var program = Build(source, clangOptions);
        Assert.Empty(program.Warnings);
        int code = Run(program);
        Assert.Equal("", program.Output);
        Assert.Equal("", program.Error);
        Assert.Empty(program.Logged);
        Assert.Equal(0, code);
    }

    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void RunsAFunctionOnAThreadOfItsOwn(string optimization) => Check(
        """
        #define THREADS 8
        static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
        static pthread_barrier_t barrier;
        static _Thread_local long own = 7;
        static pthread_key_t key;
        static long count, destroyed, ids[THREADS];
        static void destroy(void *value) { __atomic_fetch_add(&destroyed, (long)value, __ATOMIC_SEQ_CST); }
        static void *body(void *argument)
        {
            long mine = (long)argument;
            CHECK(own == 7 && errno == 0 && !pthread_getspecific(key));
            own = mine;
            CHECK(!pthread_setspecific(key, (void *)mine));
            errno = (int)mine;
            ids[mine - 1] = gettid();
            pthread_barrier_wait(&barrier);
            for (int i = 0; i < 20000; i++)
            {
                pthread_mutex_lock(&lock);
                count++;
                pthread_mutex_unlock(&lock);
            }
            CHECK(own == mine && errno == mine && pthread_getspecific(key) == (void *)mine);
            return (void *)(mine * 100);
        }
        int main(void)
        {
            pthread_t threads[THREADS];
            CHECK(!pthread_key_create(&key, destroy) && !pthread_barrier_init(&barrier, NULL, THREADS));
            for (long i = 0; i < THREADS; i++) CHECK(!pthread_create(&threads[i], NULL, body, (void *)(i + 1)));
            for (long i = 0; i < THREADS; i++)
            {
                void *result;
                CHECK(!pthread_join(threads[i], &result) && result == (void *)((i + 1) * 100));
            }
            CHECK(count == THREADS * 20000L && own == 7 && errno == 0);
            CHECK(destroyed == THREADS * (THREADS + 1) / 2);
            for (int i = 0; i < THREADS; i++)
                for (int j = 0; j <= i; j++) CHECK(ids[i] != (i == j ? gettid() : ids[j]));
            return 0;
        }
        """, optimization);

    [Fact]
    public void ThreadsOfC11AreTheSame() => Check(
        """
        static mtx_t lock;
        static cnd_t changed;
        static tss_t storage;
        static once_flag once = ONCE_FLAG_INIT;
        static int turn, made, freed;
        static void make(void) { made++; }
        static void destroy(void *value) { __atomic_fetch_add(&freed, *(int *)value, __ATOMIC_SEQ_CST); }
        static int body(void *argument)
        {
            int mine = *(int *)argument;
            call_once(&once, make);
            tss_set(storage, argument);
            mtx_lock(&lock);
            while (turn != mine) cnd_wait(&changed, &lock);
            turn++;
            cnd_broadcast(&changed);
            mtx_unlock(&lock);
            if (mine == 2) thrd_exit(-5);
            return mine == 4 ? -12 : mine * 3;
        }
        int main(void)
        {
            thrd_t threads[5];
            int numbers[5] = { 0, 1, 2, 3, 4 }, result;
            CHECK(mtx_init(&lock, mtx_plain) == thrd_success && cnd_init(&changed) == thrd_success && tss_create(&storage, destroy) == thrd_success);
            for (int i = 4; i >= 0; i--) CHECK(thrd_create(&threads[i], body, &numbers[i]) == thrd_success);
            for (int i = 0; i < 5; i++) CHECK(thrd_join(threads[i], &result) == thrd_success && result == (i == 2 ? -5 : i == 4 ? -12 : i * 3));
            CHECK(made == 1 && turn == 5 && freed == 10);
            return 0;
        }
        """);

    /// <summary>
    /// Programs give a thread functions of other types than the declared one, with a cast or without a prototype. A
    /// machine does not mind, though a call through a pointer of another type is else a trap.
    /// </summary>
    [Fact]
    public void AThreadBeginsWithAFunctionOfAnyType() => Check(
        """
        typedef void *function(void *);
        static long seen;
        static void nothing(void *argument) { seen += *(long *)argument; }
        static void neither(void) { seen += 10; }
        static void *none() { seen += 100; return &seen; }
        static int number(int *argument) { *(long *)argument += 1000; return -2; }
        static long narrow(int argument) { return argument + 1L; }
        static _Noreturn void ends(void *argument) { pthread_exit(argument); }
        static void *on_thread(void *start, void *argument)
        {
            function *volatile entry = (function *)start;
            pthread_t thread;
            void *result;
            CHECK(!pthread_create(&thread, NULL, entry, argument) && !pthread_join(thread, &result));
            return result;
        }
        int main(void)
        {
            long one = 1;
            CHECK(!on_thread(nothing, &one) && seen == 1);
            CHECK(!on_thread(neither, &one) && seen == 11);
            CHECK(on_thread(none, NULL) == &seen && seen == 111);
            CHECK((int)(long)on_thread(number, &seen) == -2 && seen == 1111);
            CHECK(on_thread(narrow, (void *)41) == (void *)42);
            CHECK(on_thread(ends, &one) == &one);
            return 0;
        }
        """);

    [Fact]
    public void ThousandsOfThreadsComeAndGo() => Check(
        """
        static _Thread_local char large[100000];
        static sem_t ended;
        static long sum;
        static void *add(void *number)
        {
            large[(long)number] = 1;
            __atomic_fetch_add(&sum, (long)number, __ATOMIC_SEQ_CST);
            return NULL;
        }
        static void *detached(void *number) { add(number); sem_post(&ended); return NULL; }
        int main(void)
        {
            pthread_attr_t attributes;
            CHECK(!sem_init(&ended, 0, 0) && !pthread_attr_init(&attributes) && !pthread_attr_setdetachstate(&attributes, PTHREAD_CREATE_DETACHED));
            for (long i = 0; i < 1000; i++)
            {
                pthread_t joined, one, other;
                CHECK(!pthread_create(&joined, NULL, add, (void *)i));
                CHECK(!pthread_create(&one, &attributes, detached, (void *)i));
                CHECK(!pthread_create(&other, NULL, detached, (void *)i) && !pthread_detach(other));
                CHECK(!pthread_join(joined, NULL));
                if (i % 16 == 15) for (int j = 0; j < 32; j++) sem_wait(&ended);
            }
            for (int j = 0; j < 2000 - 1000 / 16 * 32; j++) sem_wait(&ended);
            CHECK(sum == 3 * 999 * 1000 / 2);
            return 0;
        }
        """);

    [Fact]
    public void AThreadEndsWhereItSays() => Check(
        """
        static int order[8], count;
        static pthread_key_t first, second;
        static void clean(void *number) { order[count++] = (int)(long)number; }
        static void again(void *value) { order[count++] = 10; pthread_setspecific(second, (void *)20); }
        static void last(void *value) { order[count++] = (int)(long)value; }
        static int deep(int depth) { char room[100]; room[depth] = 1; if (depth == 40) pthread_exit((void *)42); return deep(depth + 1) + room[depth]; }
        static void *body(void *argument)
        {
            pthread_setspecific(first, (void *)1);
            pthread_cleanup_push(clean, (void *)1);
            pthread_cleanup_push(clean, (void *)2);
            pthread_cleanup_push(clean, (void *)3);
            pthread_cleanup_pop(1);
            deep(0);
            order[count++] = 99;
            pthread_cleanup_pop(0);
            pthread_cleanup_pop(0);
            return NULL;
        }
        int main(void)
        {
            pthread_t thread;
            void *result;
            CHECK(!pthread_key_create(&first, again) && !pthread_key_create(&second, last));
            CHECK(!pthread_create(&thread, NULL, body, NULL) && !pthread_join(thread, &result) && result == (void *)42);
            CHECK(count == 5 && order[0] == 3 && order[1] == 2 && order[2] == 1 && order[3] == 10 && order[4] == 20);
            return 0;
        }
        """);

    /// <summary>
    /// What is run for a thread when it ends is of any type too: above all a function of the library that gives back
    /// something, whose result nobody looks at.
    /// </summary>
    [Fact]
    public void WhatIsRunAtTheEndOfAThreadIsOfAnyType() => Check(
        """
        typedef void handler(void *);
        static pthread_mutex_t left = PTHREAD_MUTEX_INITIALIZER, cancelled = PTHREAD_MUTEX_INITIALIZER, popped = PTHREAD_MUTEX_INITIALIZER;
        static sem_t destroyed, waits;
        static pthread_key_t posted, numbered;
        static tss_t of_c11;
        static int nothing, numbers;
        static void neither(void) { nothing++; }
        static int number(int *value) { numbers += *value; return 1; }
        static void *leaves(void *argument)
        {
            pthread_setspecific(posted, &destroyed);
            pthread_setspecific(numbered, argument);
            tss_set(of_c11, argument);
            pthread_mutex_lock(&left);
            pthread_cleanup_push((handler *)pthread_mutex_unlock, &left);
            pthread_cleanup_push((handler *)neither, NULL);
            pthread_exit(argument);
            pthread_cleanup_pop(0);
            pthread_cleanup_pop(0);
            return NULL;
        }
        static void *is_cancelled(void *argument)
        {
            pthread_mutex_lock(&cancelled);
            pthread_cleanup_push((handler *)pthread_mutex_unlock, &cancelled);
            sem_post(&waits);
            for (;;) sleep(100);
            pthread_cleanup_pop(0);
            return NULL;
        }
        int main(void)
        {
            pthread_t thread;
            void *result;
            int five = 5;
            CHECK(!sem_init(&destroyed, 0, 0) && !sem_init(&waits, 0, 0));
            CHECK(!pthread_key_create(&posted, (handler *)sem_post) && !pthread_key_create(&numbered, (handler *)number));
            CHECK(tss_create(&of_c11, (tss_dtor_t)number) == thrd_success);
            CHECK(!pthread_create(&thread, NULL, leaves, &five) && !pthread_join(thread, &result) && result == &five);
            CHECK(!pthread_mutex_trylock(&left) && !sem_trywait(&destroyed) && nothing == 1 && numbers == 10);
            CHECK(!pthread_create(&thread, NULL, is_cancelled, NULL) && !sem_wait(&waits) && !pthread_cancel(thread));
            CHECK(!pthread_join(thread, &result) && result == PTHREAD_CANCELED && !pthread_mutex_trylock(&cancelled));

            // (without an end of the thread, where the program says that it is to be run)
            pthread_mutex_lock(&popped);
            pthread_cleanup_push((handler *)pthread_mutex_unlock, &popped);
            pthread_cleanup_pop(1);
            CHECK(!pthread_mutex_trylock(&popped));
            return 0;
        }
        """);

    // ---- The end of the program ----

    [Fact]
    public void TheProgramGoesOnWithoutItsFirstThread()
    {
        using var program = Build(
            """
            static void at_end(void) { printf("end\n"); }
            static void *body(void *first)
            {
                void *result;
                CHECK(!pthread_join((pthread_t)first, &result) && result == (void *)5);
                usleep(20000);
                printf("still here\n");
                return NULL;
            }
            int main(void)
            {
                pthread_t thread;
                atexit(at_end);
                CHECK(!pthread_create(&thread, NULL, body, (void *)pthread_self()));
                pthread_exit((void *)5);
            }
            """);

        Assert.Equal(0, Run(program));
        Assert.Equal("still here\nend\n", program.Output);
    }

    /// <summary>What the first thread does while another one ends the program: it waits in every way that there is.</summary>
    [Theory]
    [InlineData("pthread_join(thread, NULL);")]
    [InlineData("for (;;) pause_for(1000000);")]
    [InlineData("sem_wait(&never);")]
    [InlineData("pthread_mutex_lock(&lock); pthread_mutex_lock(&lock);")]
    [InlineData("pthread_mutex_lock(&lock); for (;;) pthread_cond_wait(&changed, &lock);")]
    [InlineData("for (;;) getppid();")]
    [InlineData("for (;;) pause();")]
    [InlineData("pthread_exit(NULL);")]
    public void AnyThreadEndsTheProgram(string wait)
    {
        using var program = Build(
            $$"""
            static sem_t never;
            static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
            static pthread_cond_t changed = PTHREAD_COND_INITIALIZER;
            static void pause_for(long seconds) { struct timespec time = { seconds, 0 }; nanosleep(&time, NULL); }
            static void at_end(void) { printf("end\n"); }
            static void *waits(void *argument) { for (;;) pause_for(1000); }
            static void *body(void *argument) { usleep(20000); printf("exits\n"); exit(3); }
            int main(void)
            {
                pthread_t other, thread;
                atexit(at_end);
                sem_init(&never, 0, 0);
                CHECK(!pthread_create(&other, NULL, waits, NULL) && !pthread_create(&thread, NULL, body, NULL));
                {{wait}}
                printf("not reached\n");
                return 1;
            }
            """);

        Assert.Equal(3, Run(program));
        Assert.Equal("exits\nend\n", program.Output);
    }

    [Theory]
    [InlineData("abort();", 134)]
    [InlineData("raise(SIGTERM);", 143)]
    [InlineData("pthread_kill(first, SIGTERM);", 143)]
    [InlineData("_exit(7);", 7)]
    public void ASignalInAThreadEndsTheProgram(string end, int code)
    {
        using var program = Build(
            $$"""
            static pthread_t first;
            static void *body(void *argument) { {{end}} return NULL; }
            int main(void)
            {
                pthread_t thread;
                first = pthread_self();
                CHECK(!pthread_create(&thread, NULL, body, NULL));
                pthread_join(thread, NULL);
                for (;;) sleep(1000);
            }
            """);

        Assert.Equal(code, Run(program));
        Assert.Equal("", program.Output);
    }

    [Fact]
    public void ThreadsEndWithTheProgram()
    {
        using var program = Build(
            """
            static long turns;
            static void *waits(void *argument) { for (;;) sleep(1000); }
            static void *works(void *argument) { for (;;) { __atomic_fetch_add(&turns, 1, __ATOMIC_SEQ_CST); getppid(); } }
            static void *computes(void *argument)
            {
                // Not a system call for a second, by which time the program is over and its memory asked back
                volatile char *memory = malloc(1 << 20);
                struct timespec end, now;
                clock_gettime(CLOCK_MONOTONIC, &end);
                for (long i = 0; i < 300000000; i++) memory[i & 0xfffff]++;
                printf("not said\n");
                fflush(stdout);
                return NULL;
            }
            int main(void)
            {
                pthread_t thread;
                CHECK(!pthread_create(&thread, NULL, waits, NULL) && !pthread_create(&thread, NULL, works, NULL) && !pthread_create(&thread, NULL, computes, NULL));
                while (__atomic_load_n(&turns, __ATOMIC_SEQ_CST) < 100) sched_yield();
                return 4;
            }
            """);

        var time = Stopwatch.StartNew();
        Assert.Equal(4, Run(program));
        Assert.InRange(time.ElapsedMilliseconds, 0, 5000);
        program.Host.Dispose();
        Thread.Sleep(1500);
        Assert.Equal("", program.Output);
    }

    [Fact]
    public void WhatGoesWrongInAThreadIsTheRunsError()
    {
        using var program = Build(
            """
            static void (*volatile wrong)(int) = (void (*)(int))main;
            static void *body(void *argument) { wrong(1); return NULL; }
            int main(void)
            {
                pthread_t thread;
                CHECK(!pthread_create(&thread, NULL, body, NULL));
                pthread_join(thread, NULL);
                return 1;
            }
            """.Replace("static void (*volatile", "int main(void);\nstatic void (*volatile", StringComparison.Ordinal));

        Assert.IsType<Rilica.Runtime.TrapException>(Assert.ThrowsAny<Exception>(() => Run(program)));
    }

    // ---- Cancelling ----

    [Theory]
    [InlineData("sem_wait(&never);")]
    [InlineData("sem_timedwait(&never, &(struct timespec){ time(NULL) + 1000 });")]
    [InlineData("pthread_mutex_lock(&lock); for (;;) pthread_cond_wait(&changed, &lock);")]
    [InlineData("for (;;) sleep(1000);")]
    [InlineData("for (;;) pause();")]
    [InlineData("pthread_join(first, NULL);")]
    [InlineData("for (;;) pthread_testcancel();")]
    [InlineData("for (;;) read(0, &never, 0);")]
    [InlineData("pthread_setcancelstate(PTHREAD_CANCEL_DISABLE, NULL); sem_post(&ready); usleep(50000); order = 1; pthread_setcancelstate(PTHREAD_CANCEL_ENABLE, NULL); sleep(1000);")]
    public void CancelsAThreadThatWaits(string wait) => Check(
        $$"""
        static sem_t never, ready;
        static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
        static pthread_cond_t changed = PTHREAD_COND_INITIALIZER;
        static pthread_t first;
        static int order, cleaned;
        static void clean(void *argument) { cleaned = 1; if (pthread_mutex_trylock(&lock) == EBUSY) pthread_mutex_unlock(&lock); }
        static void *body(void *argument)
        {
            pthread_cleanup_push(clean, NULL);
            sem_post(&ready);
            {{wait}}
            pthread_cleanup_pop(0);
            return NULL;
        }
        int main(void)
        {
            // (at once, and once it waits)
            for (int i = 0; i < 6; i++)
            {
                pthread_t thread;
                void *result;
                cleaned = 0;
                pthread_mutex_init(&lock, NULL);
                sem_init(&ready, 0, 0);
                first = pthread_self();
                CHECK(!pthread_create(&thread, NULL, body, NULL));
                sem_wait(&ready);
                if (i % 2) usleep(20000);
                CHECK(!pthread_cancel(thread) && !pthread_join(thread, &result));
                CHECK(result == PTHREAD_CANCELED && cleaned);
            }
            return 0;
        }
        """);

    [Fact]
    public void AThreadCancelsTheFirstOneAndItself() => Check(
        """
        static void *body(void *first)
        {
            void *result;
            usleep(10000);
            CHECK(!pthread_cancel((pthread_t)first) && !pthread_join((pthread_t)first, &result) && result == PTHREAD_CANCELED);
            pthread_setcanceltype(PTHREAD_CANCEL_ASYNCHRONOUS, NULL);
            pthread_cancel(pthread_self());
            CHECK(!"cancelled");
            return NULL;
        }
        int main(void)
        {
            pthread_t thread;
            CHECK(!pthread_create(&thread, NULL, body, (void *)pthread_self()));
            for (;;) sleep(1000);
        }
        """);

    // ---- What a program asks of its threads ----

    [Fact]
    public void ToldOfItsThreads() => Check(
        """
        static void *body(void *argument)
        {
            pthread_attr_t attributes;
            void *start;
            size_t size;
            char name[32], here;
            CHECK(!pthread_getattr_np(pthread_self(), &attributes) && !pthread_attr_getstack(&attributes, &start, &size));
            CHECK(size >= 20 << 20 && &here > (char *)start && &here < (char *)start + size);
            CHECK(!pthread_setname_np(pthread_self(), "a name of 15 ch") && !pthread_getname_np(pthread_self(), name, sizeof name) && !strcmp(name, "a name of 15 ch"));
            CHECK(!prctl(PR_SET_NAME, "one that is longer than that") && !prctl(PR_GET_NAME, name) && !strcmp(name, "one that is lon"));
            CHECK(!prctl(PR_SET_NAME, "\xff\xe3\x81") && !prctl(PR_GET_NAME, name) && !strcmp(name, "\xff\xe3\x81"));

            // Its own time of the processor, and its own name for it
            struct timespec before, after;
            clockid_t clock;
            CHECK(!pthread_getcpuclockid(pthread_self(), &clock) && !clock_gettime(clock, &before));
            usleep(30000);
            CHECK(!clock_gettime(CLOCK_THREAD_CPUTIME_ID, &after) && (after.tv_sec - before.tv_sec) * 1000000000 + after.tv_nsec - before.tv_nsec < 20000000);
            sem_wait(argument);
            return &here - (char *)start > size ? NULL : start;
        }
        int main(void)
        {
            pthread_t thread;
            pthread_attr_t attributes, found;
            struct sched_param parameters = { 0 };
            void *start, *own;
            size_t size;
            sem_t asked;
            char name[16];
            sem_init(&asked, 0, 0);
            CHECK(!prctl(PR_GET_NAME, name) && !strcmp(name, "program"));
            CHECK(!pthread_attr_init(&attributes) && !pthread_attr_setstacksize(&attributes, 20 << 20));
            CHECK(!pthread_attr_setinheritsched(&attributes, PTHREAD_EXPLICIT_SCHED) && !pthread_attr_setschedpolicy(&attributes, SCHED_OTHER) && !pthread_attr_setschedparam(&attributes, &parameters));
            CHECK(!pthread_create(&thread, &attributes, body, &asked));
            CHECK(!pthread_getattr_np(thread, &found) && !pthread_attr_getstack(&found, &start, &size) && size >= 20 << 20);
            CHECK(!pthread_kill(thread, 0));
            sem_post(&asked);
            CHECK(!pthread_join(thread, &own) && own == start);

            CHECK(!pthread_attr_setschedpolicy(&attributes, SCHED_FIFO) && pthread_create(&thread, &attributes, body, &asked) == EPERM);
            cpu_set_t processors;
            CHECK(!sched_getaffinity(0, sizeof processors, &processors) && CPU_COUNT(&processors) == sysconf(_SC_NPROCESSORS_ONLN));
            return 0;
        }
        """);

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void TellsHowManyProcessorsThereAreForIt(AddressModel model)
    {
        using var program = LinuxProgram.BuildWithLibc("#include <stdio.h>\n#include <unistd.h>\nint main(void) { return printf(\"%ld\", sysconf(_SC_NPROCESSORS_ONLN)) < 1; }", model);
        Assert.Equal(0, program.Run());
        Assert.Equal(FormattableString.Invariant($"{(model == AddressModel.Host ? Environment.ProcessorCount : 1)}"), program.Output);
    }

    [Fact]
    public void AProgramWithAMemoryOfItsOwnStartsNone()
    {
        using var program = LinuxProgram.BuildWithLibc(
            Heading +
            """
            static void *body(void *argument) { return argument; }
            static int other(void *argument) { return 0; }
            int main(void)
            {
                pthread_t thread;
                thrd_t too;
                return pthread_create(&thread, NULL, body, NULL) == EAGAIN && thrd_create(&too, other, NULL) == thrd_nomem ? 0 : 1;
            }
            """,
            AddressModel.Isolated);

        Assert.Equal(0, program.Run());
        Assert.Collection(
            program.Warnings,
            static warning => Assert.Matches("main .* calls pthread_create: .*address-model host", warning),
            static warning => Assert.Matches("main .* calls thrd_create: .*address-model host", warning));
    }

    [Fact]
    public void AReadThatWaitsKeepsNoOtherThreadWaiting()
    {
        using var program = Build(
            """
            static void *body(void *argument) { char c = 0; CHECK(read(0, &c, 1) == 1); return (void *)(long)c; }
            int main(void)
            {
                pthread_t thread;
                void *result;
                CHECK(!pthread_create(&thread, NULL, body, NULL));
                usleep(20000);
                CHECK(write(1, "now", 3) == 3 && !pthread_join(thread, &result));
                return (int)(long)result;
            }
            """);
        using var input = new InputAfterOutput();
        program.Host.StandardInput = input;
        program.Host.StandardOutput = input.Output;
        Assert.Equal('x', (char)Run(program));
    }

    [Fact]
    public void APollIsToldOfWhatAnotherThreadCloses() => Check(
        """
        #include <poll.h>
        #include <sys/eventfd.h>
        static volatile int number, ends;
        static void *body(void *unused)
        {
            for (int i = 0; i < 20000; i++) CHECK((number = eventfd(1, 0)) >= 0 && close(number) == 0);
            ends = 1;
            return NULL;
        }

        int main(void)
        {
            pthread_t thread;
            int other = eventfd(1, 0);
            number = other;
            CHECK(!pthread_create(&thread, NULL, body, NULL));
            while (!ends)
            {
                /* it is there or it is not, which is no error of the call's, nor anything to the other one */
                struct pollfd both[] = { { number, POLLIN }, { other, POLLIN } };
                int result = poll(both, 2, 1000);
                CHECK(result == 2 && (both[0].revents == POLLIN || both[0].revents == POLLNVAL) && both[1].revents == POLLIN);
            }

            return pthread_join(thread, NULL);
        }
        """);

    /// <summary>What has something to read once the program has written.</summary>
    private sealed class InputAfterOutput : Stream
    {
        private readonly ManualResetEventSlim _written = new();

        public InputAfterOutput() => Output = new Signal(_written);

        public Stream Output { get; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _written.Wait();
            buffer[offset] = (byte)'x';
            return 1;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private sealed class Signal(ManualResetEventSlim written) : MemoryStream
        {
            public override void Write(ReadOnlySpan<byte> buffer) => written.Set();
        }
    }

    // ---- Libraries ----

    [Fact]
    public void ALibraryStartsThreadsForWhoeverCallsIt()
    {
        using var library = LinuxProgram.BuildSelfStarting(
            Heading +
            """
            // Workers that take numbers from a queue, as many libraries have them
            static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
            static pthread_cond_t changed = PTHREAD_COND_INITIALIZER, done = PTHREAD_COND_INITIALIZER;
            static pthread_t workers[4];
            static long next, sum, left;
            static int stops, begun, destroyed;
            static pthread_key_t key;
            static void destroy(void *value) { __atomic_fetch_add(&destroyed, 1, __ATOMIC_SEQ_CST); }
            static void *work(void *argument)
            {
                pthread_setspecific(key, argument);
                pthread_mutex_lock(&lock);
                begun++;
                pthread_cond_broadcast(&done);
                for (;;)
                {
                    while (!stops && !next) pthread_cond_wait(&changed, &lock);
                    if (!next) break;
                    long mine = next--;
                    pthread_mutex_unlock(&lock);
                    pthread_mutex_lock(&lock);
                    sum += mine;
                    if (!--left) pthread_cond_broadcast(&done);
                }
                pthread_mutex_unlock(&lock);
                return argument;
            }

            // (one waits for the thread that it starts before the library itself is ready)
            static long constructed;
            static void *construct(void *argument) { constructed = gettid(); return argument; }
            __attribute__((constructor)) static void begin(void)
            {
                pthread_t thread;
                if (pthread_create(&thread, NULL, construct, NULL) || pthread_join(thread, NULL)) constructed = -1;
                pthread_key_create(&key, destroy);
            }

            long constructed_on(void) { return constructed; }
            int start(void)
            {
                for (int i = 0; i < 4; i++) if (pthread_create(&workers[i], NULL, work, &workers[i])) return -1;
                pthread_mutex_lock(&lock);
                while (begun < 4) pthread_cond_wait(&done, &lock);
                pthread_mutex_unlock(&lock);
                return 0;
            }
            long add_up_to(long count)
            {
                pthread_mutex_lock(&lock);
                sum = 0;
                next = left = count;
                pthread_cond_broadcast(&changed);
                while (left) pthread_cond_wait(&done, &lock);
                long result = sum;
                pthread_mutex_unlock(&lock);
                return result;
            }
            int stop(void)
            {
                void *result;
                pthread_mutex_lock(&lock);
                stops = 1;
                pthread_cond_broadcast(&changed);
                pthread_mutex_unlock(&lock);
                for (int i = 0; i < 4; i++) if (pthread_join(workers[i], &result) || result != &workers[i]) return -1;
                return destroyed;
            }
            void leave(void) { pthread_setspecific(key, &lock); pthread_exit(NULL); }
            int left_so_far(void) { return destroyed; }
            """,
            "constructed_on", "start", "add_up_to", "stop", "leave", "left_so_far");

        Assert.True(library.Call<long>("constructed_on") > 0);
        Assert.Equal(0, OnAnotherThread(() => library.Call<int>("start")));

        // The thread that has started them is gone, and what the library had for it
        GC.Collect();
        GC.WaitForPendingFinalizers();
        for (int i = 1; i < 200; i++)
        {
            Assert.Equal(i * (i + 1L) / 2, library.Call<long>("add_up_to", (long)i));
        }

        Assert.Equal(4, OnAnotherThread(() => library.Call<int>("stop")));

        // It is still there without them; and a caller's thread that the library ends is told so, and goes on
        Assert.Equal(5, library.Call<int>("left_so_far") + 1);
        var ended = Assert.ThrowsAny<LinuxExitException>(() => library.Call<object?>("leave"));
        Assert.Contains("ended the thread", ended.Message);
        Assert.Equal(5, library.Call<int>("left_so_far"));
    }

    private static T OnAnotherThread<T>(Func<T> body)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(() => { result = body(); })) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "A thread waits, and nothing wakes it.");
        return error is null ? result : throw error;
    }

    /// <summary>
    /// A thread of the host's that calls a library for the first time is new to it until its first system call. It may read
    /// what a handler writes before that, while a signal waits for another thread.
    /// </summary>
    [Fact]
    public void AThreadThatIsNewToALibraryDoesNotLook()
    {
        using var library = LinuxProgram.BuildSelfStarting(
            Heading +
            """
            static volatile sig_atomic_t calls;
            static int is_there, is_over;

            static void handler(int signal) { calls++; }

            // (no thread looks for signals where it reads these, which C has no handler write to)
            int is_computing(void) { return is_there; }
            void end(void) { is_over = 1; }

            // (the host knows it as one that takes signals once it has said which)
            void compute(void)
            {
                sigset_t set;
                sigemptyset(&set);
                pthread_sigmask(SIG_SETMASK, &set, 0);
                is_there = 1;
                while (!is_over) __asm__ volatile("" : : : "memory");
                getppid();
            }

            // Has a signal come for the thread that computes, which this one leaves it to
            int send(void)
            {
                sigset_t set;
                signal(SIGUSR1, handler);
                sigemptyset(&set);
                sigaddset(&set, SIGUSR1);
                pthread_sigmask(SIG_BLOCK, &set, 0);
                return kill(getpid(), SIGUSR1);
            }

            int calls_so_far(void) { return calls; }
            int system_call(void) { getppid(); return calls; }
            """,
            "is_computing", "end", "compute", "send", "calls_so_far", "system_call");

        var computing = new Thread(() => library.Call("compute")) { IsBackground = true };
        computing.Start();
        Assert.True(SpinWait.SpinUntil(() => library.Call<int>("is_computing") != 0, TimeSpan.FromSeconds(30)));
        Assert.Equal(0, library.Call<int>("send"));
        Assert.Equal(0, OnAnotherThread(() => library.Call<int>("calls_so_far")));
        Assert.Equal(1, OnAnotherThread(() => library.Call<int>("system_call")));
        Assert.Equal(1, OnAnotherThread(() => library.Call<int>("calls_so_far")));
        library.Call("end");
        Assert.True(computing.Join(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void TheThreadsOfALibraryEndWithItsHost()
    {
        var host = new LinuxSyscallHost();
        LinuxSyscallHost.Default = host;
        using var library = LinuxProgram.BuildSelfStarting(
            Heading +
            """
            static long turns;
            static void *works(void *argument) { for (;;) { __atomic_fetch_add(&turns, 1, __ATOMIC_SEQ_CST); usleep(1000); } }
            int start(void) { pthread_t thread; return pthread_create(&thread, NULL, works, NULL); }
            long done(void) { return __atomic_load_n(&turns, __ATOMIC_SEQ_CST); }
            """,
            "start", "done");
        Assert.Equal(0, library.Call<int>("start"));
        Assert.True(SpinWait.SpinUntil(() => library.Call<long>("done") > 5, TimeSpan.FromSeconds(30)));

        host.Dispose();
        Thread.Sleep(50);
        long before = library.Call<long>("done");
        Thread.Sleep(100);
        Assert.Equal(before, library.Call<long>("done"));
    }

    /// <summary>A program ends as another of its threads opens and closes files, and what is open is closed then.</summary>
    [Fact]
    public void AHostIsDisposedAsAnotherThreadOpensAndCloses()
    {
        const long Duplicate = 23, Close = 57;
        for (int i = 0; i < 300; i++)
        {
            var host = new LinuxSyscallHost();
            using var opened = new ManualResetEventSlim();
            bool isDisposed = false;
            var other = new Thread(() =>
            {
                using var scope = host.Enter();
                while (!Volatile.Read(ref isDisposed))
                {
                    long descriptor = SyscallImports.__rilica_syscall(Duplicate, 1, 0, 0, 0, 0, 0);
                    opened.Set();
                    _ = SyscallImports.__rilica_syscall(Close, descriptor, 0, 0, 0, 0, 0);
                }
            })
            { IsBackground = true };
            other.Start();
            opened.Wait(TestContext.Current.CancellationToken);
            try
            {
                host.Dispose();
            }
            finally
            {
                Volatile.Write(ref isDisposed, true);
                other.Join();
            }
        }
    }
}
