using System.Diagnostics;
using System.Text;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

// Signals that come from another process, as Ctrl+C and `kill` do. What each program writes is what it writes when it is built
// for the system itself. (They were run on Linux on x64, by glibc.)
public sealed partial class ExecutableTests
{
    /// <summary>
    /// What the programs have in common. Each asks whoever has started it for a signal, by its name, and where nothing is to be
    /// seen of that it waits for the answer that it was sent.
    /// </summary>
    private const string AsksForSignals =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <poll.h>
        #include <pthread.h>
        #include <semaphore.h>
        #include <signal.h>
        #include <spawn.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/epoll.h>
        #include <sys/signalfd.h>
        #include <sys/wait.h>
        #include <time.h>
        #include <unistd.h>

        extern char **environ;
        static volatile sig_atomic_t count, last, code, process, status;

        static void note(int signal) { count++; last = signal; }

        static void informed(int signal, siginfo_t *info, void *context)
        {
            note(signal);
            code = info->si_code;
            process = info->si_pid;
            status = info->si_status;
        }

        static void set(int signal, void (*handler)(int), int flags)
        {
            struct sigaction action = { .sa_handler = handler, .sa_flags = flags };
            sigaction(signal, &action, 0);
        }

        static void inform(int signal, int flags)
        {
            struct sigaction action = { .sa_sigaction = informed, .sa_flags = SA_SIGINFO | flags };
            sigaction(signal, &action, 0);
        }

        static sigset_t change(int how, int signal)
        {
            sigset_t one, before;
            sigemptyset(&one);
            sigaddset(&one, signal);
            sigprocmask(how, &one, &before);
            return before;
        }

        static void ask(const char *name) { printf("! %s\n", name); fflush(stdout); }
        static void ask_and_wait(const char *name)
        {
            char answer;
            printf("? %s\n", name);
            fflush(stdout);
            while (read(0, &answer, 1) != 1) { }
        }

        /* (one that comes before the sleep begins does not end it) */
        static void nap(void) { nanosleep(&(struct timespec) { 0, 100000000 }, 0); }

        static pid_t start(char **arguments, int descriptor, int closed)
        {
            pid_t child;
            posix_spawn_file_actions_t actions;
            posix_spawnattr_t attributes;
            posix_spawn_file_actions_init(&actions);
            posix_spawnattr_init(&attributes);
            if (descriptor != 1)
            {
                posix_spawn_file_actions_adddup2(&actions, descriptor, 1);
                posix_spawn_file_actions_addclose(&actions, closed);
                posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETPGROUP);
            }

