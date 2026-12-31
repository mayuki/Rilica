using Rilica.Cli.Toolchain;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>The script that starts a program's assembly. The <c>dotnet</c> of these tests is a script that shows its arguments.</summary>
public sealed class LauncherTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public LauncherTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no sh.");
        Directory.CreateDirectory(_commandLine.At("bin"));
        Script("bin/dotnet", "printf '<%s>' \"$@\"; exit 7");
    }

    public void Dispose() => _commandLine.Dispose();

    private void Script(string name, string text)
    {
        File.WriteAllText(_commandLine.At(name), $"#!/bin/sh\n{text}\n");
        MakeExecutable(name);
    }

#pragma warning disable CA1416 // (the constructor skips on Windows)
    private void MakeExecutable(string name) => File.SetUnixFileMode(_commandLine.At(name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416

    /// <summary>Makes a program: the script and a file in the place of its assembly.</summary>
    private void Program(string name, string content = "MZ")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_commandLine.At(name))!);
        File.WriteAllText(_commandLine.At(name + ".dll"), content);
        Launcher.Write(_commandLine.At(name), _commandLine.At(name + ".dll"));
    }

    private CommandLine.Result Sh(string command) =>
        _commandLine.Run("/bin/sh", [("PATH", $"{_commandLine.At("bin")}:/usr/bin:/bin"), ("DOTNET_ROOT", null)], "-c", command);

    private void Starts(string assembly, string command) => Assert.Equal((7, assembly, ""), (Sh(command) is var result ? result.ExitCode : 0, result.Output, result.Error));

    [Fact]
    public void StartsTheAssemblyWithTheArgumentsAndTheExitCode()
    {
        Program("app");
        Starts("<./app.dll>", "./app");
        Starts("<./app.dll><a b><><c*>", "./app 'a b' '' 'c*'");
        Starts($"<{_commandLine.At("app")}.dll>", _commandLine.At("app"));
        Starts("<app.dll>", "sh app");
    }

    [Theory]
    [InlineData("a program")]
    [InlineData("it's")]
    [InlineData("lua5.4")]
    [InlineData("$x`y`")]
    public void StartsAProgramOfAnyName(string name)
    {
        Program($"some where/{name}");
        File.WriteAllText(_commandLine.At("name"), name);
        Starts($"<some where/{name}.dll>", "exec \"some where/$(cat name)\"");

        // (under the other name, the one that is in the script is looked for)
        File.Move(_commandLine.At($"some where/{name}"), _commandLine.At("some where/renamed"));
        Starts($"<some where/{name}.dll>", "'some where/renamed'");
    }

    [Fact]
    public void FindsTheAssemblyAfterItWasRenamedOrLinked()
    {
        Program("build/app.tmp");
        Starts("<./app.tmp.dll>", "cd build && ln app.tmp hard && ./hard");
        Starts("<app.tmp.dll>", "cd build && sh hard");
        Starts("<build/app.tmp.dll>", "mv build/app.tmp build/app && build/app");
        Directory.CreateDirectory(_commandLine.At("other"));
        Starts($"<{_commandLine.At("build/app.tmp.dll")}>", "ln -s ../build/app other/link && other/link");
        Starts($"<{_commandLine.At("build/app.tmp.dll")}>", "cd other && ./link");
        Starts($"<{_commandLine.At("build/app.tmp.dll")}>", "PATH=$PWD/other:$PATH; link");
    }

    [Fact]
    public void StartsWhatItWasMadeWithAlsoWhereOthersHaveItsNames()
    {
        // (a new link to another name, and the file renamed over the old one)
        Program("app", "version 1");
        Program("app.tmp", "version 2");
        Starts("<./app.tmp.dll>", "mv app.tmp app && ./app");
        Starts("<./app.dll>", "mv app.tmp.dll app.dll && ./app");

        // (several programs that are linked to one name in turn)
        Program("a.out", "one");
        Starts("<./a.out.dll>", "mv a.out one && ./one");
        Program("a.out", "two");
        Starts("<./a.out.dll>", "mv a.out two && ./two");
        var result = Sh("./one");
        Assert.Equal((127, ""), (result.ExitCode, result.Output));
        Assert.StartsWith("./one: the a.out.dll of the link that made this launcher is not beside it: ", result.Error);
    }

    /// <summary>A rule that installs a program copies one file, and has copied the assembly by hand the first time at most.</summary>
    [Fact]
    public void DoesNotStartTheAssemblyOfAnEarlierLinkOverWhichItWasInstalled()
    {
        Program("installed/app", "version 1");
        Program("app", "version 2");
        var result = Sh("cp app installed && installed/app");
        Assert.Equal((127, ""), (result.ExitCode, result.Output));
        Assert.StartsWith("installed/app: the app.dll of the link that made this launcher is not beside it: ", result.Error);
        Starts("<installed/app.dll>", "cp app.dll installed && installed/app");
    }

    [Theory]
    [InlineData("", "4294967295 0")]
    [InlineData("123456789", "930766865 9")]
    [InlineData("a", null)]
    [InlineData("\0\u00FF\n and more", null)]
    public void HasTheChecksumOfCksum(string text, string? checksum)
    {
        byte[] data = System.Text.Encoding.Latin1.GetBytes(string.Concat(Enumerable.Repeat(text, checksum is null ? 100 : 1)));
        File.WriteAllBytes(_commandLine.At("data"), data);
        string expected = Sh("cksum < data").Succeeded().Output.Trim();
        Assert.Equal(expected, Launcher.ChecksumOf(data));
        Assert.Equal(expected, checksum ?? expected);
    }

    [Fact]
    public void SaysWhatIsMissing()
    {
        Program("app");
        Directory.CreateDirectory(_commandLine.At("installed"));
        var result = Sh("cp app installed && installed/app");
        Assert.Equal((127, "installed/app: the app.dll of the link that made this launcher is not beside it: copy it and its .runtimeconfig.json together with this file\n"), (result.ExitCode, result.Error));

        // (a PATH with what the script needs, but for dotnet)
        Directory.CreateDirectory(_commandLine.At("without"));
        Sh("ln -s \"$(command -v cksum)\" without/cksum").Succeeded();
        result = Sh($"PATH={_commandLine.At("without")}; ./app");
        Assert.Equal((127, "./app: dotnet is not on PATH and DOTNET_ROOT is not set\n"), (result.ExitCode, result.Error));
        Starts("<./app.dll>", $"PATH={_commandLine.At("without")}; DOTNET_ROOT={_commandLine.At("bin")}; export DOTNET_ROOT; ./app");
    }

    [Fact]
    public void IsKnownAsWhatItIs()
    {
        Program("app");
        Script("other", "exit 0");

        Assert.True(Launcher.IsOne(File.ReadAllBytes(_commandLine.At("app"))));
        Assert.False(Launcher.IsOne(File.ReadAllBytes(_commandLine.At("other"))));
    }
}
