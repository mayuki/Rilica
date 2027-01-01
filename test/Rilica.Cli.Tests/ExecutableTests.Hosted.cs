using System.Reflection;
using Rilica.LinuxSyscalls;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

// Such a program that does not start by itself, but is run by an application inside of its own process
public sealed partial class ExecutableTests
{
    /// <summary>What the project of an application names for it: the program, and the assembly that runs it.</summary>
    private static string ProjectOfApplication =>
        $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
            <InvariantGlobalization>true</InvariantGlobalization>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="program.dll" />
            <Reference Include="{typeof(HostedProgram).Assembly.Location}" />
          </ItemGroup>
        </Project>
        """;

    /// <summary><see cref="Surroundings"/> as the work of a thread that the program starts.</summary>
    private static string SurroundingsOfThread =>
        Surroundings.Replace("int main(", "static int look(") +
        """

        #include <pthread.h>
        static _Thread_local int count;
        static void *run(void *arguments)
        {
            while (((char **)arguments)[count]) count++;
            return (void *)(long)look(count, arguments);
        }

        int main(int argc, char **argv)
        {
            pthread_t thread;
            void *result;
            return pthread_create(&thread, NULL, run, argv) || pthread_join(thread, &result) || count ? 1 : (int)(long)result;
        }
        """;

    private const string Application =
        """
        using Rilica.LinuxSyscalls;
        using Media;

        File.WriteAllText("a file.txt", "read");
        async Task<string> RunAsync(int i)
        {
            using var output = new MemoryStream();
            int exitCode = await Tool.RunAsync(new ProgramOptions
            {
                Arguments = [$"{i}", "a file.txt"],
                StandardInput = new MemoryStream("typed"u8.ToArray()),
                StandardOutput = output,
                StandardError = Stream.Null,
            });
            return $"{exitCode} {System.Text.Encoding.UTF8.GetString(output.ToArray())}";
        }

