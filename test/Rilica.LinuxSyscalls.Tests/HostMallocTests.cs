using System.Diagnostics;
using System.Runtime.InteropServices;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The <c>malloc</c> of a program whose pointers are addresses of the host: .NET's <see cref="NativeMemory"/>
/// (<c>eng/musl/src/host</c>) in place of musl's, unless the program has its own or asks for musl's.
/// </summary>
[Collection(typeof(DefaultHostCollection))]
public sealed class HostMallocTests : IDisposable
{
    private const string Heading =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <malloc.h>
        #include <stdint.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <unistd.h>

        """;

    public HostMallocTests() => LinuxSyscallHost.Default = null;

    public void Dispose() => LinuxSyscallHost.Default = null;

    /// <summary>
    /// (Without what clang knows of these functions: it leaves out an allocation that nothing is done with, and takes it
    /// that none of them sets <c>errno</c>.)
    /// </summary>
    private static CompiledProgram Build(string source, params string[] exports) =>
        LinuxProgram.BuildSelfStarting(Heading + source, muslMalloc: false, ["-fno-builtin"], exports);

    [Fact]
    public void AllocatesAsCHasIt()
    {
        using var library = Build(
            """
            #define EVEN(p) (!((uintptr_t)(p) % 16))

            int rules(void)
            {
                // Nothing is something to give back, and no block is nothing to do
                errno = 7;
                char *a = malloc(0), *b = malloc(0);
                if (!a || !b || a == b) return 1;
                free(a), free(b), free(NULL);

                for (size_t size = 1; size < 100000; size = size * 3 + 1)
                {
                    char *p = malloc(size);
                    if (!p || (size >= 16 && !EVEN(p))) return 2;
                    memset(p, 'x', size);
                    if (!(p = realloc(p, size * 5)) || p[0] != 'x' || p[size - 1] != 'x') return 3;
                    if (!(p = realloc(p, size / 2 + 1)) || p[size / 2] != 'x') return 4;
                    free(p);
                    if (!(p = calloc(size, 3))) return 5;
                    for (size_t i = 0; i < size * 3; i++) if (p[i]) return 6;
                    memset(p, 'y', size * 3);
                    free(p);
                }

                // (as musl has it: a block of no size, and not NULL)
                a = realloc(NULL, 10);
                if (!a || !(a = realloc(a, 0))) return 7;
                free(a);
                if (!(a = calloc(0, 5))) return 8;
                free(a);
                if (!(a = reallocarray(NULL, 7, 9))) return 9;
                free(a);
                return errno == 7 ? 0 : 10;
            }

