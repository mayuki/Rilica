using System.Text;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

// Programs that start other ones: what each does is compared with what it does when it is built for the system.
public sealed partial class ExecutableTests
{
    private const string HasNoProcesses = "Other programs are started on Linux and on macOS.";

    private static readonly string s_line = "\n";

    private void CheckProcesses(string model, string source, string input, string expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        Assert.Equal(0, Compile(Library.Musl, source, "--executable", "--address-model", model));
        var (code, output, _) = Run(input);
        Assert.Equal(expected.ReplaceLineEndings(s_line) + s_line, output);
        Assert.Equal(0, code);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void RunsCommandsOfTheShell(string model) =>
        CheckProcesses(model, ProcessPrograms.Commands, ProcessPrograms.InputOfCommands, ProcessPrograms.OutputOfCommands);

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void StartsAProgramWithTheDescriptorsAndTheSignalsThatItIsToHave(string model) =>
        CheckProcesses(model, ProcessPrograms.Attributes, "", ProcessPrograms.OutputOfAttributes);

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void WaitsForThoseThatItHasStarted(string model) =>
        CheckProcesses(model, ProcessPrograms.Waits, "", ProcessPrograms.OutputOfWaits);

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void IsBroughtBackFromAWaitByASignal(string model) => CheckProcesses(model, ProcessPrograms.Signals, "", ProcessPrograms.OutputOfSignals);

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void PutsAnotherProgramInItsPlace(string model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        Assert.Equal(0, Compile(Library.Musl, ProcessPrograms.Replacements, "--executable", "--address-model", model));

        var (written, expected) = (new StringBuilder(), new StringBuilder());
        foreach (string way in ProcessPrograms.OutputOfReplacements.ReplaceLineEndings(s_line).Split("-- ", StringSplitOptions.RemoveEmptyEntries))
        {
            string name = way[..way.IndexOf('\n')];

            // (an isolated program has one thread, and macOS starts no program by its descriptor)
            if ((name.StartsWith("threads") && model == "isolated") || (name == "opened" && OperatingSystem.IsMacOS()))
            {
                continue;
            }

            string[] command = name == "children" ? [Dotnet, At("program.dll"), "wait"] : [];
            var (code, output, _) = Run("typed\n", [name, .. command]);
            written.Append($"-- {name}\n{output}= {code}\n");
            expected.Append($"-- {way.TrimEnd()}\n");
        }

        Assert.Equal(expected.ToString(), written.ToString());
    }

    /// <summary>
    /// A process loses all its locks on a file with any descriptor of the file that it closes, so none may be made and closed
    /// for another program.
    /// </summary>
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void KeepsItsLocksWhenItStartsOthers(string model)
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <fcntl.h>
            #include <spawn.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <sys/wait.h>
            #include <unistd.h>
            extern char **environ;
            static int other;

            /* Whether one who has opened the file for itself could not have the lock */
            static void look(const char *when)
            {
                struct flock lock = { .l_type = F_WRLCK, .l_whence = SEEK_SET };
                int result = fcntl(other, F_OFD_GETLK, &lock);
                printf("%s %d %d\n", when, result, lock.l_type == F_WRLCK);
            }

            static int run(char *name, posix_spawn_file_actions_t *actions)
            {
                char *arguments[] = { name, "-c", "echo said >&7", 0 };
                pid_t child;
                int status = -1, error = posix_spawnp(&child, name, actions, 0, arguments, environ);
                fflush(stdout);
                return error ? error : waitpid(child, &status, 0) == child ? status : -1;
            }

            int main(void)
            {
                char path[] = "/tmp/rilica-locks-XXXXXX", line[10] = "";
                struct flock lock = { .l_type = F_WRLCK, .l_whence = SEEK_SET };
                int file = mkstemp(path), same = dup2(file, 5);
                other = open(path, O_RDWR);
                unlink(path);
                look("before");
                printf("%d\n", fcntl(file, F_SETLK, &lock));
                look("locked");
                posix_spawn_file_actions_t actions;
                posix_spawn_file_actions_init(&actions);
                posix_spawn_file_actions_adddup2(&actions, file, 7);
                int status = run("sh", &actions);
                printf("%x %d %s", status, (int)pread(same, line, 9, 0), line);
                look("spawned");
                printf("%d\n", run("no-such-program", &actions));
                look("failed");
                printf("%x\n", system("exit 3"));
                look("system");
                return 0;
            }
            """;
        CheckProcesses(model, Source, "", """
            before 0 0
            0
            locked 0 1
            0 5 said
            spawned 0 1
            2
            failed 0 1
            300
            system 0 1
            """);
    }

    [Fact]
    public void HasNothingToWaitForWhereItIgnoresTheirEnd()
    {
        const string Source =
            """
            #include <errno.h>
            #include <signal.h>
            #include <spawn.h>
            #include <stdio.h>
            #include <sys/wait.h>
            #include <unistd.h>
            extern char **environ;
            int main(void)
            {
                char *arguments[] = { "sh", "-c", "exit 3", 0 };
                for (int i = 0; i < 3; i++)
                {
                    pid_t child; int status = 0;
                    signal(SIGCHLD, i == 1 ? SIG_IGN : SIG_DFL);
                    posix_spawnp(&child, "sh", 0, 0, arguments, environ);
                    int result = waitpid(child, &status, 0), error = errno;
                    printf("%d %x", result == child, status);
                    if (result < 0) printf(" %d", error);
                    puts("");
                }
                return 0;
            }
            """;
        CheckProcesses("host", Source, "", "1 300\n0 0 10\n1 300");
    }

    /// <summary>What it was told not to end by while it waited for a command ends it again after that.</summary>
    [Fact]
    public void EndsByWhatIsTypedOnceItsCommandIsOver()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        Assert.Equal(0, Compile(
            Library.Musl,
            """
            #include <signal.h>
            #include <stdio.h>
            #include <stdlib.h>
            int main(void)
            {
                signal(SIGINT, SIG_DFL); // (a shell has what it starts by "&" ignore it, which may be the tests)
                system("kill -INT $PPID");
                puts("lives");
                fflush(stdout);
                pclose(popen("kill -INT $PPID; sleep 5", "r"));
                puts("lives still");
                return 0;
            }
            """,
            "--executable"));
        var (code, output, _) = Run();
        Assert.Equal((130, "lives\n"), (code, output));
    }

    /// <summary>What the process was started with ignored, by <c>nohup</c> or a shell, the program knows and can change.</summary>
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void KnowsWhichSignalsItWasStartedToIgnore(string model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        Assert.Equal(0, Compile(
            Library.Musl,
            """
            #include <signal.h>
            #include <stdio.h>
            static int ignores(int signal)
            {
                struct sigaction action;
                return sigaction(signal, 0, &action) == 0 && action.sa_handler == SIG_IGN;
            }
            int main(void)
            {
                printf("%d %d %d\n", ignores(SIGHUP), ignores(SIGINT), ignores(SIGUSR1));
                pclose(popen("kill -INT $PPID", "r"));
                printf("%d\n", signal(SIGINT, SIG_DFL) == SIG_IGN);
                printf("%d\n", ignores(SIGINT));
                fflush(stdout);
                pclose(popen("kill -INT $PPID; sleep 5", "r"));
                puts("lives");
                return 0;
            }
            """,
            "--executable", "--address-model", model));
        var (code, output, _) = RunCommand("sh", "", "-c", "trap '' HUP INT; exec \"$@\"", "sh", Dotnet, At("program.dll"));
        Assert.Equal((130, "1 1 0\n1\n0\n"), (code, output));
    }

    /// <summary>What the process was started with blocked, by a program that blocks it, waits until the program lets it in.</summary>
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void KnowsWhichSignalsItWasStartedToBlock(string model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        Assert.Equal(0, Compile(
            Library.Musl,
            """
            #include <signal.h>
            #include <stdio.h>
            #include <unistd.h>
            int main(int count, char **arguments)
            {
                sigset_t set;
                sigemptyset(&set);
                if (count > 1) {
                    sigaddset(&set, SIGUSR1);
                    sigprocmask(SIG_SETMASK, &set, 0);
                    char *command[] = {arguments[1], arguments[2], 0};
                    return execvp(command[0], command);
                }
                sigprocmask(SIG_BLOCK, 0, &set);
                printf("%d %d\n", sigismember(&set, SIGUSR1), sigismember(&set, SIGUSR2));
                raise(SIGUSR1);
                sigpending(&set);
                printf("%d\n", sigismember(&set, SIGUSR1));
                fflush(stdout);
                sigemptyset(&set);
                sigprocmask(SIG_SETMASK, &set, 0);
                puts("lives");
                return 0;
            }
            """,
            "--executable", "--address-model", model));
        var (code, output, _) = Run("", Dotnet, At("program.dll"));
        Assert.Equal((138, "1 0\n1\n"), (code, output));
    }
}
