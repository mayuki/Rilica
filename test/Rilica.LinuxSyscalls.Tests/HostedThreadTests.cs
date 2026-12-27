using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>Threads of programs that an application runs inside of its own process (<see cref="HostedProgram"/>).</summary>
public sealed class HostedThreadTests(HostedThreadTests.ThreadsProgram threads) : IClassFixture<HostedThreadTests.ThreadsProgram>
{
    /// <summary>One program for all tests: its first argument says what it does.</summary>
    public sealed class ThreadsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = LinuxProgram.BuildHosted(
            """
            #include <errno.h>
            #include <poll.h>
            #include <pthread.h>
            #include <signal.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/time.h>
            #include <unistd.h>

            typedef void *function(void *);
            static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
            static pthread_cond_t changed = PTHREAD_COND_INITIALIZER;
            static _Thread_local long own = 1;
            static _Thread_local char *last;
            static long sum;
            static int ready;

            static void start(pthread_t *thread, function *f, void *argument)
            {
                pthread_t unused;
                if (pthread_create(thread ? thread : &unused, NULL, f, argument)) _exit(90);
            }

            static void tell(void)
            {
                pthread_mutex_lock(&lock);
                ready++;
                pthread_cond_broadcast(&changed);
                pthread_mutex_unlock(&lock);
            }

            static void wait_for(int count)
            {
                pthread_mutex_lock(&lock);
                while (ready < count) pthread_cond_wait(&changed, &lock);
                pthread_mutex_unlock(&lock);
            }

            static void *add(void *number)
            {
                for (int i = 0; i < 1000; i++) own += (long)number;
                errno = (int)(long)number;
                last = malloc(100);
                sprintf(last, "%ld", own);
                tell();
                wait_for(8);
                pthread_mutex_lock(&lock);
                sum += atol(last);
                pthread_mutex_unlock(&lock);
                return errno == (int)(long)number ? last : NULL;
            }

            /* as natively, a thread may use the stack of another one: here for as long as it takes to end the program */
            static void *compute(void *stack)
            {
                volatile long *numbers = stack;
                tell();
                for (long i = 0; i < 100000000; i++) numbers[i % 1000]++;
                return NULL;
            }

            static void *wait_long(void *unused) { tell(); sleep(1000); return NULL; }
            static void *wait_for_lock(void *held) { tell(); pthread_mutex_lock(held); return NULL; }
            static void *wait_for_input(void *unused) { char c; tell(); read(0, &c, 1); return NULL; }
            static void *wait_for_any(void *unused) { struct pollfd in = { .events = POLLIN }; tell(); poll(&in, 1, -1); return NULL; }
            static void *end_all(void *unused) { wait_for(2); puts("ends"); exit(9); }
            static void *fail(void *unused) { wait_for(1); *(volatile int *)0 = 1; return NULL; }
            static void *go_on(void *unused) { usleep(50000); puts("goes on"); return NULL; }
            static void *say(void *text) { for (;;) write(1, text, strlen(text)); return NULL; }

            static void nothing(int signal) { }

            static void *set_timer(void *unused)
            {
                struct itimerval often = { { 0, 1000 }, { 0, 1000 } };
                tell();
                for (;;) setitimer(ITIMER_REAL, &often, NULL);
                return NULL;
            }

            static void *take_signals(void *set)
            {
                int signal;
                tell();
                sigwait(set, &signal);
                printf("took %d\n", signal);
                exit(5);
            }

            int main(int count, char **arguments)
            {
                const char *command = count > 1 ? arguments[1] : "";
                if (!strcmp(command, "add"))
                {
                    pthread_t all[8];
                    void *result;
                    for (long i = 0; i < 8; i++) start(&all[i], add, (void *)i);
                    for (long i = 0; i < 8; i++)
                    {
                        if (pthread_join(all[i], &result) || !result || atol(result) != 1 + 1000 * i) return 91;
                    }

                    printf("%ld %ld\n", sum, own);
                    return 0;
                }

                if (!strcmp(command, "leave"))
                {
                    /* the program ends while its threads do all kinds of things */
                    volatile long numbers[1000] = { 0 };
                    pthread_mutex_t held = PTHREAD_MUTEX_INITIALIZER;
                    pthread_mutex_lock(&held);
                    function *all[] = { compute, compute, wait_long, wait_for_lock, wait_for_input, wait_for_any };
                    for (int i = 0; i < 6; i++) start(NULL, all[i], all[i] == wait_for_lock ? (void *)&held : (void *)numbers);
                    wait_for(6);
                    exit(3); /* and not by a return, after which the numbers are nobody's */
                }

                if (!strcmp(command, "cancel"))
                {
                    function *all[] = { wait_long, wait_for_input };
                    for (int i = 0; i < 2; i++)
                    {
                        pthread_t thread;
                        void *result;
                        start(&thread, all[i], NULL);
                        wait_for(i + 1);
                        if (pthread_cancel(thread) || pthread_join(thread, &result) || result != PTHREAD_CANCELED) return 95;
                    }

                    return 4;
                }

                if (!strcmp(command, "end"))
                {
                    start(NULL, wait_long, NULL);
                    start(NULL, end_all, NULL);
                    wait_for_input(NULL);
                    return 92;
                }

                if (!strcmp(command, "fail"))
                {
                    start(NULL, fail, NULL);
                    wait_long(NULL);
                    return 93;
                }

                if (!strcmp(command, "go on"))
                {
                    start(NULL, go_on, NULL);
                    pthread_exit(NULL);
                }

                if (!strcmp(command, "say"))
                {
                    for (int i = 0; i < 4; i++) start(NULL, say, "something");
                    say("else");
                }

                if (!strcmp(command, "time"))
                {
                    signal(SIGALRM, nothing);
                    for (int i = 0; i < 3; i++) start(NULL, set_timer, NULL);
                    wait_for(3);
                    return 6;
                }

                if (!strcmp(command, "serve"))
                {
                    sigset_t set;
                    sigemptyset(&set);
                    sigaddset(&set, SIGTERM);
                    pthread_sigmask(SIG_BLOCK, &set, NULL);
                    start(NULL, take_signals, &set);
                    wait_for(1);
                    puts("serves");
                    fflush(stdout);
                    wait_long(NULL);
                }

                return 94;
            }
            """);

