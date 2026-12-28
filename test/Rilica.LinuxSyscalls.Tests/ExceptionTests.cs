using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Exceptions of C++ in programs that have a C library and threads: what they pass there, and how a program ends that does not
/// catch one.
/// </summary>
[Collection(typeof(DefaultHostCollection))]
public sealed class ExceptionTests : IDisposable
{
    private const string Heading =
        """
        #include <pthread.h>
        #include <setjmp.h>
        #include <signal.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <unistd.h>
        #define NOINLINE __attribute__((noinline))
        #define CHECK(condition) do { if (!(condition)) { printf("line %d: %s\n", __LINE__, #condition); exit(1); } } while (0)
        extern "C" int exceptions_alive(void);

        // What C++'s own library says and does when nothing catches an exception
        namespace std {
          [[noreturn]] void terminate() noexcept {
            try { throw; } catch (int e) { printf("terminates for %d\n", e); } catch (...) { puts("terminates"); }
            fflush(stdout);
            abort();
          }
        }

        struct Says { const char *what; ~Says() { printf("%s ends\n", what); } };
        static NOINLINE void throws(int value) { if (value) throw value; }

        """;

    public ExceptionTests() => LinuxSyscallHost.Default = null;

    public void Dispose() => LinuxSyscallHost.Default = null;

    public static TheoryData<AddressModel> Models => [AddressModel.Isolated, AddressModel.Host];