            int refusals(void)
            {
                volatile size_t most = SIZE_MAX, half = (size_t)1 << 63, large = (size_t)1 << 60, part = (size_t)1 << 33;
                char *kept = malloc(5);
                strcpy(kept, "kept");
            #define REFUSED(call) (errno = 0, !(call) && errno == ENOMEM)
                if (!REFUSED(malloc(most)) || !REFUSED(malloc(half)) || !REFUSED(malloc(large))) return 1;
                if (!REFUSED(calloc(part, part)) || !REFUSED(calloc(large, 1)) || !REFUSED(calloc(3, half))) return 2;
                if (!REFUSED(realloc(kept, large)) || !REFUSED(reallocarray(kept, part, part)) || strcmp(kept, "kept")) return 3;
                if (!REFUSED(aligned_alloc(64, large)) || !REFUSED(aligned_alloc(64, most)) || !REFUSED(aligned_alloc(half, 64))) return 4;
                free(kept);

                errno = 0;
                if (aligned_alloc(24, 24) || errno != EINVAL) return 5;
                errno = 0;
                void *result = &result;
                if (posix_memalign(&result, 4, 8) != EINVAL || posix_memalign(&result, 24, 8) != EINVAL) return 6;
                if (posix_memalign(&result, 64, large) != ENOMEM || result != &result) return 7;
                return 0;
            }
            """, "rules", "refusals");
        Assert.Equal(0, library.Call<int>("rules"));
        Assert.Equal(0, library.Call<int>("refusals"));
    }

    [Fact]
    public void AlignsAndTakesBackWhatIsAligned()
    {
        // .NET gives such a block back in a way of its own, and C has one free for all
        using var library = Build(
            """
            int aligned(void)
            {
                void *blocks[40];
                for (int round = 0; round < 3; round++)
                {
                    int count = 0;
                    for (size_t alignment = 1; alignment <= 1 << 20; alignment *= 2)
                    {
                        char *p = aligned_alloc(alignment, 100);
                        if (!p || (uintptr_t)p % alignment) return 1;
                        memset(p, count, 100);
                        blocks[count++] = p;
                    }

                    // Ones that are not aligned are among them, some at a place that is by chance
                    for (int i = 0; i < 100; i++) free(malloc(1000 + i * 16));
                    for (int i = 0; i < count; i++)
                    {
                        char *p = blocks[i];
                        if (p[0] != i || p[99] != i) return 2;
                        if (i % 2)
                        {
                            if (!(p = realloc(p, i % 4 == 1 ? 5000 : 50)) || p[0] != i || p[i % 4 == 1 ? 99 : 49] != i) return 3;
                        }
                        free(p);
                    }
                }

                void *p;
                errno = 7;
                if (posix_memalign(&p, 8, 24) || posix_memalign(&blocks[0], 4096, 1) || (uintptr_t)blocks[0] % 4096 || errno != 7) return 4;
                free(p), free(blocks[0]);
                if (!(p = memalign(128, 0)) || (uintptr_t)p % 128) return 5;
                free(p);
                if (!(p = valloc(10)) || (uintptr_t)p % 4096) return 6;
                free(p);
                return 0;
            }
            """, "aligned");
        Assert.Equal(0, library.Call<int>("aligned"));
    }

    [Fact]
    public void IsWhatTheLibraryUsesTooAndLeavesItsOwnOut()
    {
        using var library = Build(
            """
            int functions(void)
            {
                char *copy = strdup("a copy"), *printed = NULL, *line = NULL, *kept = NULL;
                size_t room = 0, length = 0;
                if (!copy || strcmp(copy, "a copy")) return 1;
                free(copy);
                if (asprintf(&printed, "%s %d", "printed", 12345) != 13 || strcmp(printed, "printed 12345")) return 2;
                free(printed);
                FILE *file = open_memstream(&kept, &length);
                for (int i = 0; i < 1000; i++) fprintf(file, "line %d\n", i);
                if (fclose(file) || length != 8890) return 3;
                file = fmemopen(kept, length, "r");
                int lines = 0;
                while (getline(&line, &room, file) > 0) lines++;
                if (fclose(file) || lines != 1000 || strcmp(line, "line 999\n")) return 4;
                free(line), free(kept);
                if (setenv("RILICA_NAME", "a value", 1) || strcmp(getenv("RILICA_NAME"), "a value")) return 5;
                return setenv("RILICA_NAME", "another", 1) || unsetenv("RILICA_NAME") ? 6 : 0;
            }
            """, "functions");
        Assert.Equal(0, library.Call<int>("functions"));

        // (the library is left with none of musl's own that a call of the program's could reach)
        Assert.True(HasHostMalloc(library.Linked));
        Assert.False(HasMuslMalloc(library.Linked));
    }

    [Fact]
    public void WorksWhereTheLibraryNeedsAnAllocatorOfItsOwn()
    {
        // (atexit and the time zone take memory by musl's own names, which are not replaced: both are there then)
        using var library = Build(
            """
            #include <time.h>
            static int ended;
            static void end(void) { ended++; }
            int both(void)
            {
                for (int i = 0; i < 100; i++) if (atexit(end)) return 1;
                setenv("TZ", "JST-9", 1);
                time_t t = 0;
                struct tm *when = localtime(&t);
                if (!when || when->tm_hour != 9) return 2;
                char *p = malloc(1000);
                memset(p, 1, 1000);
                free(p);
                return 0;
            }
            """, "both");
        Assert.Equal(0, library.Call<int>("both"));

        // (what musl's own came with is a weak malloc, which was there before anything asked for free)
        Assert.True(HasMuslMalloc(library.Linked));
        Assert.All(["malloc", "free"], name => Assert.Contains("(host_", library.Linked.Definitions[name].Parent.Name));
    }

    [Fact]
    public void AllocatesForSeveralThreadsAtOnce()
    {
        using var library = Build(
            """
            // A block is freed by the thread that took it or by another, which finds it on a shelf
            static void *shelf[64];
            long churn(long rounds, long mine)
            {
                unsigned random = mine * 2654435761u;
                for (long i = 0; i < rounds; i++)
                {
                    random = random * 1103515245u + 12345;
                    size_t size = 8 + (random >> 16) % (i % 64 ? 900 : 300000);
                    size_t alignment = i % 5 ? 1 : 32 << (random >> 9) % 6;
                    unsigned char *p = alignment > 1 ? aligned_alloc(alignment, size) : i % 3 ? malloc(size) : calloc(1, size);
                    if (!p || (uintptr_t)p % alignment) return 1;
                    p[size - 1] = p[4] = (unsigned char)size;
                    *(int *)p = size;
                    unsigned char *other = __atomic_exchange_n(&shelf[random >> 5 & 63], p, __ATOMIC_ACQ_REL);
                    if (!other) continue;
                    size = *(int *)other;
                    if (other[size - 1] != (unsigned char)size || other[4] != (unsigned char)size) return 2;
                    if (i % 7 == 0 && !(other = realloc(other, size * 2))) return 3;
                    if (*(int *)other != size) return 4;
                    free(other);
                }
                return 0;
            }
            """, "churn");
        long[] results = new long[8];
        var threads = Enumerable.Range(0, results.Length).Select(i => new Thread(() => results[i] = library.Call<long>("churn", 40000L, i + 1L)) { IsBackground = true }).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Assert.All(threads, static thread => Assert.True(thread.Join(TimeSpan.FromSeconds(60))));
        Assert.All(results, static result => Assert.Equal(0, result));
    }

    [Fact]
    public unsafe void ABlockIsTheCallersToGiveBackAndTheOtherWayRound()
    {
        using var library = Build(
            """
            char *copy_of(const char *text) { return strdup(text); }
            long length_and_free(char *text) { long length = strlen(text); free(text); return length; }
            char *longer(char *text) { text = realloc(text, 100000); strcat(text, " and more"); return text; }
            char *aligned(void) { return strcpy(aligned_alloc(4096, 100), "aligned"); }
            """, "copy_of", "length_and_free", "longer", "aligned", "free");
        fixed (byte* text = "from C#\0"u8)
        {
            byte* copy = (byte*)library.Call<nint>("copy_of", (nint)text);
            Assert.Equal("from C#", Marshal.PtrToStringUTF8((nint)copy));
            copy = (byte*)NativeMemory.Realloc(copy, 5000);
            Assert.Equal("from C#", Marshal.PtrToStringUTF8((nint)copy));
            NativeMemory.Free(copy);

            byte* own = (byte*)NativeMemory.Alloc(8);
            new ReadOnlySpan<byte>(text, 8).CopyTo(new Span<byte>(own, 8));
            own = (byte*)library.Call<nint>("longer", (nint)own);
            Assert.Equal("from C# and more", Marshal.PtrToStringUTF8((nint)own));
            Assert.Equal(16, library.Call<long>("length_and_free", (nint)own));

            // (one that is aligned goes back to the library, which knows it)
            nint aligned = library.Call<nint>("aligned");
            Assert.Equal(0, aligned % 4096);
            Assert.Equal("aligned", Marshal.PtrToStringUTF8(aligned));
            library.Call("free", aligned);
        }
    }

    [Fact]
    public unsafe void SaysHowLargeABlockIs()
    {
        using var library = Build(
            """
            // All that a block is said to hold can be written and is still there when the block has moved
            static int holds(char *p, size_t least)
            {
                size_t size = malloc_usable_size(p);
                if (!p || size < least || size > least * 2 + 4096) return 0;
                memset(p, 'x', size);
                if (!(p = realloc(p, size + 100000))) return 0;
                for (size_t i = 0; i < size; i++) if (p[i] != 'x') return 0;
                if (malloc_usable_size(p) < size + 100000) return 0;
                free(p);
                return 1;
            }