            if (posix_spawnp(&child, arguments[0], &actions, &attributes, arguments, environ) != 0 || child <= 1) abort();
            return child;
        }

        static pid_t start_script(const char *script) { return start((char *[]) { "sh", "-c", (char *)script, 0 }, 1, 0); }

        """;

    /// <summary>Has <c>program.dll</c> be sent the signals that it asks for, and returns the rest that it writes.</summary>
    private (int ExitCode, string Output) RunWithSignals(params string[] command)
    {
        var start = new ProcessStartInfo(command[0], command[1..]) { WorkingDirectory = _directory, RedirectStandardInput = true, RedirectStandardOutput = true };
        using var process = Process.Start(start)!;
        using var limit = new Timer(_ => process.Kill(entireProcessTree: true), null, TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
        var output = new StringBuilder();
        while (process.StandardOutput.ReadLine() is { } line)
        {
            if (line is not (['!' or '?', ' ', .. var name]))
            {
                output.Append(line).Append('\n');
                continue;
            }

            using var sender = Process.Start("sh", ["-c", "kill -$0 $1", name, $"{process.Id}"]);
            sender.WaitForExit();
            if (line[0] == '?')
            {
                process.StandardInput.Write('\n');
                process.StandardInput.Flush();
            }
        }

        process.WaitForExit();
        return (process.ExitCode, output.ToString());
    }

    private string[] ProgramWith(params string[] arguments) => [Dotnet, At("program.dll"), .. arguments];

    private void CompileWithSignals(string model, string source)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no signals that one process sends another.");
        Assert.Equal(0, Compile(Library.Musl, AsksForSignals + source, "--executable", "--address-model", model));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void CallsItsHandlersForTheSignalsOfOtherProcesses(string model)
    {
        CompileWithSignals(
            model,
            """
            #define ONE(name) { SIG##name, #name }
            static const struct { int number; const char *name; } all[] = {
                ONE(HUP), ONE(INT), ONE(QUIT), ONE(USR2), ONE(ALRM), ONE(TERM), ONE(CONT), ONE(TSTP), ONE(TTIN), ONE(TTOU), ONE(URG),
                ONE(XCPU), ONE(VTALRM), ONE(PROF), ONE(WINCH), ONE(SYS), ONE(CHLD)
            };

            static char **program;

            static void each(void)
            {
                for (int i = 0; i < sizeof all / sizeof *all; i++)
                {
                    count = 0;
                    inform(all[i].number, 0);
                    ask(all[i].name);
                    while (!count) nap();
                    if (last != all[i].number || count != 1 || code != SI_USER) printf("%s: %d %d %d\n", all[i].name, last, count, code);
                }

                puts("all");
            }

            /* What a server does: it waits, is told to end, and closes what it has */
            static void server(void)
            {
                int ends[2];
                pipe(ends);
                struct pollfd entry = { ends[0], POLLIN };
                sigset_t before = change(SIG_BLOCK, SIGTERM);
                set(SIGTERM, note, 0);
                ask("TERM");
                int result = ppoll(&entry, 1, 0, &before);
                printf("%d %d %d\n", result, errno == EINTR, last);
                puts("closed");
            }

            /* (it makes no system call) */
            static void computes(void)
            {
                set(SIGINT, note, 0);
                ask("INT");
                while (!count) { }
                printf("%d\n", last);
            }

            /* A part that is not to be cut short, and what has come meanwhile */
            static void blocks(void)
            {
                sigset_t before = change(SIG_BLOCK, SIGTERM), pending;
                ask("TERM");
                do sigpending(&pending); while (!sigismember(&pending, SIGTERM));
                puts("whole");
                fflush(stdout);
                sigprocmask(SIG_SETMASK, &before, 0);
                puts("lives");
            }

            static void waits(void)
            {
                sigset_t all;
                int signal;
                sigfillset(&all);
                sigprocmask(SIG_BLOCK, &all, 0);
                ask("TERM");
                printf("%d %d\n", sigwait(&all, &signal), signal);
                ask("TSTP");
                siginfo_t info;
                signal = sigwaitinfo(&all, &info);
                printf("%d %d %d\n", signal, info.si_signo, info.si_code == SI_USER);
            }

            static void reads(void)
            {
                sigset_t some;
                struct signalfd_siginfo info;
                sigemptyset(&some);
                sigaddset(&some, SIGTERM);
                sigaddset(&some, SIGCHLD);
                sigprocmask(SIG_BLOCK, &some, 0);
                int signals = signalfd(-1, &some, SFD_CLOEXEC), waiting = epoll_create1(EPOLL_CLOEXEC);
                struct epoll_event event = { .events = EPOLLIN };
                epoll_ctl(waiting, EPOLL_CTL_ADD, signals, &event);
                ask("TERM");
                printf("%d", epoll_wait(waiting, &event, 1, -1));
                printf(" %d", read(signals, &info, sizeof info) == sizeof info);
                printf(" %d\n", info.ssi_signo);

                /* (each directory without the program is an attempt that fails, whose end is not that of the program) */
                setenv("PATH", "/0:/1:/2:/3:/4:/5:/6:/7:/8:/9:/10:/11:/12:/13:/14:/15:/usr/bin:/bin", 1);
                pid_t child = start_script("exit 7");
                read(signals, &info, sizeof info);
                printf("%d %d %d\n", info.ssi_signo, info.ssi_pid == child, info.ssi_status);
            }

            /* What the program says of a signal later is so for the next one */
            static void changes(void)
            {
                set(SIGUSR2, note, 0);
                ask("USR2");
                while (!count) nap();
                set(SIGUSR2, SIG_IGN, 0);
                ask_and_wait("USR2");
                printf("%d\n", count);
                set(SIGUSR2, note, 0);
                ask("USR2");
                while (count < 2) nap();
                printf("%d\n", count);
                set(SIGUSR2, SIG_DFL, 0);
                ask("USR2");
                for (int i = 0; i < 100; i++) nap();
                puts("lives");
            }

            /* The first Ctrl+C tells it to come to its end, and the second one ends it */
            static void once(void)
            {
                set(SIGINT, note, SA_RESETHAND);
                ask("INT");
                while (!count) nap();
                printf("%d\n", count);
                ask("INT");
                for (int i = 0; i < 100; i++) nap();
                puts("lives");
            }

            /* It has a handler, but for another one */
            static void others(void)
            {
                set(SIGHUP, note, 0);
                ask("TERM");
                for (int i = 0; i < 100; i++) nap();
                puts("lives");
            }

            static void says(int signal) { write(1, "in\n", 3); }
            static void takes_long(int signal)
            {
                ask_and_wait("TERM");
                for (int i = 0; i < 3; i++) nap();
                says(signal);
            }

            static void set_with_term(int signal, void (*handler)(int))
            {
                struct sigaction action = { .sa_handler = handler };
                sigaddset(&action.sa_mask, SIGTERM);
                sigaction(signal, &action, 0);
            }

            /* A handler that is not to be cut short */
            static void holds(void)
            {
                set_with_term(SIGUSR2, takes_long);
                ask("USR2");
                for (int i = 0; i < 100; i++) nap();
                puts("lives");
            }

            /* A wait that is not to be ended by all, and after which that is so again */
            static void suspends(void)
            {
                sigset_t some;
                sigemptyset(&some);
                sigaddset(&some, SIGTERM);
                set(SIGUSR2, says, 0);
                start_script("sleep .3; kill -TERM $PPID; sleep .3; kill -USR2 $PPID");
                sigsuspend(&some);
                puts("lives");
            }

            static void polls(void)
            {
                sigset_t some;
                sigemptyset(&some);
                sigaddset(&some, SIGTERM);
                set(SIGUSR2, says, 0);
                start_script("sleep .3; kill -TERM $PPID; sleep .3; kill -USR2 $PPID");
                ppoll(0, 0, 0, &some);
                puts("lives");
            }

            static sigset_t none;
            static void begin_blocked(const char *name)
            {
                /* (it only asks first: were it to block them once more, the program itself would have said something about them) */
                sigset_t all, blocked;
                sigprocmask(SIG_BLOCK, 0, &blocked);
                if (sigismember(&blocked, SIGTERM)) return;
                sigfillset(&all);
                sigprocmask(SIG_BLOCK, &all, 0);
                execvp(program[0], (char *[]) { program[0], program[1], (char *)name, 0 });
            }

            static void come(int signal)
            {
                sigset_t pending;
                do sigpending(&pending); while (!sigismember(&pending, signal));
            }

            static void *polls_with(void *mask) { ppoll(0, 0, &(struct timespec) { 0, 1000000 }, mask); return 0; }

            /* What it was started to block is blocked again after a wait that does not, and comes also when that thread is over */
            static void polls_once(void)
            {
                pthread_t thread;
                begin_blocked("polls_once");

                /* (there are no threads in a memory of its own) */
                if (pthread_create(&thread, 0, polls_with, &none)) polls_with(&none);
                else pthread_join(thread, 0);
                ask("TERM");
                come(SIGTERM);
                puts("lives");
                fflush(stdout);
                sigprocmask(SIG_SETMASK, &none, 0);
                puts("still");
            }

            /* A wait that takes no time takes what has come before it */
            static void polls_late(void)
            {
                begin_blocked("polls_late");
                ask("TERM");
                come(SIGTERM);
                ppoll(0, 0, &(struct timespec) { 0 }, &none);
                puts("lives");
            }

            /* It was started to block all, and its wait ends nevertheless */
            static void reads_once(void)
            {
                int ends[2];
                char byte;
                begin_blocked("reads_once");
                pipe(ends);
                set(SIGUSR2, note, 0);
                sigprocmask(SIG_SETMASK, &none, 0);
                start_script("for i in 1 2 3 4 5 6 7 8 9; do sleep .3; kill -USR2 $PPID 2>&- || exit; done");
                int result = read(ends[0], &byte, 1);
                printf("%d %d %d\n", result, errno == EINTR, last);
            }

            /* Whoever has started it is told that a signal has ended it, also where that waited */
            static void dies_late(void)
            {
                sigset_t pending;
                change(SIG_BLOCK, SIGTERM);
                start_script("kill -TERM $PPID");
                do sigpending(&pending); while (!sigismember(&pending, SIGTERM));
                change(SIG_UNBLOCK, SIGTERM);
                puts("lives");
            }

            static void starts(void)
            {
                int found;
                waitpid(start((char *[]) { program[0], program[1], "dies_late", 0 }, 1, 0), &found, 0);
                printf("%d %d\n", WIFSIGNALED(found), WTERMSIG(found));
            }

            /* What is to go on does not stop any more */
            static void goes_on(void)
            {
                sigset_t pending;
                change(SIG_BLOCK, SIGTSTP);
                ask("TSTP");
                do sigpending(&pending); while (!sigismember(&pending, SIGTSTP));
                ask("CONT");
                do sigpending(&pending); while (sigismember(&pending, SIGTSTP));
                change(SIG_UNBLOCK, SIGTSTP);
                puts("on");
            }

            /* The one thread waits for what a handler does */
            static sem_t semaphore;
            static void posts(int signal) { sem_post(&semaphore); }
            static void waits_for_handler(void)
            {
                sem_init(&semaphore, 0, 0);
                set(SIGUSR2, posts, 0);
                ask("USR2");
                while (sem_wait(&semaphore)) { }
                puts("posted");
            }

            int main(int argc, char **argv)
            {
                static const struct { const char *name; void (*run)(void); } ways[] = {
                    { "holds", holds }, { "suspends", suspends }, { "polls", polls }, { "polls_once", polls_once }, { "polls_late", polls_late },
                    { "reads_once", reads_once }, { "starts", starts }, { "dies_late", dies_late },
                    { "goes_on", goes_on }, { "waits_for_handler", waits_for_handler }, { "each", each }, { "server", server }, { "computes", computes }, { "blocks", blocks }, { "waits", waits }, { "reads", reads },
                    { "changes", changes }, { "once", once }, { "others", others }
                };

                /* (a shell has what it starts by "&" ignore these, which may be the tests) */
                set(SIGINT, SIG_DFL, 0);
                set(SIGQUIT, SIG_DFL, 0);
                set(SIGHUP, SIG_DFL, 0);
                program = argv + 2;
                for (int i = 0; i < sizeof ways / sizeof *ways; i++)
                {
                    if (!strcmp(argv[1], ways[i].name)) ways[i].run();
                }

                return 0;
            }
            """);
        // (SIGUSR2 has another number on macOS, which whoever has started the program is told)
        int endedByUser2 = 128 + (OperatingSystem.IsMacOS() ? 31 : 12);
        CheckWays(
            $"""
            each: all, 0
            server: -1 1 15, closed, 0
            computes: 2, 0
            blocks: whole, 143
            waits: 0 15, 20 20 1, 0
            reads: 1 1 15, 17 1 7, 0
            changes: 1, 2, {endedByUser2}
            once: 1, 130
            others: 143
            holds: in, 143
            suspends: in, 143
            polls: in, 143
            polls_once: lives, 143
            polls_late: 143
            reads_once: -1 1 12, 0
            starts: 1 15, 0
            goes_on: on, 0
            waits_for_handler: posted, 0
            """,
            way =>
            {
                var (code, output) = RunWithSignals(ProgramWith([way, .. ProgramWith()]));
                return $"{output.Replace("\n", ", ")}{code}";
            });
    }

    /// <summary>Runs a program in each way that is named, several at once, and compares what they write and end with.</summary>
    private static void CheckWays(string expected, Func<string, string> run)
    {
        string text = expected.ReplaceLineEndings("\n");
        string[] ways = [.. text.Split('\n').Select(static line => line[..line.IndexOf(':')])];
        Assert.Equal(text, string.Join('\n', ways.AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(way => $"{way}: {run(way)}")));
    }

    /// <summary>The first thread does the work, and another one waits for signals: what most programs with threads do about them.</summary>
    [Fact]
    public void HasAThreadThatWaitsForTheSignalsOfOtherProcesses()
    {
        CompileWithSignals(
            "host",
            """
            static sigset_t some;
            static pthread_t first;

            static void *watch(void *argument)
            {
                int signal;
                while (!sigwait(&some, &signal))
                {
                    printf("%d\n", signal);
                    if (signal == SIGTERM) break;
                    ask("TERM");
                }

                return 0;
            }

            /* This one alone does not block it */
            static void *take(void *argument)
            {
                sigset_t none;
                sigemptyset(&none);
                pthread_sigmask(SIG_SETMASK, &none, 0);
                ask("USR2");
                while (!count) nap();
                printf("%d %d\n", last, !pthread_equal(pthread_self(), first));
                return 0;
            }

            static void run(void *(*what)(void *))
            {
                pthread_t thread;
                pthread_create(&thread, 0, what, 0);
                pthread_join(thread, 0);
            }

            int main(void)
            {
                first = pthread_self();
                sigemptyset(&some);
                sigaddset(&some, SIGHUP);
                sigaddset(&some, SIGTERM);
                sigaddset(&some, SIGUSR2);
                pthread_sigmask(SIG_BLOCK, &some, 0);
                ask("HUP");
                run(watch);
                set(SIGUSR2, note, 0);
                run(take);
                return 0;
            }
            """);
        Assert.Equal((0, "1\n15\n12 1\n"), RunWithSignals(ProgramWith()));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void IsToldWhatBecomesOfThoseThatItHasStarted(string model)
    {
        CompileWithSignals(
            model,
            """
            int main(void)
            {
                sigset_t before = change(SIG_BLOCK, SIGCHLD), of_child, none;
                siginfo_t info;
                int found;
                sigemptyset(&of_child);
                sigaddset(&of_child, SIGCHLD);
                sigemptyset(&none);

                /* It may have ended before it is waited for */
                pid_t child = start_script("exit 3");
                int signal = sigwaitinfo(&of_child, &info);
                printf("%d %d %d %d", signal == SIGCHLD, info.si_code == CLD_EXITED, info.si_pid == child, info.si_status);
                printf(" %d", waitpid(child, &found, WNOHANG) == child);
                printf(" %d\n", WEXITSTATUS(found));

                inform(SIGCHLD, 0);
                child = start_script("kill -9 $$");
                while (!count) sigsuspend(&none);
                printf("%d %d %d %d", count, code == CLD_KILLED, process == child, status);
                printf(" %d\n", waitpid(child, 0, WNOHANG) == child);

                /* The handler has run when the wait for the child is over */
                sigprocmask(SIG_SETMASK, &none, 0);
                for (int i = 0; i < 20; i++)
                {
                    count = 0;
                    child = start_script("exit 4");
                    while (waitpid(child, &found, 0) < 0) { }
                    if (count != 1 || process != child || status != 4) printf("round %d: %d %d %d\n", i, count, process == child, status);
                }

                /* One that is stopped, and goes on */
                count = 0;
                child = start_script("kill -STOP $$; exit 5");
                while (count < 1) nap();
                printf("%d %d %d\n", code == CLD_STOPPED, process == child, status == SIGSTOP);
                kill(child, SIGCONT);
                while (code != CLD_EXITED) nap();
                printf("%d", waitpid(child, &found, 0) == child);
                printf(" %d %d\n", process == child, status);

                /* One that is not to tell of that */
                inform(SIGCHLD, SA_NOCLDSTOP);
                count = 0;
                child = start_script("kill -STOP $$; exit 6");
                waitpid(child, &found, WUNTRACED);
                printf("%d %d\n", WIFSTOPPED(found), count);
                kill(child, SIGCONT);
                while (waitpid(child, &found, 0) < 0) { }
                printf("%d %d %d\n", count, code == CLD_EXITED, status);
                return 0;
            }
            """);
        Assert.Equal((0, "1 1 1 3 1 3\n1 1 1 9 1\n1 1 1\n1 1 5\n1 0\n1 1 6\n"), RunWithSignals(ProgramWith()));
    }

    /// <summary>Ctrl+Z, and what a program does that puts the terminal in order first.</summary>
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void StopsItselfAndGoesOn(string model)
    {
        CompileWithSignals(
            model,
            """
            /* Has whoever watches wait until this is stopped, and has it go on */
            static void has_stopped(void) { puts("stops"); fflush(stdout); }

            static void stops(void)
            {
                set(SIGTSTP, note, 0);
                set(SIGCONT, note, 0);
                ask("TSTP");
                while (last != SIGTSTP) nap();
                has_stopped();
                set(SIGTSTP, SIG_DFL, 0);
                raise(SIGTSTP);
                puts("goes on");
                while (last != SIGCONT) nap();
                printf("%d\n", count);

                change(SIG_BLOCK, SIGTSTP);
                raise(SIGTSTP);
                puts("not yet");
                has_stopped();
                change(SIG_UNBLOCK, SIGTSTP);
                puts("goes on");
                has_stopped();
                kill(getpid(), SIGSTOP);
                puts("goes on");
            }

            /* Starts the other in a group of its own, as a shell does (the system stops none whose group has nobody to have it go on) */
            static void watches(char **arguments)
            {
                int ends[2], found;
                char line[100];
                pipe(ends);
                pid_t child = start(arguments, ends[1], ends[0]);
                close(ends[1]);
                FILE *said = fdopen(ends[0], "r");
                while (fgets(line, sizeof line, said))
                {
                    if (line[0] == '!')
                    {
                        kill(child, SIGTSTP);
                    }
                    else if (!strcmp(line, "stops\n"))
                    {
                        int result = waitpid(child, &found, WUNTRACED);
                        printf("%d %d %d\n", result == child, WIFSTOPPED(found), WSTOPSIG(found));
                        kill(child, SIGCONT);
                    }
                    else
                    {
                        printf("%s", line);
                    }
                }

                printf("%d", waitpid(child, &found, 0) == child);
                printf(" %x\n", found);
            }

            int main(int argc, char **argv)
            {
                if (argc == 1) stops();
                else watches(argv + 1);
                return 0;
            }
            """);
        Assert.Equal((0, "1 1 20\ngoes on\n2\nnot yet\n1 1 20\ngoes on\n1 1 19\ngoes on\n1 0\n"), RunWithSignals(ProgramWith(ProgramWith())));
    }

    /// <summary>What the process was started to ignore or to block comes once the program wants it.</summary>
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void TakesTheSignalsThatItWasStartedToLeave(string model)
    {
        CompileWithSignals(
            model,
            """
            int main(int argc, char **argv)
            {
                if (argc > 1)
                {
                    change(SIG_BLOCK, SIGTERM);
                    execvp(argv[1], argv + 1);
                }

                ask_and_wait("INT");
                ask("TERM");
                sigset_t pending;
                do sigpending(&pending); while (!sigismember(&pending, SIGTERM));
                puts("lives");
                set(SIGINT, note, 0);
                set(SIGTERM, note, 0);
                ask("INT");
                while (count < 1) nap();
                printf("%d %d\n", count, last);
                change(SIG_UNBLOCK, SIGTERM);
                while (count < 2) nap();
                printf("%d %d\n", count, last);

                /* (asked for only now: natively it would be one with the first where that still waits, but here .NET may tell of it later,
                   when the handler has run for the first) */
                change(SIG_BLOCK, SIGTERM);
                ask("TERM");
                do sigpending(&pending); while (!sigismember(&pending, SIGTERM));
                printf("%d %d\n", count, last);
                change(SIG_UNBLOCK, SIGTERM);
                printf("%d %d\n", count, last);
                return 0;
            }
            """);
        Assert.Equal((0, "lives\n1 2\n2 15\n2 15\n3 15\n"), RunWithSignals(["sh", "-c", "trap '' INT; exec \"$@\"", "sh", .. ProgramWith(ProgramWith())]));
    }
}