    private static (int Code, string Output) Run(string source, AddressModel model)
    {
        using var program = LinuxProgram.BuildThrowing(Heading + source, model);
        int code = -1;
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(() => code = program.Run()), 8 << 20) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), $"The program does not end. It said: {program.Output}");
        return error is null ? (code, program.Output) : throw error;
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void AProgramThatDoesNotCatchTerminates(AddressModel model) => Assert.Equal(
        (134, "main ends\nterminates for 7\n"),
        Run("int main() { Says main{\"main\"}; try { throws(7); } catch (long) { puts(\"no\"); } }", model));

    [Theory]
    [MemberData(nameof(Models))]
    public void SoDoesOneThatThrowsBeforeMainOrAfterIt(AddressModel model)
    {
        Assert.Equal((134, "terminates for 8\n"), Run("static struct Early { Early() { throws(8); } } early; int main() { puts(\"main\"); }", model));
        Assert.Equal((134, "main\nterminates for 9\n"), Run("int main() { atexit([] { throws(9); }); puts(\"main\"); }", model));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void WhatEndsAProgramIsNoException(AddressModel model)
    {
        // (exit runs no destructor of a function that is running, and neither does a jump over it)
        Assert.Equal((3, "leaves\n"), Run("int main() { try { Says no{\"no\"}; puts(\"leaves\"); exit(3); } catch (...) { return 4; } }", model));
        Assert.Equal((5, "jumps\n"), Run(
            """
            static jmp_buf place;
            static NOINLINE void jump() { Says no{"no"}; try { puts("jumps"); longjmp(place, 5); } catch (...) { puts("caught"); } }
            int main() { try { if (int value = setjmp(place)) throws(value); jump(); } catch (int e) { return e; } return 1; }
            """, model));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void AnExceptionPassesTheFunctionsOfTheCLibrary(AddressModel model) => Assert.Equal(
        (0, "sorts ends\n1 2 3 4\n"),
        Run("""
            static int left;
            static int compare(const void *a, const void *b) { if (!left--) throws(11); return *(const int *)a - *(const int *)b; }
            int main() {
              int numbers[] = { 3, 1, 4, 2 };
              for (left = 0; left < 3; ) {
                int before = left;
                try { Says *none = 0; qsort(numbers, 4, sizeof *numbers, compare); CHECK(!none); return 1; } catch (int e) { CHECK(e == 11 && left == -1); }
                left = before + 1;
              }
              left = 1000;
              { Says sorts{"sorts"}; qsort(numbers, 4, sizeof *numbers, compare); }
              for (int number : numbers) printf("%d%c", number, number == 4 ? '\n' : ' ');
              CHECK(!exceptions_alive());
            }
            """, model));

    [Theory]
    [MemberData(nameof(Models))]
    public void AnExceptionLeavesAHandlerOfASignalAsAJumpDoes(AddressModel model) => Assert.Equal(
        (0, "caught 10\nblocked\ncaught 10\n"),
        Run("""
            static void handler(int signal) { throws(signal); }
            int main() {
              signal(SIGUSR1, handler);
              for (int i = 0; i < 2; i++) {
                try { raise(SIGUSR1); puts("no"); } catch (int e) { printf("caught %d\n", e); }
                sigset_t mask;
                sigemptyset(&mask);
                sigaddset(&mask, SIGUSR1);
                sigset_t before;
                sigprocmask(SIG_UNBLOCK, &mask, &before);
                if (!i) puts(sigismember(&before, SIGUSR1) ? "blocked" : "free");
              }
            }
            """, model));

    [Fact]
    public void AThreadThatDoesNotCatchEndsTheProgram() => Assert.Equal(
        (134, "thread ends\nterminates for 12\n"),
        Run("""
            static void *body(void *) { Says thread{"thread"}; throws(12); return 0; }
            int main() { pthread_t thread; pthread_create(&thread, 0, body, 0); pthread_join(thread, 0); puts("no"); }
            """, AddressModel.Host));

    [Fact]
    public void ThreadsThrowAtTheSameTime() => Assert.Equal(
        (0, "8000 8000\n"),
        Run("""
            static int destroyed, caught;
            struct Counted { ~Counted() { __atomic_add_fetch(&destroyed, 1, __ATOMIC_RELAXED); } };
            static NOINLINE int pass(int value) { Counted counted; throws(value); return 1; }
            static void *body(void *first) {
              for (int i = 1; i <= 1000; i++) {
                int value = (int)(long)first + i;
                try { pass(value); } catch (int e) { CHECK(e == value); __atomic_add_fetch(&caught, 1, __ATOMIC_RELAXED); }
              }
              return 0;
            }
            int main() {
              pthread_t threads[8];
              for (long i = 0; i < 8; i++) CHECK(!pthread_create(threads + i, 0, body, (void *)(i * 10000)));
              for (auto thread : threads) pthread_join(thread, 0);
              CHECK(!exceptions_alive());
              printf("%d %d\n", destroyed, caught);
            }
            """, AddressModel.Host));

    [Theory]
    [MemberData(nameof(Models))]
    public void AnExceptionPassesManyFunctionsThatDoNotTakeIt(AddressModel model) => Assert.Equal(
        // (on a stack of 8 MB. Had each of them thrown it again out of a handler, a thousand would have been too many)
        (0, "caught 1.5, 12000 cleaned up\n"),
        Run("""
            static int cleaned;
            struct Counted { ~Counted() { cleaned++; } };
            static NOINLINE int deep(int depth) { try { if (!depth) throw 1.5; return deep(depth - 1) + 1; } catch (int e) { return e; } }
            static NOINLINE int deeper(int depth) { Counted counted; if (!depth) deep(12000); return deeper(depth - 1) + 1; }
            int main() {
              try { deeper(11999); } catch (double e) { printf("caught %g, %d cleaned up\n", e, cleaned); }
            }
            """, model));

    // ---- Libraries and programs in an application ----

    [Theory]
    [MemberData(nameof(Models))]
    public void ALibraryThatDoesNotCatchAtItsStartTerminates(AddressModel model)
    {
        using var library = LinuxProgram.BuildThrowing(Heading + "static struct Early { Early() { throws(13); } } early;", model, "crt1-reactor.o");
        var exit = Assert.ThrowsAny<Exception>(library.Initialize);
        Assert.Contains("134", exit.Message, StringComparison.Ordinal);
        Assert.Equal("terminates for 13\n", library.Output);
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void ALibraryIsCalledAgainAfterAnException(AddressModel model)
    {
        using var library = LinuxProgram.BuildThrowing(
            Heading + "extern \"C\" int half(int n) { Says half{\"half\"}; if (n % 2) throw n; return n / 2; } extern \"C\" int alive() { return exceptions_alive(); }",
            model, "crt1-reactor.o", "half", "alive");
        library.Initialize();
        for (int i = 0; i < 1000; i++)
        {
            Assert.Throws<Runtime.UnwindException>(() => library.Call<int>("half", 7));
        }

        Assert.Equal((4, 0), (library.Call<int>("half", 8), library.Call<int>("alive")));
    }

    [Fact]
    public async Task AProgramInAnApplicationTerminatesByItself()
    {
        using var compiled = LinuxProgram.BuildHosted(
            Heading +
            """
            static void *body(void *) { throws(15); return 0; }
            int main(int argc, char **argv) {
              Says main{"main"};
              if (argc > 1) { pthread_t thread; pthread_create(&thread, 0, body, 0); pthread_join(thread, 0); }
              throws(14);
            }
            """,
            ExceptionRuntime.ClangOptions);
        var program = LinuxProgram.HostedIn(compiled);
        foreach (var (arguments, expected) in ((string[], string)[])[([], "main ends\nterminates for 14\n"), (["thread"], "terminates for 15\n")])
        {
            var output = new MemoryStream();
            var run = program.RunAsync(new ProgramOptions { Arguments = arguments, StandardOutput = output }, TestContext.Current.CancellationToken);
            Assert.Equal(134, await run.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));
            Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(output.ToArray()));
        }
    }
}
