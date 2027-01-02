using System.Text;
using Rilica.Cli.Toolchain;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>The script that starts a program's assembly. The <c>dotnet</c> of these tests is a script that shows its arguments.</summary>
public sealed class LauncherTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public LauncherTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no sh.");
        _commandLine.Script("bin/dotnet", "printf '<%s>' \"$@\"; exit 7");
    }

    public void Dispose() => _commandLine.Dispose();

    /// <summary>Makes a program: the script and a file in the place of its assembly.</summary>
    /// <param name="other">The name of the copy for others, or null.</param>
    /// <param name="place">The directory that Cargo links it in.</param>
    private void Program(string name, string content = "MZ", string? other = null, string place = "deps/")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_commandLine.At(name))!);
        File.WriteAllText(_commandLine.At(name + ".dll"), content);
        Launcher.Write(_commandLine.At(name), _commandLine.At(name + ".dll"), other is null ? null : new CargoProgram(other, "", place));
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
        Starts($"<some where/{name}.dll>", "\"some where/$(cat name)\"");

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

    /// <summary>Cargo links in <c>deps</c> by a name of its own, and has a hard link to the program alone above it.</summary>
    [Fact]
    public void FindsTheAssemblyWhereCargoLinks()
    {
        Program("release/deps/app-0123");
        Starts("<release/deps/app-0123.dll>", "ln release/deps/app-0123 release/app && release/app");
        Starts("<deps/app-0123.dll>", "cd release && sh app");
        File.WriteAllText(_commandLine.At("release/app.dll"), "of another link");
        Starts("<release/deps/app-0123.dll>", "release/app");
    }

    /// <summary>As of Rust 1.100 Cargo has a directory for each that it links, whose name is not that of the program.</summary>
    [Fact]
    public void FindsTheAssemblyInADirectoryOfItsOwn()
    {
        Program("release/build/pack/0123/out/my_app", other: "MyApp", place: "build/pack/0123/out/");
        Program("release/build/pack/4567/out/my_app", "an example", other: "MyApp", place: "../build/pack/4567/out/");
        Starts("<release/build/pack/0123/out/my_app.dll>", "ln release/build/pack/0123/out/my_app release/my-app && release/my-app");
        Starts("<release/examples/../build/pack/4567/out/my_app.dll>", "mkdir release/examples && ln release/build/pack/4567/out/my_app release/examples/my-app && release/examples/my-app");
        Starts("<release/build/pack/4567/out/my_app.dll>", "release/build/pack/4567/out/my_app");
        File.WriteAllText(_commandLine.At("release/MyApp.dll"), "MZ");
        Starts("<release/MyApp.dll>", "release/my-app");
    }

    /// <summary>The copy of the last link, which may be another than that of the script.</summary>
    [Fact]
    public void FindsTheCopyOfTheAssemblyForOthers()
    {
        Program("release/deps/my_app-0123", other: "MyApp");
        File.WriteAllText(_commandLine.At("release/MyApp.dll"), "MZ");
        Starts("<release/MyApp.dll>", "ln release/deps/my_app-0123 release/my-app && release/my-app");
        Starts("<release/deps/my_app-0123.dll>", "release/deps/my_app-0123");
        File.WriteAllText(_commandLine.At("release/MyApp.dll"), "of another link");
        Starts("<release/deps/my_app-0123.dll>", "release/my-app");

        Starts("<./MyApp.dll>", "mkdir installed && cd installed && cp ../release/my-app . && printf MZ > MyApp.dll && ./my-app");
        var result = Sh("cd installed && rm MyApp.dll && ./my-app");
        Assert.Equal((127, "./my-app: the MyApp.dll of the link that made this launcher is not beside it: copy it and its .runtimeconfig.json together with this file\n"), (result.ExitCode, result.Error));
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

    /// <summary>CMake reads the size of a type out of the file of a program that it has not started, which is the script.</summary>
    [Fact]
    public void HasTheMarksOfCMakeInIt()
    {
        Program("app", "MZ\0INFO:size[0008]\0INFO:byte_order[LITTLE_ENDIAN]xINFO:size[0008] INFO: a[1] INFO:a[$(b)\nINFO:c[`d`]INFO:e[");
        Assert.EndsWith("\"$@\"\n# INFO:size[0008]\n# INFO:byte_order[LITTLE_ENDIAN]\n# INFO:c[`d`]\n", File.ReadAllText(_commandLine.At("app")));
        Starts("<./app.dll><a>", "./app a");
        Assert.Equal(32, Launcher.MarksIn(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 40).Select(static number => $"INFO:n[{number}]")))).Count());
    }

    [Fact]
    public void IsKnownAsWhatItIs()
    {
        Program("app");
        _commandLine.Script("other", "exit 0");

        Assert.True(Launcher.IsOne(File.ReadAllBytes(_commandLine.At("app"))));
        Assert.False(Launcher.IsOne(File.ReadAllBytes(_commandLine.At("other"))));
    }
}