            int sizes(void)
            {
                if (malloc_usable_size(NULL)) return 1;
                for (size_t round = 0; round < 2; round++)
                {
                    // (in the second round there have been aligned blocks, and others are looked for among them)
                    for (size_t size = 1; size < 3000000; size += size / 3 + 1)
                    {
                        if (!holds(malloc(size), size)) return 2;
                        if (!holds(calloc(size, 2), size * 2)) return 3;
                        if (!holds(realloc(malloc(size * 2), size), size)) return 4;
                        if (round && !holds(memalign(4096, size), size)) return 5;
                        if (round && !holds(memalign(16, size), size)) return 6;
                    }
                    char *copy = strdup("a text of the library's"), *aligned = memalign(64, 100);
                    if (malloc_usable_size(copy) < 24 || malloc_usable_size(aligned) < 100) return 7;
                    free(aligned);
                    if (!holds(copy, 24)) return 8;
                }
                return 0;
            }

            long size_of(void *p) { return malloc_usable_size(p); }
            """,
            "sizes", "size_of");
        Assert.Equal(0, library.Call<int>("sizes"));

        // (.NET code's own)
        void* own = NativeMemory.Alloc(1000);
        Assert.InRange(library.Call<long>("size_of", (nint)own), 1000, 4096);
        NativeMemory.Free(own);
    }

    /// <summary>
    /// Threads that ask for sizes all the time, of blocks large and small, while others take and give back memory and the garbage collector
    /// stops them all: it is not told that a thread that asks is away.
    /// </summary>
    [Fact]
    public void SaysHowLargeABlockIsWhileTheCollectorRuns()
    {
        using var library = Build(
            """
            static volatile int stopped;
            void stop(void) { stopped = 1; }
            long ask(long size)
            {
                long rounds = 0;
                for (; !stopped; rounds++)
                {
                    void *p = malloc(size);
                    for (int i = 0; i < 100; i++) if (malloc_usable_size(p) < size) return -1;
                    free(p);
                }
                return rounds;
            }
            """, "ask", "stop");
        long[] results = new long[4];
        long[] sizes = [24, 5000, 300_000, 5_000_000];
        var threads = Enumerable.Range(0, results.Length).Select(i => new Thread(() => results[i] = library.Call<long>("ask", sizes[i])) { IsBackground = true }).ToArray();
        Array.ForEach(threads, static thread => thread.Start());

        // (on a thread of its own, which would wait for one that did not stop)
        var collector = new Thread(static () =>
        {
            for (var timer = Stopwatch.StartNew(); timer.ElapsedMilliseconds < 500;)
            {
                GC.Collect();
                Thread.Sleep(1);
            }
        }) { IsBackground = true };
        collector.Start();
        Assert.True(collector.Join(TimeSpan.FromSeconds(60)));
        library.Call("stop");
        Assert.All(threads, static thread => Assert.True(thread.Join(TimeSpan.FromSeconds(60))));
        Assert.All(results, static result => Assert.InRange(result, 1, long.MaxValue));
    }

    [Fact]
    public void IsForAProgramWithAddressesOfTheHost()
    {
        const string Program = """int main(void) { char *p = strdup("text"); int length = strlen(p); free(p); return length; }""";
        using (var program = LinuxProgram.BuildWithLibc(Heading + Program, AddressModel.Host))
        {
            Assert.True(HasHostMalloc(program.Program.Linked));
            Assert.Equal(4, program.Run());
        }

        // A block of the process's has no address in the memory of the program's own
        using var isolated = LinuxProgram.BuildWithLibc(Heading + Program, AddressModel.Isolated);
        Assert.False(HasHostMalloc(isolated.Program.Linked));
        Assert.True(HasMuslMalloc(isolated.Program.Linked));
        Assert.Equal(4, isolated.Run());
    }

    [Fact]
    public void IsMuslsWhereThatIsLinked()
    {
        using var library = LinuxProgram.BuildSelfStarting(
            Heading + """
            int blocks(void)
            {
                char *copy = strdup("text"), *p = calloc(10, 10), *q = aligned_alloc(4096, 100);
                if (strcmp(copy, "text") || p[99] || (uintptr_t)q % 4096 || malloc_usable_size(p) != 100 || malloc_usable_size(q) != 100) return 1;
                if (!(p = realloc(p, 100000)) || malloc_usable_size(p) != 100000 || p[99]) return 2;
                void *r;
                if (posix_memalign(&r, 64, 10) || !(r = reallocarray(r, 10, 20)) || malloc_usable_size(r) != 200) return 3;
                free(copy), free(p), free(q), free(r);
                return 0;
            }
            """, muslMalloc: true, ["-fno-builtin"], "blocks");
        Assert.Equal(0, library.Call<int>("blocks"));
        Assert.False(HasHostMalloc(library.Linked));
        Assert.True(HasMuslMalloc(library.Linked));
    }

    [Fact]
    public void IsTheProgramsOwnWhereItHasOne()
    {
        // All of it, from a room of the program's
        using var library = Build(
            """
            static _Alignas(64) char room[1 << 20];
            static size_t used;
            static int given, taken;
            static int is_own(void *p) { return (char *)p >= room && (char *)p < room + sizeof room; }
            void *aligned_alloc(size_t align, size_t n)
            {
                used = (used + 16 + align - 1) & -align;
                char *p = room + used;
                ((size_t *)p)[-1] = n;
                used += n;
                given++;
                return p;
            }
            void *malloc(size_t n) { return aligned_alloc(16, n); }
            void *calloc(size_t m, size_t n) { return memset(malloc(m * n), 0, m * n); }
            void *realloc(void *p, size_t n) { return p ? memcpy(malloc(n), p, ((size_t *)p)[-1] < n ? ((size_t *)p)[-1] : n) : malloc(n); }
            void free(void *p) { taken += !!p; }
            size_t malloc_usable_size(void *p) { return ((size_t *)p)[-1]; }