        string[] outputs = await Task.WhenAll(Enumerable.Range(0, 20).Select(RunAsync));
        Console.WriteLine(outputs.Index().All(run => run.Item == $"7 program;{run.Index};a file.txt;of the process;typed;none;read") ? "right" : string.Join('\n', outputs));
        return await Tool.RunAsync(["said"]);
        """;

    [Theory]
    [InlineData]
    [InlineData(AheadOfTime)]
    public void IsRunByAnApplication(params string[] options)
    {
        Assert.Equal(0, Compile(Library.Musl, SurroundingsOfThread, "--hosted", "Media.Tool"));
        Assert.False(File.Exists(At("program.runtimeconfig.json")));
        Assert.All(["Rilica.LinuxSyscalls.dll", "Rilica.Runtime.dll"], name =>
            Assert.Equal(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name)), File.ReadAllBytes(At(name))));
        CheckApplication(options);
    }

    private void CheckApplication(string[] options)
    {
        File.WriteAllText(At("application.csproj"), ProjectOfApplication);
        File.WriteAllText(At("Application.cs"), Application);
        var (exitCode, output, error) = Start(
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", "",
            ["publish", "application.csproj", "-c", "Release", "-o", At("out"), "-nodeReuse:false", "-v", "quiet", .. options]);
        Assert.True(exitCode == 0 && !output.Contains("warning"), output + error);
        Assert.Equal((7, $"right{Environment.NewLine}program;said;of the process;(null);none", "told"), Start(At("out/" + NameOf("application")), ""));
    }

    /// <summary>The same assembly starts by itself, with nothing beside it but what `dotnet` reads.</summary>
    [Theory]
    [InlineData]
    [InlineData(AheadOfTime)]
    public void IsRunByAnApplicationAndStartsByItself(params string[] options)
    {
        Assert.Equal(0, Compile(Library.Musl, SurroundingsOfThread, "--executable", "--hosted", "Media.Tool"));
        File.WriteAllText(At("a file.txt"), "read");
        Directory.CreateDirectory(At("alone"));
        foreach (string file in (string[])["program.dll", "program.runtimeconfig.json"])
        {
            File.Copy(At(file), At($"alone/{file}"));
        }

        var (exitCode, output, error) = RunCommand(Dotnet, "typed", At("alone/program.dll"), "a file.txt", "ない");
        Assert.Equal((7, "told"), (exitCode, error));
        Assert.EndsWith(";a file.txt;ない;of the process;typed;read;none", output);

        CheckApplication(options);
    }

    [Fact]
    public void TheClassThatRunsItIsAllThatItShows()
    {
        Assert.Equal(0, Compile(Library.Musl, Surroundings, "--hosted", "Tool", "--debug", "embedded"));
        var assembly = Assembly.Load(File.ReadAllBytes(At("program.dll")));
        Assert.Equal(["Tool"], assembly.GetExportedTypes().Select(static type => type.FullName));
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), static name => name.Name == "Rilica.Runtime");
    }

    /// <summary>What a program that starts by itself shows: the class by which an application runs it, or what it exports.</summary>
    [Theory]
    [InlineData("Program")]
    [InlineData("Tools.Program", "--assembly-name", "Tools.Program")]
    [InlineData("Tools.Lua5_4", "--assembly-name", "lua5.4", "--namespace", "Tools")]
    [InlineData("My.Tool", "--hosted", "My.Tool")]
    [InlineData("program.Exports", "--static-link")]
    [InlineData("program.Exports", "--state", "static")]
    [InlineData("program.Exports", "--address-model", "isolated")]
    [InlineData("program.Exports", "--export", "main")]
    [InlineData("Rilica.Exports", "--assembly-name", "Rilica")]
    public async Task AnApplicationCanRunWhatStartsByItself(string type, params string[] options)
    {
        Assert.Equal(0, Compile(Library.Musl, "int main(void) { return 3; }", ["--executable", .. options]));
        var assembly = Assembly.Load(File.ReadAllBytes(At("program.dll")));
        Assert.Equal([type], assembly.GetExportedTypes().Select(static shown => shown.FullName));
        bool isForApplications = !type.EndsWith(".Exports", StringComparison.Ordinal);
        Assert.Equal(isForApplications, assembly.GetReferencedAssemblies().Any(static name => name.Name == "Rilica.LinuxSyscalls"));

        // (these are for a project that refers to the class, which is one that somebody has named)
        Assert.Equal(options.Contains("--hosted"), File.Exists(At("Rilica.LinuxSyscalls.dll")));
        if (isForApplications)
        {
            var program = (HostedProgram)assembly.GetType(type)!.GetProperty("Program")!.GetValue(null)!;
            Assert.Equal(3, await program.RunAsync([], TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public void AnApplicationRunsNoProgramOfAnotherKind()
    {
        const int Usage = 2;
        const string Nothing = "int main(void) { return 0; }";
        string[][] contradictions =
            [["--main", "Rilica.LinuxSyscalls.ProgramStart,Rilica.LinuxSyscalls"], ["--address-model", "isolated"], ["--state", "static"], ["--static-link"], ["--public-type", "Rilica.LinuxSyscalls.HostedProgram"]];
        foreach (string[] options in contradictions)
        {
            Assert.Equal(Usage, Compile(Library.Musl, Nothing, ["--hosted", "Tool", .. options]));
        }

        foreach (string name in (string[])["", "A..B", "1Tool", "A.B-C"])
        {
            Assert.Equal(Usage, Compile(Library.Musl, Nothing, "--hosted", name));
            Assert.Equal(Usage, Compile(Library.Musl, Nothing, "--executable", "--namespace", name));
        }
    }

    /// <summary>The assemblies that the class needs are written beside it, and one of them would take its place.</summary>
    [Fact]
    public void TheClassThatRunsItHasNotTheNameOfWhatItNeeds()
    {
        Assert.Equal(0, Compile(Library.Musl, "int main(void) { return 0; }", "--hosted", "Tool"));
        using var commandLine = new Toolchain.CommandLine();
        commandLine.Compile("main.o", "int main(void) { return 0; }");
        string library = Path.Combine(MuslSysroot.Path!, "lib");
        foreach (string name in (string[])["Rilica.Runtime.dll", "rilica.linuxsyscalls.dll"])
        {
            var result = commandLine.Rilica("compile", "main.o", Path.Combine(library, "crt1.o"), Path.Combine(library, "libc.a"), "--hosted", "Tool", "-o", name);
            Assert.Equal((1, $"rilica: error: {name} is the name of an assembly that a program made by --hosted needs beside it: give it another name"), (result.ExitCode, result.Error.Trim()));
            Assert.False(File.Exists(commandLine.At(name)));
        }
    }

    [Fact]
    public void AnApplicationRunsNoProgramOfWasi() => Assert.Equal(1, Compile(Library.Wasi, "int main(void) { return 0; }", "--hosted", "Tool"));
}