        internal HostedProgram Program => LinuxProgram.HostedIn(_compiled);
        public void Dispose() => _compiled.Dispose();
    }

    private readonly HostedProgram _program = threads.Program;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(30);

    private async Task<(int ExitCode, string Output)> RunAsync(string command, Stream? input = null)
    {
        using var output = new MemoryStream();
        var options = new ProgramOptions { Arguments = [command], StandardInput = input ?? Stream.Null, StandardOutput = output };
        int exitCode = await _program.RunAsync(options, Cancellation).WaitAsync(s_patience, Cancellation);
        return (exitCode, Encoding.UTF8.GetString(output.ToArray()));
    }

    /// <summary>A standard input in which nothing ever comes.</summary>
    private static Stream Silence => new Pipe().Reader.AsStream();

    [Fact]
    public async Task HaveInCommonWhatIsTheProgramsAndNoMore()
    {
        const string Right = "28008 1\n";
        Assert.Equal((0, Right), await RunAsync("add"));

        // (each run has its own, as has each thread of it)
        var runs = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => RunAsync("add")));
        Assert.All(runs, run => Assert.Equal((0, Right), run));
    }

    /// <summary>What a thread computes with may be on the stack of another one, which has long come to its end.</summary>
    [Fact]
    public async Task LeaveTheProgramTogether()
    {
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(3, (await RunAsync("leave", Silence)).ExitCode);
        }
    }

    [Fact]
    public async Task AnyOfThemEndsTheProgram() => Assert.Equal((9, "ends\n"), await RunAsync("end", Silence));

    [Fact]
    public async Task OneEndsAnother() => Assert.Equal((4, ""), await RunAsync("cancel", Silence));

    [Fact]
    public async Task TheProgramGoesOnWithoutTheFirstOne() => Assert.Equal((0, "goes on\n"), await RunAsync("go on"));

    [Fact]
    public async Task WhatGoesWrongInOneFailsTheRunAlone()
    {
        var failure = await Assert.ThrowsAsync<ProgramFailedException>(() => RunAsync("fail"));
        Assert.IsType<NullReferenceException>(failure.InnerException);
        Assert.Equal(0, (await RunAsync("add")).ExitCode);
    }

    /// <summary>One fails in a write while the others wait to write to the same stream.</summary>
    [Fact]
    public async Task AStreamThatFailsEndsAllOfThem()
    {
        var output = new FailingStream();
        var run = _program.RunAsync(new ProgramOptions { Arguments = ["say"], StandardOutput = output }, Cancellation);
        var failure = await Assert.ThrowsAsync<ProgramFailedException>(() => run.WaitAsync(s_patience, Cancellation));
        Assert.Equal("full", failure.InnerException!.Message);
    }

    private sealed class FailingStream : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            await base.WriteAsync(buffer, cancellationToken);
            if (Length > 10_000)
            {
                throw new InvalidOperationException("full");
            }
        }
    }

    [Fact]
    public async Task OneTakesTheSignalsOfTheApplication()
    {
        var output = new Pipe();
        var heard = new StreamReader(output.Reader.AsStream());
        await using var program = _program.Start(new ProgramOptions { Arguments = ["serve"], StandardOutput = output.Writer.AsStream(), StopTimeout = s_patience });
        Assert.Equal("serves", await heard.ReadLineAsync(Cancellation).AsTask().WaitAsync(s_patience, Cancellation));
        Assert.Equal(5, await program.StopAsync().WaitAsync(s_patience, Cancellation));
        Assert.Equal("took 15", await heard.ReadLineAsync(Cancellation).AsTask().WaitAsync(s_patience, Cancellation));
    }

    [Fact]
    public async Task ATimerThatAThreadSetsAsTheProgramEndsKeepsNothing()
    {
        // (what goes on for a run has all that the run had, so its streams tell of it)
        var streams = new List<WeakReference>();
        for (int i = 0; i < 40; i++)
        {
            streams.Add(await RunWithTimer());
        }

        var waited = Stopwatch.StartNew();
        while (streams.Exists(static stream => stream.IsAlive) && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(10, Cancellation);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Equal(0, streams.Count(static stream => stream.IsAlive));

        [MethodImpl(MethodImplOptions.NoInlining)]
        async Task<WeakReference> RunWithTimer()
        {
            var output = new MemoryStream();
            Assert.Equal(6, await _program.RunAsync(new ProgramOptions { Arguments = ["time"], StandardOutput = output }, Cancellation).WaitAsync(s_patience, Cancellation));
            return new WeakReference(output);
        }
    }

    [Fact]
    public async Task AllOfThemAreStopped()
    {
        for (int i = 0; i < 20; i++)
        {
            await using var program = _program.Start(new ProgramOptions { Arguments = ["say"], StandardOutput = Stream.Null });
            await Task.Delay(i, Cancellation);
            Assert.Equal(143, await program.StopAsync().WaitAsync(s_patience, Cancellation));
        }
    }
}
