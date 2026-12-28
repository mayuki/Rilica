using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

/// <remarks>What assembly has of the system, of the processor and of other threads, in programs with musl.</remarks>
public sealed partial class ExecutableTests
{
    private const string AssemblyOfSystem =
        """
            .globl ask, thread, size_of_zeros, zeros, rounded, control, identity
        // (as C calls it: the number, and three of the arguments)
        ask:
            mov x8, x0
            mov x0, x1
            mov x1, x2
            mov x2, x3
            svc #0
            ret
        thread:
            mrs x0, tpidr_el0
            ret
        size_of_zeros:
            mrs x0, dczid_el0
            tbnz w0, #4, 1f
            and w0, w0, #15
            mov w1, #4
            lsl w0, w1, w0
        1:  ret
        zeros:
            dc zva, x0
            ret
        // (what sets the usual way of rounding, and puts back what was there)
        rounded:
            mrs x9, fpcr
            str x9, [sp, #-16]!
            msr fpcr, xzr
            fadd d0, d0, d1
            ldr x9, [sp], #16
            msr fpcr, x9
            ret
        control:
            msr fpcr, x0
            ret
        identity:
            mrs x1, id_aa64isar0_el1
            mrs x2, id_aa64isar1_el1
            stp x1, x2, [x0]
            mrs x1, id_aa64pfr0_el1
            mrs x2, midr_el1
            stp x1, x2, [x0, #16]
            mrs x1, mpidr_el1
            str x1, [x0, #32]
            ret
        """;

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void AssemblyHasTheSystemAndTheThreadOfC(string model)
    {
        const string source =
            """
            #include <errno.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/syscall.h>
            #include <unistd.h>
            long ask(long, ...); void *thread(void); int size_of_zeros(void); void zeros(void *); double rounded(double, double);
            static _Alignas(64) char lines[192];
            static long ask_in_c(long number, long only)
            {
                register long x8 __asm__("x8") = number;
                register long x0 __asm__("x0") = only;
                __asm__ __volatile__("svc 0" : "=r"(x0) : "r"(x8), "0"(x0) : "memory", "cc");
                return x0;
            }
            int main(void)
            {
                char text[] = "written;";
                printf(" %ld", ask(SYS_write, 1L, (long)text, sizeof text - 1));
                printf(" %d%d", ask(SYS_getpid, 0L, 0L, 0L) == getpid(), ask_in_c(SYS_getpid, 0) == getpid());
                printf(" %d%d", ask(SYS_close, 999L, 0L, 0L) == -EBADF, ask_in_c(SYS_close, 999) == -EBADF);

                // (Linux looks at the lower half of the register)
                printf(" %d", ask((-1L << 32) + SYS_getpid, 0L, 0L, 0L) == getpid());
                printf(" thread %d", thread() == __builtin_thread_pointer());
                memset(lines, 1, sizeof lines);
                zeros(lines + 100);
                int around = 0, within = 0;
                for (int i = 0; i < sizeof lines; i++) *(i / 64 == 1 ? &within : &around) += lines[i];
                printf(" zeros %d %d %d", size_of_zeros(), around, within);
                printf(" rounded %d", rounded(0.1, 0.2) == 0.1 + 0.2);
            }
            """;
        Assert.Equal(0, CompileWithAssembly(["--executable", "--address-model", model], source, AssemblyOfSystem));
        Assert.Equal((0, "written; 8 11 11 1 thread 1 zeros 64 128 0 rounded 1", ""), Run());
    }

