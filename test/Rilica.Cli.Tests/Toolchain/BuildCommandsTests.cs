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
        Assert.SkipWhen(OperatingSystem.IsWindows(), "rilica env and rilica make need Linux or macOS.");
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
    }

    public void Dispose() => _commandLine.Dispose();

    private string At(string name) => _commandLine.At(name);

    private static bool IsProgram(string name) => ClangLocator.FindProgram(name, Environment.GetEnvironmentVariable("PATH")) is not null;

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

        string compiler = $"{At("home")}/toolchains/aarch64-unknown-linux-musl-[0-9a-f]{{16}}/bin/{Compiler}", strip = compiler.Replace("clang", "strip");
        Assert.Matches($"^{compiler} -O2 -Wall -Werror +-c -o table.o table.c$", LineOf("make"));
        Assert.StartsWith("mine -O2", LineOf("make", "CC=mine"));

        // (what `rilica make` is there for: a Makefile's variable wins over one of the environment)
        Assert.StartsWith("gcc -std=gnu99 -O2", LineOf("env", "make"));

        Assert.StartsWith("GNU Make", _commandLine.Rilica("make", "--version").Succeeded().Output);
        string make = _commandLine.Script("other-make", "printf '<%s>' \"$@\"; exit 5");
        var result = _commandLine.RilicaWith([("RILICA_MAKE", make), ("RILICA_VERBOSE", "1")], "make", "a b", "--help");
        Assert.Equal(5, result.ExitCode);
        Assert.Matches($"^<CC={compiler}><CXX={compiler}\\+\\+><STRIP={strip}><a b><--help>$", result.Output);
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
        Assert.Equal(OperatingSystem.IsMacOS(), result.Output.Contains($"\n{toolchain}/macos/uname\n"));
        Assert.Equal(
            ["mine", "mine.cmake", $"{toolchain}/share:mine/share", $"{toolchain}/bin/{Compiler}++"],
            _commandLine.RilicaWith(
                [("PKG_CONFIG_LIBDIR", "mine"), ("CMAKE_TOOLCHAIN_FILE", "mine.cmake"), ("XDG_DATA_DIRS", "mine/share"), ("CXX", "g++")],
                "env", "sh", "-c", "echo $PKG_CONFIG_LIBDIR; echo $CMAKE_TOOLCHAIN_FILE; echo $XDG_DATA_DIRS; echo $CXX").Succeeded().Lines);

        Assert.Equal("aarch64\n", _commandLine.Rilica("env", "--shims", "uname", "-m").Succeeded().Output);
        Assert.Equal(_commandLine.Run("uname", [], "-sr").Succeeded().Output.Replace("Darwin", "Linux"), _commandLine.Rilica("env", "--shims", "uname", "-sr").Succeeded().Output);
        Assert.Equal(1, _commandLine.Rilica("env", "--shims", "uname", "--no-such-option").ExitCode);
    }

    /// <summary>A build that asks for the system has to hear of the one that it is for, without another option than on Linux.</summary>
    [Fact]
    public void HasABuildOnMacOSBeForLinux()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Only on macOS are the tools of the system for another one.");
        string AnswerOf(params string[] arguments) => _commandLine.Rilica(["env", .. arguments]).Succeeded().Output;
        Assert.Equal("Linux\n", AnswerOf("uname"));
        Assert.Equal("aarch64\n", AnswerOf("uname", "-m"));
        Assert.Equal("aarch64\n", AnswerOf("uname", "-p"));
        Assert.Equal("Linux aarch64 aarch64\n", AnswerOf("uname", "-smp"));
        Assert.DoesNotMatch("Darwin|arm64", AnswerOf("uname", "-srvm"));

        // macOS's own ar makes an archive of nothing of such an object, and says that all is well
        File.WriteAllText(At("one.c"), "int one(void) { return 1; }\n");
        File.WriteAllText(At("main.c"), "int one(void);\nint main(void) { return one() - 1; }\n");
        AnswerOf("sh", "-c", "$CC -c one.c && ar rc libone.a one.o && ranlib libone.a && $CC main.c libone.a -o main && ./main");
        Assert.Contains(" T one\n", AnswerOf("nm", "libone.a"));
        _commandLine.Run("/usr/bin/ar", [], "rcs", "libnone.a", "one.o").Succeeded();
        var result = _commandLine.Rilica("cc", "main.c", "libnone.a", "-o", "main");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("rilica ld.lld: error: libnone.a is empty: the ar and the libtool of macOS leave out objects that are not for macOS.", result.Error);

        // What a build makes for this machine to run it goes through the same tools
        File.WriteAllText(At("host.c"), "int one(void);\nint main(void) { return one() - 1; }\n");
        AnswerOf("sh", "-c", "cc -c one.c -o host-one.o && ar rcs libhost.a host-one.o && cc host.c libhost.a -o host && ./host && file host | grep -q Mach-O");
    }

    /// <summary>The ar that a build has comes with clang, and not with macOS.</summary>
    [Fact]
    public void NeedsAnArchiverOnMacOS()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Elsewhere the ar of the system does.");
        string clang = _commandLine.Script("clang", "echo clang version 20.1.8");
        CommandLine.Result Env() => _commandLine.RilicaWith([("RILICA_CLANG", clang), ("PATH", "/usr/bin:/bin")], "env", "true");
        void IsRefused() => Assert.Equal(
            (1, $"rilica env: error: there is no llvm-ar for {clang}, and the ar of macOS leaves out objects that are not for macOS: `brew install llvm@23` installs both\n"),
            (Env() is var result ? result.ExitCode : 0, result.Error));
        IsRefused();

        // (one that is installed later is found, and missed when it has gone)
        string archiver = _commandLine.Script("llvm-ar", "echo LLVM version 20.1.8");
        Env().Succeeded();
        File.Delete(archiver);
        IsRefused();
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
    public void StripsNothingOfWhatItHasMade()
    {
        File.WriteAllText(At("hello.c"), "#include <stdio.h>\nint main(void) { puts(\"hello\"); return 0; }\n");
        _commandLine.Rilica("env", "sh", "-c", "$CC -c hello.c && ar rcs libhello.a hello.o && $CC hello.o -o hello && $CC -shared hello.o -o libhello.so").Succeeded();
        string[] files = ["hello", "hello.dll", "hello.o", "libhello.a", "libhello.so"];
        byte[][] before = [.. files.Select(file => File.ReadAllBytes(At(file)))];

        _commandLine.Rilica(["strip", "-s", "--remove-section=.note", "-R", ".comment", .. files]).Succeeded();
        Assert.Equal(before, files.Select(file => File.ReadAllBytes(At(file))));

        // (as BusyBox does, whose program is the one that is stripped)
        _commandLine.Rilica("strip", "-s", "hello", "-o", "stripped").Succeeded();
        Assert.Equal("hello\n", _commandLine.Run(At("stripped"), []).Succeeded().Output);

        // The file that is written can be the one that is read, by another name
        File.CreateSymbolicLink(At("alias.o"), "hello.o");
        _commandLine.Rilica("strip", "-o", "hello.o", "alias.o").Succeeded();
        Assert.Equal(before[2], File.ReadAllBytes(At("hello.o")));
        Assert.DoesNotContain(_commandLine.Files, static name => name.StartsWith("hello.o.", StringComparison.Ordinal));

        // An object of an assembly file is not of the processor that the host's strip is for
        File.WriteAllText(At("add.S"), ".globl add\nadd: add w0, w0, w1\n ret\n");
        _commandLine.Rilica("cc", "-c", "add.S").Succeeded();
        _commandLine.Rilica("strip", "-g", "add.o").Succeeded();

        foreach (var (error, arguments) in ((string, string[])[])[("-o: there is more than one file to strip", ["-o", "out", "hello.o", "add.o"]), ("cannot write no/out: ", ["-o", "no/out", "hello.o"])])
        {
            var failed = _commandLine.Rilica(["strip", .. arguments]);
            Assert.Equal((1, ""), (failed.ExitCode, failed.Output));
            Assert.Matches($"^rilica strip: error: {error}.*\n$", failed.Error);
        }

        // A program of the host is stripped by the host's
        Assert.SkipUnless(File.Exists("/usr/bin/strip"), "There is no strip.");
        File.Copy("/bin/sh", At("sh"));
        _commandLine.Rilica(["strip", .. OperatingSystem.IsMacOS() ? (string[])[] : ["-K", "hello.o"], "hello.o", "sh"]).Succeeded();
        Assert.NotEqual(0, _commandLine.Rilica("strip", "--no-such-option", "sh").ExitCode);
    }

    /// <summary>
    /// The <c>configure</c> of FFmpeg does not read <c>STRIP</c> and writes <c>strip</c> into its Makefiles, and <c>install -s</c> runs
    /// the <c>strip</c> of the path.
    /// </summary>
    [Fact]
    public void StripsNothingWithoutTheVariable()
    {
        File.WriteAllText(At("hello.c"), "#include <stdio.h>\nint main(void) { puts(\"hello\"); return 0; }\n");
        File.WriteAllText(At("Makefile"), "STRIPS = strip\nhello: hello_g\n\t$(STRIPS) -o $@ $<\nhello_g: hello.c\n\t$(CC) -o $@ $<\n");
        _commandLine.Rilica("env", "make").Succeeded();
        Assert.Equal("hello\n", _commandLine.Run(At("hello"), []).Succeeded().Output);
        File.Delete(At("hello"));
        _commandLine.Rilica("make").Succeeded();
        Assert.Equal("hello\n", _commandLine.Run(At("hello"), []).Succeeded().Output);

        _commandLine.Rilica("env", "install", "-s", "hello", "installed").Succeeded();
        Assert.Equal("hello\n", _commandLine.Run(At("installed"), []).Succeeded().Output);

        // A program of the host is given to the strip that the build finds without this one
        _commandLine.Script("path/strip", "echo \"mine $*\"");
        (string, string?)[] path = [("PATH", $"{At("path")}:{Environment.GetEnvironmentVariable("PATH")}")];
        File.Copy("/bin/sh", At("sh"));
        Assert.Equal("mine -s sh\n", _commandLine.RilicaWith(path, "env", "strip", "-s", "hello", "sh").Succeeded().Output);

        // (which can be a script that calls this one)
        Assert.SkipUnless(File.Exists("/usr/bin/strip"), "There is no strip.");
        _commandLine.Script("path/strip", $"echo again; exec '{CommandLine.Dotnet}' '{CommandLine.Tool}' strip \"$@\"");
        Assert.Equal("again\n", _commandLine.RilicaWith(path, "env", "strip", "sh").Succeeded().Output);
    }

    [Fact]
    public void LeavesToTheSystemsStripWhatIsNotItsOwn()
    {
        File.WriteAllText(At("hello.c"), "#include <stdio.h>\nint main(void) { puts(\"hello\"); return 0; }\n");
        string toolchain = _commandLine.Rilica("env", "sh", "-c", "$CC -c hello.c && echo $RILICA_TOOLCHAIN").Succeeded().Lines.Single();
        byte[] made = File.ReadAllBytes(At("hello.o"));
        File.Copy("/bin/sh", At("sh"));

        // A file as large as those of big programs with their debug information, and archives that end too early
        using (var large = File.Create(At("large")))
        {
            large.Write(File.ReadAllBytes(At("sh")).AsSpan(0, 64));
            large.SetLength(3L << 30);
        }

        File.WriteAllText(At("short.a"), $"!<arch>\n{"a.o/",-16}{0,-12}{0,-6}{0,-6}{"100644",-8}{100,-10}`\nabc");
        File.WriteAllText(At("thin.a"), $"!<thin>\n{"none.o/",-16}{0,-12}{0,-6}{0,-6}{"100644",-8}{100,-10}`\n");

        _commandLine.Script("path/strip", "echo \"mine $*\"");
        (string, string?)[] path = [("PATH", $"{At("path")}:{Environment.GetEnvironmentVariable("PATH")}")];
        foreach (string arguments in (string[])["large", "short.a", "thin.a", "-o out -gK main sh", "-o out --remove-relocations .text sh", "-o out --option-of-another-strip value sh"])
        {
            Assert.Equal($"mine {arguments}\n", _commandLine.RilicaWith(path, ["strip", .. arguments.Split(' ')]).Succeeded().Output);
        }

        // Options that are one word, and those in a file, are known for the files of the toolchain too
        File.WriteAllText(At("options"), "-s hello.o");
        foreach (string arguments in (string[])["-so out hello.o", "-gK sh -o out hello.o", "-Rsh --output-file=out hello.o", "--remove-relocations sh --output-file out hello.o", "-o out @options"])
        {
            Assert.Equal("", _commandLine.RilicaWith(path, ["strip", .. arguments.Split(' ')]).Succeeded().Output);
            Assert.Equal(made, File.ReadAllBytes(At("out")));
            File.Delete(At("out"));
        }

        // Scripts that call this one again each have their turn, and the last of all is the system's
        Assert.SkipUnless(File.Exists("/usr/bin/strip"), "There is no strip.");
        foreach (string name in (string[])["first", "second"])
        {
            _commandLine.Script($"{name}/strip", $"echo {name}; exec '{CommandLine.Dotnet}' '{CommandLine.Tool}' strip \"$@\"");
        }

        Assert.Equal("first\nsecond\n", _commandLine.RilicaWith([("PATH", $"{At("first")}:{At("second")}:{Environment.GetEnvironmentVariable("PATH")}")], "strip", "sh").Succeeded().Output);

        // Where the path has nothing but the toolchain, a program in the directory of the sources is not the system's
        _commandLine.Script("strip", "echo planted");
        Assert.Equal("", _commandLine.RilicaWith([("PATH", $"{toolchain}/bin")], "strip", "sh").Succeeded().Output);
    }

    /// <summary>A device cannot be replaced by a file: a build of root would take <c>/dev/null</c> from the whole system.</summary>
    [Fact]
    public void KnowsDevices()
    {
        Assert.True(FileSystem.IsDevice("/dev/null"));
        Assert.True(FileSystem.IsDevice("/dev/../dev/null"));
        Assert.False(FileSystem.IsDevice("/dev/no-such-device"));
        File.WriteAllText(At("null"), "");
        Assert.False(FileSystem.IsDevice(At("null")));
    }

    /// <summary>
    /// CMake and Meson are told that the target is another than this machine. Otherwise they compile what is for x64, and find the
    /// headers and the libraries of the host.
    /// </summary>
    [Fact]
    public void ConfiguresAProjectOfCMake()
    {
        Assert.SkipUnless(IsProgram("cmake") && IsProgram("ninja"), "There is no CMake with Ninja.");
        File.WriteAllText(At("CMakeLists.txt"), """
            cmake_minimum_required(VERSION 3.21)
            project(sum)
            include(CheckCSourceRuns)
            include(CheckTypeSize)
            check_type_size("long double" LONG_DOUBLE)
            check_c_source_runs("int main(void) { return 0; }" RUNS)
            find_library(MATH m REQUIRED)
            find_path(ELF elf.h REQUIRED)
            find_library(HOST NAMES c.so.6 z.so.1 zstd)
            message(NOTICE "${CMAKE_SYSTEM_PROCESSOR} ${RUNS} ${MATH} ${ELF} ${HOST} ${CMAKE_SIZEOF_VOID_P} ${CMAKE_C_BYTE_ORDER} ${LONG_DOUBLE}")
            add_executable(sum main.c)
            target_link_libraries(sum ${MATH})
            enable_testing()
            add_test(NAME sum COMMAND sum)
            """);
        File.WriteAllText(At("main.c"), "#include <math.h>\n#include <stdio.h>\nint main(int argc, char **argv) { return printf(\"%g\\n\", sqrt(argc)) < 0; }\n");

        var configured = _commandLine.RilicaWith([("CMAKE_TOOLCHAIN_FILE", null)], "env", "cmake", "-G", "Ninja", "-B", "build").Succeeded();
        Assert.Contains($"aarch64 1 {MuslSysroot.Path}/lib/libm.a {MuslSysroot.Path}/include HOST-NOTFOUND 8 LITTLE_ENDIAN 16\n", configured.Error);
        _commandLine.Run("cmake", [], "--build", "build").Succeeded();
        Assert.Equal("2\n", _commandLine.Run(At("build/sum"), [], "a", "b", "c").Succeeded().Output);
        _commandLine.Run("cmake", [], "--build", "build", "--target", "test").Succeeded();
    }

    [Fact]
    public void ConfiguresAProjectOfMeson()
    {
        Assert.SkipUnless(IsProgram("meson") && IsProgram("ninja"), "There is no Meson with Ninja.");
        File.WriteAllText(At("meson.build"), """
            project('sum', 'c')
            math = meson.get_compiler('c').find_library('m')
            message('@0@ @1@'.format(host_machine.cpu_family(), meson.get_compiler('c').run('int main(void) { return 3; }').returncode()))
            test('sum', executable('sum', 'main.c', dependencies: math))
            """);
        File.WriteAllText(At("main.c"), "#include <math.h>\n#include <stdio.h>\nint main(int argc, char **argv) { return printf(\"%g\\n\", sqrt(argc)) < 0; }\n");

        Assert.Contains("Message: aarch64 3\n", _commandLine.Rilica("env", "meson", "setup", "build", "--cross-file", "rilica").Succeeded().Output);
        _commandLine.Run("ninja", [], "-C", "build", "test").Succeeded();
        Assert.Equal("2\n", _commandLine.Run(At("build/sum"), [], "a", "b", "c").Succeeded().Output);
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
        Assert.All(["cc", EnvCommand.Name, MakeCommand.Name, CargoCommand.Name, GnuLdCommand.Name, "ld", "compile", "library"], name => Assert.Matches($@"(?m)^  {name} ", help));
    }
}