            int own(void)
            {
                char *copy = strdup("a copy"), *printed;
                void *p, *q = memalign(64, 10);
                if (!is_own(copy) || strcmp(copy, "a copy") || given != 2) return 1;
                if (asprintf(&printed, "%d", 12) != 2 || !is_own(printed) || posix_memalign(&p, 64, 10) || !is_own(p) || !is_own(q)) return 2;
                if (!is_own(p = reallocarray(p, 10, 10)) || malloc_usable_size(p) != 100) return 3;
                taken = 0;
                free(copy), free(printed), free(p);
                return taken == 3 ? 0 : 4;
            }
            """, "own");
        Assert.False(HasHostMalloc(library.Linked));
        Assert.Equal(0, library.Call<int>("own"));
    }

    [Fact]
    public void GivesNothingToAFreeThatIsTheProgramsAlone()
    {
        // A program with malloc and free of its own, which it had from C alone: the other functions take from that
        // malloc what they can, and there are none of the host's blocks that its free would be given
        const string Source =
            """
            static _Alignas(16) char room[1 << 16];
            static size_t used;
            static int is_own(void *p) { return (char *)p >= room && (char *)p < room + sizeof room; }
            void *malloc(size_t n) { char *p = room + used; used += (n + 15) & -16; memset(p, 'x', n); return p; }
            void free(void *p) { if (p && !is_own(p)) __builtin_trap(); }

