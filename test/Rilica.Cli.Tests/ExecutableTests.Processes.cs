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
    public void PutsAnotherProgramInItsPlace(string model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        Assert.Equal(0, Compile(Library.Musl, ProcessPrograms.Replacements, "--executable", "--address-model", model));

        var (written, expected) = (new StringBuilder(), new StringBuilder());
        foreach (string way in ProcessPrograms.OutputOfReplacements.ReplaceLineEndings(s_line).Split("-- ", StringSplitOptions.RemoveEmptyEntries))
        {
            string name = way[..way.IndexOf('\n')];

            // (an isolated program has one thread, and macOS starts no program by its descriptor)
            if ((name == "threads" && model == "isolated") || (name == "opened" && OperatingSystem.IsMacOS()))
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
            #include <stdio.h>
            #include <stdlib.h>
            int main(void)
            {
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
}