    /// <summary>The C library's own functions with variable arguments: one that hands them on, and those that read just one.</summary>
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void AssemblyPrintsAndOpensFiles(string model)
    {
        const string assembly =
            """
                .globl print, make, flags_of
            // printf("%s %d %.2f %ld %g|", "text", -7, 2.5, x0, d0)
            print:
                stp x29, x30, [sp, #-16]!
                mov x3, x0
                fmov d1, d0
                fmov d0, #2.5
                adrp x0, format
                add x0, x0, :lo12:format
                adrp x1, text
                add x1, x1, :lo12:text
                mov w2, #-7
                bl printf
                ldp x29, x30, [sp], #16
                ret
            // open(x0, O_CREAT | O_EXCL | O_RDWR, 0640)
            make:
                mov w1, #0302
                mov w2, #0640
                b open
            // fcntl(x0, F_GETFL), which looks for an argument that there is not
            flags_of:
                mov w1, #3
                b fcntl
                .section .rodata
            format: .asciz "%s %d %.2f %ld %g|"
            text: .asciz "text"
            """;
        const string source =
            """
            #include <fcntl.h>
            #include <stdio.h>
            #include <sys/stat.h>
            #include <unistd.h>
            int print(long, double), make(const char *), flags_of(int);
            int main(void)
            {
                int length = print(1L << 40, 1e-7);
                int made = make("made");
                struct stat about;
                printf("%d %d %o %d", length, made > 0 && fstat(made, &about) == 0, about.st_mode & 0600, (flags_of(made) & O_ACCMODE) == O_RDWR);
                printf(" %d", make("made"));
                unlink("made");
            }
            """;
        Assert.Equal(0, CompileWithAssembly(["--executable", "--address-model", model], source, assembly));
        Assert.Equal((0, "text -7 2.50 1099511627776 1e-07|33 1 600 1 -1", ""), Run());
    }

    [Theory]
    [InlineData("+crypto")]
    [InlineData("-crypto")]
    [InlineData("-crypto,+aes")]
    public void WhatTheProcessorSaysOfItselfIsWhatLinuxTells(string setting)
    {
        // The registers by Arm's description of them, the bits by that of Linux ("ARM64 ELF hwcaps")
        const string source =
            """
            #include <stdio.h>
            #include <sys/auxv.h>
            void identity(unsigned long *);
            int main(void)
            {
                enum { INSTRUCTIONS, MORE, PROCESSOR, MODEL, PLACE, COUNT };
                static const struct { char name[8]; int of, at, least; unsigned long bit, bit2; } features[] = {
                    { "aes", INSTRUCTIONS, 4, 1, HWCAP_AES }, { "pmull", INSTRUCTIONS, 4, 2, HWCAP_PMULL }, { "sha1", INSTRUCTIONS, 8, 1, HWCAP_SHA1 },
                    { "sha2", INSTRUCTIONS, 12, 1, HWCAP_SHA2 }, { "sha512", INSTRUCTIONS, 12, 2, HWCAP_SHA512 }, { "crc32", INSTRUCTIONS, 16, 1, HWCAP_CRC32 },
                    { "atomics", INSTRUCTIONS, 20, 2, HWCAP_ATOMICS }, { "rdm", INSTRUCTIONS, 28, 1, HWCAP_ASIMDRDM }, { "sha3", INSTRUCTIONS, 32, 1, HWCAP_SHA3 },
                    { "sm3", INSTRUCTIONS, 36, 1, HWCAP_SM3 }, { "sm4", INSTRUCTIONS, 40, 1, HWCAP_SM4 }, { "dp", INSTRUCTIONS, 44, 1, HWCAP_ASIMDDP },
                    { "fhm", INSTRUCTIONS, 48, 1, HWCAP_ASIMDFHM }, { "flagm", INSTRUCTIONS, 52, 1, HWCAP_FLAGM }, { "rng", INSTRUCTIONS, 60, 1, 0, HWCAP2_RNG },
                    { "dcpop", MORE, 0, 1, HWCAP_DCPOP }, { "jscvt", MORE, 12, 1, HWCAP_JSCVT }, { "fcma", MORE, 16, 1, HWCAP_FCMA },
                    { "lrcpc", MORE, 20, 1, HWCAP_LRCPC }, { "frint", MORE, 32, 1, 0, HWCAP2_FRINT }, { "sb", MORE, 36, 1, HWCAP_SB },
                    { "bf16", MORE, 44, 1, 0, HWCAP2_BF16 }, { "i8mm", MORE, 52, 1, 0, HWCAP2_I8MM }, { "sve", PROCESSOR, 32, 1, HWCAP_SVE },
                    { "dit", PROCESSOR, 48, 1, HWCAP_DIT } };
                unsigned long registers[COUNT], bits = getauxval(AT_HWCAP), bits2 = getauxval(AT_HWCAP2);
                identity(registers);
                for (int i = 0; i < sizeof features / sizeof *features; i++)
                {
                    int has = (registers[features[i].of] >> features[i].at & 15) >= features[i].least;
                    if (has != !!(bits & features[i].bit | bits2 & features[i].bit2)) printf("%s %d;", features[i].name, has);
                }

                // (numbers of 16 bits: 1 in place of 0; and 15 where there is no floating point at all)
                unsigned long processor = registers[PROCESSOR];
                printf("%d%d", (processor >> 16 & 15) == !!(bits & HWCAP_FPHP) && bits & HWCAP_FP, (processor >> 20 & 15) == !!(bits & HWCAP_ASIMDHP) && bits & HWCAP_ASIMD);
                printf(" maker %lx", registers[MODEL] >> 24);

                // (which of several processors it is: nothing but the bit that is always 1)
                printf(" place %lx", registers[PLACE]);
            }
            """;
        Assert.Equal(0, CompileWithAssembly(["--executable", $"--machine-cpu={setting}"], source, AssemblyOfSystem));
        Assert.Equal((0, "11 maker 0 place 80000000", ""), Run());
    }