            int parts(void)
            {
                char *p = calloc(10, 10), *q = realloc(NULL, 10), *r = aligned_alloc(16, 10), *copy = strdup("text");
                if (!is_own(p) || !is_own(q) || !is_own(r) || !is_own(copy)) return 1;
                for (int i = 0; i < 100; i++) if (p[i]) return 2;
                void *s = &s;
                errno = 0;
                if (aligned_alloc(64, 10) || errno != ENOMEM || posix_memalign(&s, 64, 10) != ENOMEM) return 3;
                errno = 0;
                if (calloc(SIZE_MAX, 2) || errno != ENOMEM) return 4;
                free(p), free(q), free(r), free(copy);
                return 0;
            }

            // (nobody but the program knows how large its block is)
            void *moved(void) { return realloc(malloc(10), 20); }
            """;
        using var library = Build(Source, "parts", "moved");
        Assert.False(HasHostMalloc(library.Linked));
        Assert.Equal(0, library.Call<int>("parts"));
        Assert.ThrowsAny<Exception>(() => library.Call<nint>("moved"));
    }

    private static bool HasHostMalloc(LinkedProgram program) => program.Imports.Any(static i => i.ImportName == "__rilica_malloc");

    private static bool HasMuslMalloc(LinkedProgram program) => program.Definitions.ContainsKey("__libc_malloc_impl");
}
