using System.Collections.Concurrent;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// A library with musl that several threads call at once: each is a thread of musl's from its first call on, and
/// musl's locks are real.
/// </summary>
[Collection(typeof(DefaultHostCollection))]
public sealed class ThreadTests : IDisposable
{
    private const int Threads = 8;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-threads-").FullName;

    public ThreadTests() => LinuxSyscallHost.Default = null;

    public void Dispose()
    {
        LinuxSyscallHost.Default = null;
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>Builds a library that starts itself, for which the test has no more to do than to call it.</summary>
    private static CompiledProgram Build(string source, params string[] exports) => LinuxProgram.BuildSelfStarting(
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <limits.h>
        #include <pthread.h>
        #include <sched.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <time.h>
        #include <unistd.h>

        """ + source,
        exports);

    /// <summary>Has as many threads do something at once, and returns what each came to. One that does not end is an error.</summary>
    private static T[] OnThreads<T>(int count, Func<int, T> body)
    {
        var results = new T[count];
        var errors = new ConcurrentQueue<Exception>();
        using var start = new Barrier(count);
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
        {
            try
            {
                start.SignalAndWait();
                results[i] = body(i);
            }
            catch (Exception exception)
            {
                errors.Enqueue(exception);
            }
        })
        { IsBackground = true }).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Assert.All(threads, static thread => Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "A thread waits, and nothing wakes it."));
        Assert.Empty(errors);
        return results;
    }

    [Fact]
    public void EachThreadIsOneOfTheLibrarys()
    {
        using var library = Build(
            """
            static pthread_key_t key;
            static int destroyed;
            static void destroy(void *value) { destroyed++; }
            __attribute__((constructor)) static void construct(void) { pthread_key_create(&key, destroy); }

            int number(void) { return gettid(); }
            long self(void) { return (long)pthread_self(); }
            int process(void) { return getpid(); }

            // errno, the values of keys and the locale are a thread's own
            long own(long rounds, long mine)
            {
                if (pthread_getspecific(key)) return 1;
                if (pthread_setspecific(key, (void *)mine)) return 2;
                for (long i = 0; i < rounds; i++)
                {
                    errno = 0;
                    if (mine % 2) strtol("99999999999999999999", NULL, 10);
                    else if (fopen("/there/is/none", "r")) return 3;
                    sched_yield();
                    if (errno != (mine % 2 ? ERANGE : ENOENT)) return 4;
                    if (pthread_getspecific(key) != (void *)mine) return 5;
                }
                return 0;
            }
            """,
            "number", "self", "process", "own");

        Assert.All(OnThreads(Threads, i => library.Call<long>("own", 2000L, i + 1L)), static result => Assert.Equal(0, result));

        // A thread has one identity, which no other has as long as both live
        using var all = new Barrier(Threads);
        var identities = OnThreads(Threads, i =>
        {
            var before = (library.Call<int>("number"), library.Call<long>("self"));
            all.SignalAndWait();
            Assert.Equal(before, (library.Call<int>("number"), library.Call<long>("self")));
            all.SignalAndWait();
            return before;
        });
        Assert.Equal(Threads, identities.Select(static i => i.Item1).Distinct().Count());
        Assert.Equal(Threads, identities.Select(static i => i.Item2).Distinct().Count());
        Assert.Equal(Environment.ProcessId, library.Call<int>("process"));
    }

    // (a program names one of them alone, so that the library is asked for its part by either)
    [Theory]
    [InlineData("return __builtin_thread_pointer();")]
    [InlineData("""void *pointer; __asm__("mrs %0, tpidr_el0" : "=r" (pointer)); return pointer;""")]
    [InlineData("""long pointer; __asm__ volatile("mrs %x0, TPIDR_EL0" : "=r" (pointer)); return (void *)pointer;""")]
    public void TheThreadPointerIsTheLibrarys(string body)
    {
        string source =
            $$"""
            #include <pthread.h>
            __attribute__((noinline)) static void *pointer(void) { {{body}} }
            void *where(void) { return pointer(); }

            // What musl has it in, and what it has before it: a struct pthread, which begins with its own address
            extern unsigned long __rilica_thread_pointer;
            int is_the_librarys(void)
            {
                char *self = (char *)pthread_self(), *mine = pointer();
                return (unsigned long)mine == __rilica_thread_pointer && *(char **)self == self && mine > self && mine < self + 1024;
            }
            """;

        // The first that a thread does with the library is to read it, or something else is
        using var library = LinuxProgram.BuildSelfStarting(source, "where", "is_the_librarys");
        using var all = new Barrier(Threads);
        var pointers = OnThreads(Threads, i =>
        {
            Assert.Equal(1, i % 2 == 0 ? 1 : library.Call<int>("is_the_librarys"));
            nint mine = library.Call<nint>("where");
            all.SignalAndWait();
            Assert.Equal(1, library.Call<int>("is_the_librarys"));
            Assert.Equal(mine, library.Call<nint>("where"));
            all.SignalAndWait();
            return mine;
        });
        Assert.DoesNotContain(0, pointers);
        Assert.Equal(Threads, pointers.Distinct().Count());

        // A program with main has one thread, whatever its addresses are
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            using var program = LinuxProgram.BuildWithLibc($"{source}\nint main(void) {{ return where() && where() == pointer() && is_the_librarys() ? 7 : 1; }}", model);
            Assert.Equal(7, program.Run());
        }
    }

    [Fact]
    public void AllocatesForAllThreads()
    {
        using var library = Build(
            """
            // Blocks of all sizes that live for a while, and are freed by the thread that took them or by another
            static void *shelf[64];
            long churn(long rounds, unsigned mine)
            {
                struct block { size_t size; unsigned char first[]; } *own[32] = { 0 };
                unsigned random = mine * 2654435761u;
                for (long i = 0; i < rounds; i++)
                {
                    random = random * 1103515245u + 12345;
                    int at = random >> 8 & 31;
                    size_t size = (random >> 16) % (i % 64 ? 900 : 300000) + 1;
                    struct block *block = own[at];
                    if (block)
                    {
                        if (block->first[0] != mine || block->first[block->size - 1] != mine) return 1;
                        if (random & 1) free(block);
                        else
                        {
                            struct block *other = __atomic_exchange_n(&shelf[at * 2], block, __ATOMIC_ACQ_REL);
                            if (other && other->first[0] != other->first[other->size - 1]) return 2;
                            free(other);
                        }
                    }
                    if (!(own[at] = block = malloc(sizeof *block + size))) return 3;
                    block->size = size;
                    memset(block->first, mine, size);
                }
                for (int i = 0; i < 32; i++) free(own[i]);
                return 0;
            }
            """,
            "churn");

        Assert.All(OnThreads(Threads, i => library.Call<long>("churn", 30_000L, i + 1)), static result => Assert.Equal(0, result));
    }

    [Fact]
    public void AFileIsWrittenByOneThreadAtATime()
    {
        using var library = Build(
            """
            static FILE *file;
            int begin(const char *path) { file = fopen(path, "w"); return file ? 0 : -errno; }
            int end(void) { return fclose(file); }
            void lines(int mine, long count)
            {
                for (long i = 0; i < count; i++) fprintf(file, "%d %s %ld %.2f\n", mine, "of a thread", i, i / 4.0);
            }
            void pairs(int mine, long count)
            {
                for (long i = 0; i < count; i++)
                {
                    flockfile(file);
                    fprintf(file, "%d %s", mine, "in ");
                    sched_yield();
                    fprintf(file, "two %ld\n", i);
                    funlockfile(file);
                }
            }
            """,
            "begin", "end", "lines", "pairs");
        const int Count = 2000;
        string path = Path.Combine(_directory, "lines.txt");
        nint name = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8(path);
        Assert.Equal(0, library.Call<int>("begin", name));
        System.Runtime.InteropServices.Marshal.FreeCoTaskMem(name);
        OnThreads(Threads, i => library.Call<object?>(i % 2 == 0 ? "lines" : "pairs", i, (long)Count));
        Assert.Equal(0, library.Call<int>("end"));

        // Every line is whole, and those of one thread are in its order
        var lines = File.ReadLines(path).ToLookup(static line => line[0] - '0');
        for (int i = 0; i < Threads; i++)
        {
            Assert.Equal(
                Enumerable.Range(0, Count).Select(n => i % 2 == 0 ? FormattableString.Invariant($"{i} of a thread {n} {n / 4.0:F2}") : $"{i} in two {n}"),
                lines[i]);
        }
    }

    [Fact]
    public void WaitsForOtherThreads()
    {
        using var library = Build(
            """
            static pthread_mutex_t plain = PTHREAD_MUTEX_INITIALIZER, again, checked;
            static pthread_rwlock_t shared = PTHREAD_RWLOCK_INITIALIZER;
            static pthread_once_t once = PTHREAD_ONCE_INIT;
            static long made, counts[4];
            static int of_type(pthread_mutex_t *mutex, int type)
            {
                pthread_mutexattr_t attributes;
                return pthread_mutexattr_init(&attributes) || pthread_mutexattr_settype(&attributes, type) || pthread_mutex_init(mutex, &attributes);
            }
            static void make(void)
            {
                usleep(20000);
                if (!of_type(&again, PTHREAD_MUTEX_RECURSIVE) && !of_type(&checked, PTHREAD_MUTEX_ERRORCHECK)) made++;
            }
            static void add(long *count) { long before = *(volatile long *)count; if (before % 64 == 0) sched_yield(); *(volatile long *)count = before + 1; }

            long count_up(long rounds)
            {
                pthread_once(&once, make);
                if (made != 1) return -1;
                for (long i = 0; i < rounds; i++)
                {
                    pthread_mutex_lock(&plain); add(&counts[0]); pthread_mutex_unlock(&plain);
                    pthread_mutex_lock(&again); pthread_mutex_lock(&again); add(&counts[1]); pthread_mutex_unlock(&again); pthread_mutex_unlock(&again);
                    if (pthread_mutex_lock(&checked) || pthread_mutex_lock(&checked) != EDEADLK) return -2;
                    add(&counts[2]);
                    if (pthread_mutex_unlock(&checked)) return -3;
                    if (i % 8) { pthread_rwlock_rdlock(&shared); if (counts[3] < 0) return -4; }
                    else { pthread_rwlock_wrlock(&shared); add(&counts[3]); }
                    pthread_rwlock_unlock(&shared);
                }
                return 0;
            }
            long counted(int i) { return counts[i]; }

            // A queue of one place: who puts waits for who takes, and the other way round
            static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
            static pthread_cond_t filled = PTHREAD_COND_INITIALIZER, emptied = PTHREAD_COND_INITIALIZER;
            static long place;
            long put(long rounds)
            {
                for (long i = 1; i <= rounds; i++)
                {
                    pthread_mutex_lock(&lock);
                    while (place) pthread_cond_wait(&emptied, &lock);
                    place = i;
                    pthread_cond_signal(&filled);
                    pthread_mutex_unlock(&lock);
                }
                return 0;
            }
            long take(long rounds)
            {
                long sum = 0;
                for (long i = 1; i <= rounds; i++)
                {
                    pthread_mutex_lock(&lock);
                    while (!place) pthread_cond_wait(&filled, &lock);
                    sum += place;
                    place = 0;
                    pthread_cond_signal(&emptied);
                    pthread_mutex_unlock(&lock);
                }
                return sum;
            }

            // Threads that go on when all of them are there: the last to come wakes the others
            static pthread_mutex_t door = PTHREAD_MUTEX_INITIALIZER;
            static pthread_cond_t complete = PTHREAD_COND_INITIALIZER;
            static pthread_barrier_t barrier;
            static int come;
            static long times;
            int expect(int count) { return pthread_barrier_init(&barrier, NULL, count); }
            long meet(long rounds, int count)
            {
                long last = 0;
                for (long i = 0; i < rounds; i++)
                {
                    pthread_mutex_lock(&door);
                    if (++come == count) { come = 0; times++; pthread_cond_broadcast(&complete); }
                    else while (times == i) pthread_cond_wait(&complete, &door);
                    pthread_mutex_unlock(&door);
                    if (times != i + 1) return -1;
                    last += pthread_barrier_wait(&barrier) == PTHREAD_BARRIER_SERIAL_THREAD;
                }
                return last;
            }

            // Nobody comes: the time is up, and not before
            static pthread_cond_t never = PTHREAD_COND_INITIALIZER;
            long wait_in_vain(long milliseconds)
            {
                static pthread_mutex_t mutex = PTHREAD_MUTEX_INITIALIZER;
                struct timespec begin, end;
                clock_gettime(CLOCK_REALTIME, &begin);
                end = begin;
                end.tv_nsec += milliseconds * 1000000;
                end.tv_sec += end.tv_nsec / 1000000000;
                end.tv_nsec %= 1000000000;
                pthread_mutex_lock(&mutex);
                int error;
                while (!(error = pthread_cond_timedwait(&never, &mutex, &end)));
                pthread_mutex_unlock(&mutex);
                clock_gettime(CLOCK_REALTIME, &end);
                return error == ETIMEDOUT ? (end.tv_sec - begin.tv_sec) * 1000 + (end.tv_nsec - begin.tv_nsec) / 1000000 : -1;
            }
            """,
            "count_up", "counted", "put", "take", "expect", "meet", "wait_in_vain");

        const long Rounds = 4000;
        Assert.All(OnThreads(Threads, _ => library.Call<long>("count_up", Rounds)), static result => Assert.Equal(0, result));
        Assert.Equal([Rounds * Threads, Rounds * Threads, Rounds * Threads, Rounds / 8 * Threads], Enumerable.Range(0, 4).Select(i => library.Call<long>("counted", i)));

        // Two that put and two that take
        var sums = OnThreads(4, i => library.Call<long>(i % 2 == 0 ? "put" : "take", Rounds));
        Assert.Equal(Rounds * (Rounds + 1), sums.Sum());

        Assert.Equal(0, library.Call<int>("expect", Threads));
        var last = OnThreads(Threads, _ => library.Call<long>("meet", Rounds / 8, Threads));
        Assert.All(last, static times => Assert.InRange(times, 0, Rounds / 8));
        Assert.Equal(Rounds / 8, last.Sum());

        Assert.InRange(library.Call<long>("wait_in_vain", 60L), 60, 30_000);
    }

    [Fact]
    public void AThreadKnowsWhereItsOwnStackIs()
    {
        using var library = Build(
            """
            static pthread_t first;
            void enter(void) { first = pthread_self(); }
            int is_known(void) { pthread_attr_t attributes; return pthread_getattr_np(first, &attributes) == 0; }
            long size(void)
            {
                pthread_attr_t attributes;
                void *low;
                size_t size;
                if (pthread_getattr_np(pthread_self(), &attributes) || pthread_attr_getstack(&attributes, &low, &size)) return -1;
                return (char *)&attributes > (char *)low && (char *)&attributes < (char *)low + size ? size : -2;
            }
            """,
            "enter", "is_known", "size");

        library.Call<object?>("enter");
        Assert.Equal(1, library.Call<int>("is_known"));

        // (a system may give a thread more than it is asked for: glibc hands on the stack of a thread that has ended, as long
        // as that is no more than four times as large)
        long small = SizeWith(1 << 20), large = SizeWith(1 << 24);
        Assert.InRange(small, 900_000, 5 << 20);
        Assert.InRange(large, 15_000_000, 5 << 24);

        long SizeWith(int bytes)
        {
            long size = 0;
            int isKnown = 1;
            var thread = new Thread(() => (size, isKnown) = (library.Call<long>("size"), library.Call<int>("is_known")), bytes);
            thread.Start();
            thread.Join();

            // Another thread's is an error, and nothing that is not so
            Assert.Equal(0, isKnown);
            return size;
        }
    }

    [Fact]
    public void AThreadThatWaitsDoesNotKeepOthersFromTheHost()
    {
        using var library = Build(
            """
            static volatile int is_waiting;
            static pthread_mutex_t gate = PTHREAD_MUTEX_INITIALIZER;
            void shut(void) { pthread_mutex_lock(&gate); }
            void open(void) { pthread_mutex_unlock(&gate); }
            void pass(void) { is_waiting = 1; pthread_mutex_lock(&gate); pthread_mutex_unlock(&gate); }
            void rest(void) { is_waiting = 1; sleep(3); }
            int has_begun(void) { return is_waiting; }
            long time_of_host(void) { struct timespec t; return clock_gettime(CLOCK_MONOTONIC, &t) ? -1 : t.tv_sec * 1000 + t.tv_nsec / 1000000; }
            """,
            "shut", "open", "pass", "rest", "has_begun", "time_of_host");

        library.Call<object?>("shut");
        var waiting = new Thread(() => library.Call<object?>("pass"));
        waiting.Start();
        SpinWait.SpinUntil(() => library.Call<int>("has_begun") != 0);
        long before = library.Call<long>("time_of_host");
        Thread.Sleep(20);
        Assert.InRange(library.Call<long>("time_of_host") - before, 15, 30_000);
        Assert.True(waiting.IsAlive);
        library.Call<object?>("open");
        Assert.True(waiting.Join(TimeSpan.FromSeconds(30)));

        var resting = new Thread(() => library.Call<object?>("rest"));
        resting.Start();
        Assert.True(library.Call<long>("time_of_host") >= 0);
        Thread.Sleep(50);
        Assert.True(library.Call<long>("time_of_host") >= 0 && resting.IsAlive);
        Assert.True(resting.Join(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void IsGivenFunctionsOfItsOwnByItsCaller()
    {
        // As a library is told how to free what it was given: the function is musl's, and the caller has only the export
        using var library = Build(
            """
            static void *kept; static void (*kept_free)(void *); static int count;
            void keep(void *value, void (*release)(void *)) { if (kept_free) { kept_free(kept); count++; } kept = value; kept_free = release; }
            int released(void) { return count; }
            void *allocate(long size) { return malloc(size); }
            void discard(void *value) { free(value); }
            """,
            "keep", "released", "allocate", "free");
        var user = library.LoadUser(
            """
            using System.Collections.Generic;
            using Rilica.Test.Program;
            public static unsafe class User
            {
                static readonly void* s_free = FunctionPointers.free();
                public static int Turns(int count)
                {
                    var places = new HashSet<nint>();
                    for (int i = 0; i < count; i++)
                    {
                        void* value = Exports.allocate(1000);
                        places.Add((nint)value);
                        Exports.keep(value, s_free);
                    }

                    // (what is freed is given out again: each would have a place of its own otherwise)
                    Exports.keep(null, null);
                    return places.Count < count / 2 ? Exports.released() : -places.Count;
                }
            }
            """).GetType("User")!;
        Assert.Equal(2000, (int)user.GetMethod("Turns")!.Invoke(null, [2000])!);

        // What starts the library is nobody else's to call, though its type is one that is called
        Assert.Equal(["free"], library.Type("FunctionPointers").GetMethods().Where(static m => m.IsStatic).Select(static m => m.Name));
    }

    [Fact]
    public void CallsMethodsOfItsCallerOnTheirThreads()
    {
        // musl's own functions are given a method: qsort, qsort_r with something of the caller's, and pthread_once
        using var library = Build(
            """
            int once(void (*make)(void)) { static pthread_once_t control = PTHREAD_ONCE_INIT; pthread_once(&control, make); return errno; }
            void set_error(int error) { errno = error; }
            void sort(int *values, long count, int (*compare)(const void *, const void *)) { qsort(values, count, sizeof *values, compare); }
            void sort_by(int *values, long count, int (*compare)(const void *, const void *, void *), void *state) { qsort_r(values, count, sizeof *values, compare, state); }
            """,
            "sort", "sort_by", "once", "set_error");
        var user = library.LoadUser(
            """
            using System;
            using System.Runtime.InteropServices;
            using System.Threading;
            using Rilica.Test.Program;
            public static unsafe class User
            {
                public static int Made;
                static readonly void* s_compare = Callbacks.Create(&Compare), s_compareBy = Callbacks.Create(&CompareBy), s_make = Callbacks.Create(&Make);
                static int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);

                // (what the caller has is passed as C passes it: a pointer that only the method looks behind)
                static int CompareBy(void* a, void* b, void* state)
                {
                    var turns = (int[])GCHandle.FromIntPtr((nint)state).Target!;
                    turns[0]++;
                    return (*(int*)b).CompareTo(*(int*)a);
                }

                // (a method may call the library that calls it)
                static void Make() { Thread.Sleep(20); Made++; Exports.set_error(12); }

                public static bool Sorts(int seed)
                {
                    int[] values = new int[5000], expected = new int[5000], turns = new int[1];
                    var random = new Random(seed);
                    for (int i = 0; i < values.Length; i++) values[i] = expected[i] = random.Next();
                    Array.Sort(expected);
                    fixed (int* p = values) Exports.sort(p, values.Length, s_compare);
                    if (!values.AsSpan().SequenceEqual(expected)) return false;
                    var handle = GCHandle.Alloc(turns);
                    fixed (int* p = values) Exports.sort_by(p, values.Length, s_compareBy, (void*)GCHandle.ToIntPtr(handle));
                    handle.Free();
                    expected.AsSpan().Reverse();
                    return values.AsSpan().SequenceEqual(expected) && turns[0] >= values.Length;
                }

                public static int Once() => Exports.once(s_make);
            }
            """).GetType("User")!;

        var sorts = user.GetMethod("Sorts")!.CreateDelegate<Func<int, bool>>();
        Assert.All(OnThreads(Threads, i => Enumerable.Range(i * 10, 10).All(sorts)), Assert.True);

        // (errno is that of the one thread that made it)
        var once = user.GetMethod("Once")!.CreateDelegate<Func<int>>();
        Assert.Equal(12, OnThreads(Threads, _ => once()).Sum());
        Assert.Equal(1, (int)user.GetField("Made")!.GetValue(null)!);
    }

    [Fact]
    public void EachThreadHasItsThreadLocalVariables()
    {
        using var library = Build(
            """
            static pthread_mutex_t mutex = PTHREAD_MUTEX_INITIALIZER;
            static long total;
            static const char *const names[] = { "none", "first" };
            static _Thread_local const char *const *name = names;
            static _Thread_local long held;
            static _Thread_local char *kept;

            // The thread whose call starts the library runs this: its variables are made before the first export runs
            __attribute__((constructor)) static void construct(void) { name++; kept = strdup("constructed"); }

            int is_first(void) { return !strcmp(*name, "first") && !strcmp(kept, "constructed") ? 1 : strcmp(*name, "none") || kept ? -1 : 0; }

            // An export that ends with a mutex held, for which other threads wait inside of the library
            void take(void) { pthread_mutex_lock(&mutex); held++; }
            long give(long add) { long before = total; sched_yield(); total = before + add; long mine = held--; pthread_mutex_unlock(&mutex); return mine; }
            long sum(void) { return total; }

            long keep(long rounds, long mine)
            {
                long wrong = 0;
                for (long i = 0; i < rounds; i++)
                {
                    free(kept);
                    if (asprintf(&kept, "%ld of %ld", i, mine) < 0) return -1;
                    sched_yield();
                    wrong += strtol(kept, NULL, 10) != i || strtol(strrchr(kept, ' '), NULL, 10) != mine;
                }
                return wrong;
            }
            """,
            "is_first", "take", "give", "sum", "keep");
        Assert.Equal(1, library.Call<int>("is_first"));
        var take = library.Type("Exports").GetMethod("take")!.CreateDelegate<Action>();
        var give = library.Type("Exports").GetMethod("give")!.CreateDelegate<Func<long, long>>();
        Assert.All(OnThreads(Threads, i =>
        {
            int first = library.Call<int>("is_first");
            long held = 0;
            for (int round = 0; round < 200; round++)
            {
                take();
                Thread.Yield();
                held += give(i);
            }

            return (first, held, library.Call<long>("keep", 500L, (long)i));
        }), static result => Assert.Equal((0, 200, 0), result));
        Assert.Equal(200 * Enumerable.Range(0, Threads).Sum(), library.Call<long>("sum"));
        Assert.Equal(1, library.Call<int>("is_first"));
    }

    [Fact]
    public void AProgramWithMainIsOneThreads()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <stdlib.h>
            int error(void) { errno = 5; return errno; }
            int main(void) { return error() == 5 && malloc(10) ? 7 : 1; }
            """,
            AddressModel.Host, "crt1.o", ["_start_c", "error"]);
        Assert.Equal(7, program.Run());
        Assert.Equal(5, program.Call<int>("error"));

        Exception? thrown = null;
        var other = new Thread(() => thrown = Record.Exception(() => program.Call<int>("error")));
        other.Start();
        other.Join();
        Assert.Contains("on another thread", Assert.IsType<InvalidOperationException>(thrown).Message);
    }
}