    [Fact]
    public void AWayOfRoundingThatShowsWhenItRunsEndsTheProgram()
    {
        const string source = "#include <stdio.h>\nvoid control(long); int main(void) { control(0); puts(\"usual\"); fflush(stdout); control(1 << 22); puts(\"other\"); }";
        Assert.Equal(0, CompileWithAssembly(["--executable"], source, AssemblyOfSystem));
        var (code, output, error) = Run();
        Assert.NotEqual(0, code);
        Assert.Equal("usual", output.Trim());
        Assert.Contains("fpcr", error);
    }

    private const string AssemblyOfThreads =
        """
            .arch armv8.1-a
            .globl exclusive, ordered, pair, added, lock, unlock, wait_loaded, wait_yielding, wait_through, value, value_through, tell_and_look, thread
            .globl value_of_vector, any_of_vector, value_of_double, value_of_two
        exclusive:
        1:  ldxr w2, [x0]
            add w2, w2, #1
            stxr w3, w2, [x0]
            cbnz w3, 1b
            subs w1, w1, #1
            b.ne 1b
            ret
        ordered:
        1:  ldaxr x2, [x0]
            add x2, x2, #1
            stlxr w3, x2, [x0]
            cbnz w3, 1b
            subs w1, w1, #1
            b.ne 1b
            ret
        pair:
        1:  ldxp w2, w3, [x0]
            add w2, w2, #1
            sub w3, w3, #1
            stxp w4, w2, w3, [x0]
            cbnz w4, 1b
            subs w1, w1, #1
            b.ne 1b
            ret
        added:
            mov w2, #1
        1:  ldadd w2, w3, [x0]
            subs w1, w1, #1
            b.ne 1b
            ret
        lock:
            mov w1, #1
        1:  ldaxr w2, [x0]
            cbnz w2, 2f
            stxr w3, w1, [x0]
            cbnz w3, 1b
            ret
        2:  yield
            b 1b
        unlock:
            stlr wzr, [x0]
            ret
        wait_loaded:
        1:  ldr w1, [x0]
            cbz w1, 1b
            ret
        wait_yielding:
            b 2f
        1:  yield
        2:  ldrb w1, [x0]
            cbz w1, 1b
            ret
        wait_through:
        1:  ldr x1, [x0]
            ldr w1, [x1, #4]
            cbz w1, 1b
            ret
        value:
            ldr w0, [x0]
            ret
        value_through:
            ldr x0, [x0]
            ldr w0, [x0, #4]
            ret
        value_of_vector:
            ldr q0, [x0]
            umov w0, v0.s[0]
            ret
        any_of_vector:
            ldr q0, [x0]
            umaxv b0, v0.16b
            fmov w0, s0
            ret
        value_of_double:
            ldr d0, [x0]
            fmov x0, d0
            ret
        value_of_two:
            ld1 {v0.16b, v1.16b}, [x0]
            orr v0.16b, v0.16b, v1.16b
            umov w0, v0.s[0]
            ret
        tell_and_look:
            mov w2, #1
            stlr w2, [x0]
            ldar w0, [x1]
            ret
        thread:
            mrs x0, tpidr_el0
            ret
        """;

