using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary><c>rilica env</c> and <c>rilica make</c>: builds as they are, with the compiler of the toolchain.</summary>
public sealed class BuildCommandsTests : IDisposable
{
    private const string Compiler = "aarch64-unknown-linux-musl-clang";

    private readonly CommandLine _commandLine = new();

    public BuildCommandsTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "rilica env and rilica make need Linux.");
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
    }

    public void Dispose() => _commandLine.Dispose();

    private string At(string name) => _commandLine.At(name);

    /// <summary>
    /// A project whose Makefile names its compiler, which has an archive, and which runs a program of its own to make a source.
    /// The program says by which standard of C it was compiled.
    /// </summary>
    private void WriteProject()
    {
        File.WriteAllText(At("table.c"), "#include <stdio.h>\nint main(void) { puts(\"const int table[] = { 40, 2 };\"); return 0; }\n");
        File.WriteAllText(At("sum.c"), "extern const int table[];\nint sum(void) { return table[0] + table[1]; }\n");
        File.WriteAllText(At("standard.c"), "long standard(void) { return __STDC_VERSION__; }\n");
        File.WriteAllText(At("main.c"), "#include <stdio.h>\nint sum(void);\nlong standard(void);\nint main(void) { printf(\"%d %ld\\n\", sum(), standard()); return 0; }\n");
        File.WriteAllText(At("Makefile"), """
            CC = gcc -std=gnu99
            CFLAGS = -O2 -Wall -Werror

            program: main.o libparts.a
            	$(CC) -o $@ main.o -L. -lparts -lm

            libparts.a: sum.o standard.o generated.o
            	ar rcu $@ sum.o standard.o generated.o
            	ranlib $@

            generated.c: table
            	./table > $@

            table: table.o
            	$(CC) -o $@ table.o
            """ + "\n");
    }

    [Fact]
    public void MakesAProjectWhoseMakefileNamesItsCompiler()
    {
        WriteProject();
        _commandLine.Rilica("make", "-j4").Succeeded();
        Assert.Equal("42 201710\n", _commandLine.Run(At("program"), []).Succeeded().Output);
        Assert.Contains("is up to date", _commandLine.Rilica("make").Succeeded().Output);

        // With the names of the host's compilers, the options stay that the Makefile has written beside them
        _commandLine.Rilica("env", "--shims", "make", "-B", "-j4").Succeeded();
        Assert.Equal("42 199901\n", _commandLine.Run(At("program"), []).Succeeded().Output);
    }

    [Fact]
    public void GivesMakeTheCompiler()
    {
        WriteProject();
        string LineOf(params string[] arguments) => _commandLine.Rilica([.. arguments, "-n", "table.o"]).Succeeded().Lines.Single();

        string compiler = $"{At("home")}/toolchains/aarch64-unknown-linux-musl-[0-9a-f]{{16}}/bin/{Compiler}";
        Assert.Matches($"^{compiler} -O2 -Wall -Werror +-c -o table.o table.c$", LineOf("make"));
        Assert.StartsWith("mine -O2", LineOf("make", "CC=mine"));

        // (what `rilica make` is there for: a Makefile's variable wins over one of the environment)
        Assert.StartsWith("gcc -std=gnu99 -O2", LineOf("env", "make"));

        Assert.StartsWith("GNU Make", _commandLine.Rilica("make", "--version").Succeeded().Output);
        string make = _commandLine.Script("other-make", "printf '<%s>' \"$@\"; exit 5");
        var result = _commandLine.RilicaWith([("RILICA_MAKE", make), ("RILICA_VERBOSE", "1")], "make", "a b", "--help");
        Assert.Equal(5, result.ExitCode);
        Assert.Matches($"^<CC={compiler}><a b><--help>$", result.Output);
        Assert.Contains($"\nrilica make: {make} CC=", "\n" + result.Error);
    }

    [Fact]
    public void RunsACommandWithTheToolchain()
    {
        const string script = """echo "$1 $CC"; command -v "${CC##*/}"; command -v gcc; command -v uname; echo "$RILICA_TOOLCHAIN"; echo "$PKG_CONFIG_LIBDIR"; exit 7""";
        CommandLine.Result Run(params string[] options) => _commandLine.RilicaWith([("PKG_CONFIG_LIBDIR", null)], ["env", .. options, "sh", "-c", script, "sh", "--shims"]);

        var result = Run("--shims");
        Assert.Equal((7, ""), (result.ExitCode, result.Error));
        string toolchain = result.Lines[^2];
        Assert.Equal(
            [$"--shims {toolchain}/bin/{Compiler}", $"{toolchain}/bin/{Compiler}", $"{toolchain}/shims/gcc", $"{toolchain}/shims/uname", toolchain, $"{MuslSysroot.Path}/lib/pkgconfig"],
            result.Lines);

        // What configures a build and what makes it are two calls, and have one compiler
        result = Run("--");
        Assert.Equal(7, result.ExitCode);
        Assert.Equal($"--shims {toolchain}/bin/{Compiler}", result.Lines[0]);
        Assert.DoesNotContain($"{toolchain}/shims", result.Output);
        Assert.Equal("mine\n", _commandLine.RilicaWith([("PKG_CONFIG_LIBDIR", "mine")], "env", "sh", "-c", "echo $PKG_CONFIG_LIBDIR").Succeeded().Output);

        Assert.Equal("aarch64\n", _commandLine.Rilica("env", "--shims", "uname", "-m").Succeeded().Output);
        Assert.Equal(_commandLine.Run("uname", [], "-sr").Succeeded().Output, _commandLine.Rilica("env", "--shims", "uname", "-sr").Succeeded().Output);
        Assert.Equal(1, _commandLine.Rilica("env", "--shims", "uname", "--no-such-option").ExitCode);
    }

    [Fact]
    public void PrintsTheVariablesForAShell()
    {
        // (a home whose name a shell would take apart)
        (string, string?)[] home = [("RILICA_HOME", At("it's a home")), ("PKG_CONFIG_LIBDIR", null)];
        var result = _commandLine.RilicaWith(home, "env").Succeeded();
        File.WriteAllText(At("variables"), result.Output);
        var lines = _commandLine.Run("sh", [], "-c", ". ./variables; echo \"$CC\"; command -v \"$CC\"; echo \"$RILICA_TOOLCHAIN\"; env | grep -c '^PKG_CONFIG_LIBDIR='").Succeeded().Lines;

        // Makefiles do not quote the compiler, so its path cannot be what they are given
        Assert.StartsWith(At("it's a home/toolchains/"), lines[2]);
        Assert.Equal([Compiler, $"{lines[2]}/bin/{Compiler}", lines[2], "1"], lines);
        Assert.StartsWith($"rilica env: warning: The path {lines[2]} has characters that Makefiles do not expect.", result.Error);

        WriteProject();
        _commandLine.RilicaWith(home, "make").Succeeded();
        Assert.Equal("42 201710\n", _commandLine.Run(At("program"), []).Succeeded().Output);
    }

    [Fact]
    public void SaysWhatItCannotRun()
    {
        var result = _commandLine.Rilica("env", "no-such-command", "x");
        Assert.Equal((127, "", "rilica env: error: cannot run no-such-command: No such file or directory\n"), (result.ExitCode, result.Output, result.Error));

        File.WriteAllText(At("no-program"), "");
        result = _commandLine.Rilica("env", "./no-program");
        Assert.Equal((126, "rilica env: error: cannot run ./no-program: Permission denied\n"), (result.ExitCode, result.Error));

        result = _commandLine.Rilica("env", "--shim", "make");
        Assert.Equal((1, "", "rilica env: error: unknown option '--shim': rilica env [--shims] [--] [COMMAND [ARG...]]\n"), (result.ExitCode, result.Output, result.Error));
        Assert.StartsWith("Usage: rilica env ", _commandLine.Rilica("env", "--help").Succeeded().Output);

        result = _commandLine.RilicaWith([("RILICA_MAKE", At("make"))], "make");
        Assert.Equal((127, $"rilica make: error: cannot run {At("make")}: No such file or directory\n"), (result.ExitCode, result.Error));
    }

    [Fact]
    public void IsListedWithTheOtherCommands()
    {
        string help = _commandLine.Rilica("--help").Succeeded().Output;
        Assert.All(["cc", EnvCommand.Name, MakeCommand.Name, GnuLdCommand.Name, "ld", "compile", "library"], name => Assert.Matches($@"(?m)^  {name} ", help));
    }
}
