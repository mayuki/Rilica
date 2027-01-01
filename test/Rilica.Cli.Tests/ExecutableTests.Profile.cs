using System.Reflection;
using System.Runtime.Loader;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

// The profile of a run (rilica profile), which Native AOT compiles a program by
public sealed partial class ExecutableTests
{
    private const string WithLoop =
        """
        #include <stdio.h>
        #include <stdlib.h>
        __attribute__((noinline)) unsigned turns(unsigned n)
        {
            unsigned hash = 1;
            while (n-- > 0) hash = hash * 1000003 ^ n;
            return hash;
        }
        int main(int argc, char **argv)
        {
            for (int i = 1; i < argc; i++) printf("%u;", turns(atoi(argv[i])));
            fflush(stdout);
            return argc - 2;
        }
        """;

    /// <summary>Runs the tool as a process, for the output of the command that it starts.</summary>
    private (int ExitCode, string Output, string Error) RunTool(params string[] arguments) =>
        Start(Dotnet, "", [typeof(ProfileCommand).Assembly.Location, .. arguments]);

    private static Dictionary<string, ProfileCounts.Way[]> CountsOf(string assembly, string profile)
    {
        var context = new AssemblyLoadContext("program", isCollectible: true);
        try
        {
            return ProfileCounts.Of(context.LoadFromStream(new MemoryStream(File.ReadAllBytes(assembly))), File.ReadAllBytes(profile))
                .ToDictionary(static method => $"{method.Key.DeclaringType!.FullName}.{method.Key.Name}", static method => method.Value);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>.NET counts a loop to its end, however long it is, and all else that the program did.</summary>
    [Fact]
    public void HasTheCountsOfARun()
    {
        Assert.Equal(0, Compile(Library.Musl, WithLoop, "--executable", "--no-inlining"));
        var (exitCode, output, error) = RunTool("profile", At("program.dll"), "-o", At("program.mibc"), "--", Dotnet, At("program.dll"), "0", "1", "400000");

        // (the command's own, with what it is given behind the dashes as it is)
        Assert.Equal(2, exitCode);
        Assert.Equal(3, output.Count(static character => character == ';'));
        Assert.Matches(@"^rilica: .*program\.mibc has the counts of \d+ methods\s*$", error);

        var counts = CountsOf(At("program.dll"), At("program.mibc"));
        var turns = Assert.Single(counts, static method => method.Key.EndsWith(".turns", StringComparison.Ordinal)).Value;

        // (ways back to the start are those of the returns. .NET counts exactly up to 8,192, and then by chance in larger steps)
        Assert.Equal(3, turns.Where(static way => way.To == 0).Sum(static way => way.Count));
        Assert.InRange(turns.Max(static way => way.Count), 360_000, 440_000);
        Assert.Contains(counts, static method => method.Key.EndsWith(".main", StringComparison.Ordinal));
    }

    [Fact]
    public void TellsWhyThereIsNoProfileOfARun()
    {
        Assert.Equal(0, Compile(Library.Musl, WithLoop, "--executable"));
        string[] profile = ["profile", At("program.dll"), "-o", At("program.mibc"), "--"];

        // (the assembly of another program, which has none of the methods. The names of the types are those of the assembly)
        File.Copy(At("program.dll"), At("other.dll"));
        File.Copy(At("program.runtimeconfig.json"), At("other.runtimeconfig.json"));
        var (exitCode, _, error) = RunTool("profile", typeof(ExecutableTests).Assembly.Location, "-o", At("program.mibc"), "--", Dotnet, At("other.dll"), "1");
        Assert.Equal(1, exitCode);
        Assert.Contains("no method of", error);

        (exitCode, _, error) = RunTool([.. profile, At("none")]);
        Assert.Equal(127, exitCode);
        Assert.Contains($"cannot run {At("none")}", error);

        // (git is no program of .NET)
        (exitCode, _, error) = RunTool([.. profile, "git", "--version"]);
        Assert.Equal(1, exitCode);
        Assert.Contains("git wrote no counts (exit code 0)", error);

        // (before the command is run)
        (exitCode, _, error) = RunTool("profile", At("program.dll"), "-o", At("none/program.mibc"), "--", At("none"));
        Assert.Equal(1, exitCode);
        Assert.Contains($"there is no directory {At("none")}", error);

        File.WriteAllText(At("text.dll"), "text");
        (exitCode, _, error) = RunTool("profile", At("text.dll"), "-o", At("program.mibc"), "--", Dotnet, At("program.dll"));
        Assert.Equal(1, exitCode);
        Assert.Contains($"{At("text.dll")} is no assembly", error);
        Assert.False(File.Exists(At("program.mibc")));
    }

    /// <summary>A server ends by Ctrl+C, which the terminal sends to the tool as well.</summary>
    [Fact]
    public void HasTheCountsOfACommandThatAnInterruptEnds()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A process sends itself no Ctrl+C there without a console.");
        Assert.Equal(0, Compile(Library.Musl, WithLoop, "--executable"));
        var (exitCode, output, error) = RunTool(
            "profile", At("program.dll"), "-o", At("program.mibc"), "--", "/bin/sh", "-c", "kill -INT $PPID; sleep 1; exec \"$0\" \"$@\"", Dotnet, At("program.dll"), "0", "1");
        Assert.Equal((1, 2), (exitCode, output.Count(static character => character == ';')));
        Assert.Contains("has the counts of", error);
    }

    [Fact]
    public void IsPublishedWithItsProfiles()
    {
        Assert.Equal(0, Compile(Library.Musl, WithLoop, "--executable"));
        Assert.Equal(0, RunTool("profile", At("program.dll"), "-o", At("one.mibc"), "--", Dotnet, At("program.dll"), "30").ExitCode);
        File.Copy(At("one.mibc"), At("two.mibc"));

        // (the path is one from where the command is given)
        PublishProgram(AheadOfTime, "-p:RilicaProfile=*.mibc");
        string options = Assert.Single(Directory.GetFiles(At("artifacts"), "*.ilc.rsp", SearchOption.AllDirectories));
        Assert.Equal(["--mibc:" + At("one.mibc"), "--mibc:" + At("two.mibc")], File.ReadAllLines(options).Where(static line => line.StartsWith("--mibc:", StringComparison.Ordinal)).Order());
        Assert.Equal((1, Run("", "3", "4").Output, ""), Start(At("out/" + NameOf("program")), "", "3", "4"));

        // It is compiled again where the counts are others, be their file the older one, and not where they are the same
        string machineCode = Assert.Single(Directory.GetFiles(At("artifacts"), "program.o*", SearchOption.AllDirectories));
        var compiled = File.GetLastWriteTimeUtc(machineCode);
        PublishProgram(AheadOfTime, "-p:RilicaProfile=*.mibc");
        Assert.Equal(compiled, File.GetLastWriteTimeUtc(machineCode));

        Assert.Equal(0, RunTool("profile", At("program.dll"), "-o", At("two.mibc"), "--", Dotnet, At("program.dll"), "0").ExitCode);
        File.SetLastWriteTimeUtc(At("two.mibc"), compiled.AddHours(-1));
        PublishProgram(AheadOfTime, "-p:RilicaProfile=*.mibc");
        Assert.NotEqual(compiled, File.GetLastWriteTimeUtc(machineCode));

        foreach (string none in new[] { "three.mibc", "*.txt" })
        {
            var (exitCode, output, error) = Publish("program.dll", AheadOfTime, $"-p:RilicaProfile={none}");
            Assert.NotEqual(0, exitCode);
            Assert.Contains($"There is no profile {none}", output + error);
        }
    }
}