    [Fact]
    public void AStoreIsSeenByOthersBeforeTheThreadLoadsWhatComesAfterIt()
    {
        // (each of two threads tells that it has come, and looks whether the other one has: one of them has to see it. A processor
        // of either kind may load before the store is seen, unless it is told not to)
        const string source =
            """
            #include <pthread.h>
            #include <stdio.h>
            int tell_and_look(int *, int *); void *thread(void);
            enum { ROUNDS = 200000 };
            static struct { _Alignas(128) int here; } told[2];
            static _Atomic int round[2]; static int seen[2][ROUNDS]; static void *threads[2]; static int isOwn[2];
            static void *meet(void *which)
            {
                int own = (int)(long)which, other = !own;
                threads[own] = thread();
                isOwn[own] = thread() == __builtin_thread_pointer();
                for (int i = 0; i < ROUNDS; i++)
                {
                    // Each clears its own before both begin
                    told[own].here = 0;
                    round[own]++;
                    while (round[other] < 2 * i + 1) { }
                    seen[own][i] = tell_and_look(&told[own].here, &told[other].here);
                    round[own]++;
                    while (round[other] < 2 * i + 2) { }
                }

                return 0;
            }
            int main(void)
            {
                pthread_t other;
                if (pthread_create(&other, 0, meet, (void *)1)) return 1;
                meet(0);
                pthread_join(other, 0);
                int missed = 0;
                for (int i = 0; i < ROUNDS; i++) missed += !seen[0][i] && !seen[1][i];
                printf("%d %d%d%d", missed, isOwn[0], isOwn[1], threads[0] != threads[1]);
            }
            """;
        Assert.Equal(0, CompileWithAssembly(["--executable"], source, AssemblyOfThreads));
        Assert.Equal((0, "0 111", ""), Run());
    }

    [Fact]
    public void ThreadsCountTogetherInAssembly()
    {
        const string source =
            """
            #include <pthread.h>
            #include <stdio.h>
            void exclusive(int *, int), ordered(long *, int), pair(int *, int), added(int *, int), lock(int *), unlock(int *);
            static int one, two[2] __attribute__((aligned(8))), three, held; static long four, five;
            static void *count(void *times)
            {
                int n = (int)(long)times;
                exclusive(&one, n), pair(two, n), added(&three, n), ordered(&four, n);
                for (int i = 0; i < n; i++) { lock(&held); five++; unlock(&held); }
                return 0;
            }
            int main(void)
            {
                pthread_t threads[4];
                for (int i = 0; i < 4; i++) if (pthread_create(&threads[i], 0, count, (void *)50000L)) return 1;
                for (int i = 0; i < 4; i++) if (pthread_join(threads[i], 0)) return 2;
                printf("%d %d %d %d %ld %ld", one, two[0], two[1], three, four, five);
            }
            """;
        Assert.Equal(0, CompileWithAssembly(["--executable"], source, AssemblyOfThreads));
        Assert.Equal((0, "200000 200000 -200000 200000 200000 200000", ""), Run());
    }

    // (Nothing in these loops is a system call. Where nobody looks for signals, those that count end after some seconds.)
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void ALoopThatWaitsForTheHandlerOfASignalEnds(string model)
    {
        const string assembly =
            """
                .globl wait_loading, wait_counting, wait_storing_first, wait_calling, wait_in_frame, count_and_load
            wait_loading:
            1:  ldr w1, [x0]
                cbz w1, 1b
                mov w0, w1
                ret
            wait_counting:
                mov x3, #0
            1:  ldr w1, [x0]
                cbnz w1, 2f
                ldr x2, [x0, #8]
                add x2, x2, #1
                str x2, [x0, #8]
                add x3, x3, #1
                tbz x3, #33, 1b
            2:  mov w0, w1
                ret
            wait_storing_first:
                mov x2, #0
            1:  str x2, [x0, #8]
                add x2, x2, #1
                ldr w1, [x0]
                cmp w1, #0
                b.ne 2f
                tbz x2, #33, 1b
            2:  mov w0, w1
                ret
            wait_calling:
                mov x15, x30
                mov x14, x0
                mov x13, #0
            1:  mov x0, x14
                bl load
                add x13, x13, #1
                cbnz w0, 2f
                tbz x13, #33, 1b
            2:  ret x15
            load:
                ldr w0, [x0]
                ret
            wait_in_frame:
                sub sp, sp, #16
                str xzr, [sp, #8]
                mov x3, #0
            1:  ldr w1, [x0]
                str x1, [sp, #8]
                str x3, [x0, #8]
                add x3, x3, #1
                ldr x1, [sp, #8]
                cbnz x1, 2f
                tbz x3, #33, 1b
            2:  ldr x0, [sp, #8]
                add sp, sp, #16
                ret
            count_and_load:
                ldr x2, [x0, #8]
                add x2, x2, #1
                str x2, [x0, #8]
                ldr w0, [x0]
                ret
            """;
        const string source =
            """
            #include <signal.h>
            #include <stdio.h>
            #include <sys/time.h>
            struct place { volatile sig_atomic_t stop; volatile long rounds; } place;
            int wait_loading(struct place *), wait_counting(struct place *), wait_storing_first(struct place *), wait_calling(struct place *), wait_in_frame(struct place *);
            int count_and_load(struct place *);
            static void stop(int signal) { place.stop = 1; }
            static void after(int milliseconds) { place.stop = place.rounds = 0; setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 0 }, { 0, milliseconds * 1000 } }, 0); }
            int main(void)
            {
                struct sigaction action = { .sa_handler = stop };
                sigaction(SIGALRM, &action, 0);
                after(100); printf("%d", wait_loading(&place));
                after(100); printf("%d", wait_counting(&place));
                after(100); printf("%d", wait_storing_first(&place));
                after(100); printf("%d", wait_calling(&place));
                after(100); printf("%d", wait_in_frame(&place));
                int found = 0;
                after(100); for (long i = 0; !found && i < 4000000000; i++) found = count_and_load(&place);
                printf("%d", found);
            }
            """;
        Assert.Equal(0, CompileWithAssembly(["--executable", "--address-model", model], source, assembly));
        Assert.Equal((0, "111111", ""), Run());
    }

    // (each of the threads looks at the place for some time before the value is there, so that its loop is optimized then)
    [Fact]
    public void ALoopThatWaitsForAnotherThreadSeesWhatItStores()
    {
        const string source =
            """
            #include <pthread.h>
            #include <stdio.h>
            #include <unistd.h>
            void wait_loaded(int *), wait_yielding(int *), wait_through(int **); int value(int *), value_through(int **);
            int value_of_vector(void *), any_of_vector(void *), value_of_double(void *), value_of_two(void *);
            static _Alignas(16) int flags[8]; static int flag, others[2], *place = others; static _Atomic int ended;
            static void *wait(void *how)
            {
                int found;
                switch ((long)how)
                {
                    case 0: wait_loaded(&flag); break;
                    case 1: wait_yielding(&flag); break;
                    case 2: wait_through(&place); break;
                    case 3: while (!value(&flag)) { } break;
                    case 4: while (!value_through(&place)) { } break;
                    case 5: do __asm__ __volatile__("ldr %w0, [%1]" : "=r"(found) : "r"(&flag) : "memory"); while (!found); break;
                    case 6: do __asm__ __volatile__("ldr %w0, %1" : "=r"(found) : "Q"(flag)); while (!found); break;
                    case 7: while (!value_of_vector(flags)) { } break;
                    case 8: while (!any_of_vector(flags)) { } break;
                    case 9: while (!value_of_double(flags)) { } break;
                    case 10: while (!value_of_two(flags)) { } break;
                }

                ended |= 1 << (long)how;
                return 0;
            }
            int main(void)
            {
                enum { WAYS = 11 };
                pthread_t threads[WAYS];
                for (long i = 0; i < WAYS; i++) if (pthread_create(&threads[i], 0, wait, (void *)i)) return 1;
                usleep(500000);
                flag = others[1] = flags[0] = 1;
                for (int i = 0; i < 100 && ended != (1 << WAYS) - 1; i++) usleep(100000);
                printf("%x", ended);
                fflush(stdout);
                _exit(0);
            }
            """;
        Assert.Equal(0, CompileWithAssembly(["--executable"], source, AssemblyOfThreads));
        Assert.Equal((0, "7ff", ""), Run());
    }
}
