using System.Text.RegularExpressions;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary><c>rilica cc</c>: clang as a cross compiler for a build.</summary>
public sealed class CcCommandTests : IDisposable
{
    private const string Hello = "#include <stdio.h>\nint main(int argc, char **argv) { printf(\"hello %d\\n\", argc); return argc - 1; }\n";

    private readonly CommandLine _commandLine = new();

    public CcCommandTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "rilica cc needs Linux or macOS.");
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        File.WriteAllText(At("hello.c"), Hello);
    }

    public void Dispose() => _commandLine.Dispose();

    private string At(string name) => _commandLine.At(name);

    /// <summary>The compiler as a build has it.</summary>
    private string Compiler()
    {
        string linker = _commandLine.Rilica("cc", "-print-prog-name=ld").Succeeded().Lines.Single();
        Assert.True(File.Exists(linker), linker);
        return linker[..^"ld".Length] + "clang";
    }

    /// <summary>What a file begins with: <c>BC</c> for bitcode, <c>ELF</c> for machine code.</summary>
    private string KindOf(string file)
    {
        byte[] data = File.ReadAllBytes(At(file));
        return data.AsSpan().StartsWith("BC"u8) ? "BC" : data.AsSpan().StartsWith("\u007FELF"u8) ? "ELF" : "text";
    }

    [Fact]
    public void MakesAProgram()
    {
        var result = _commandLine.Rilica("cc", "-O2", "hello.c", "-o", "hello").Succeeded();
        Assert.Equal(("", ""), (result.Output, result.Error));
        Assert.Equal(["hello", "hello.c", "hello.dll", "hello.runtimeconfig.json"], _commandLine.Files);

        result = _commandLine.Run(At("hello"), [], "x");
        Assert.Equal((1, "hello 2\n"), (result.ExitCode, result.Output));
        Assert.Equal("hello 1\n", _commandLine.Run(CommandLine.Dotnet, [], "hello.dll").Succeeded().Output);

        // (as rustc links; clang 18 says of the last one that it is not used)
        Assert.Equal("", _commandLine.Rilica("cc", "hello.c", "-o", "static", "-static", "-no-pie").Succeeded().Error);
    }

    [Fact]
    public void MakesALibrary()
    {
        File.WriteAllText(_commandLine.At("words.c"), "#include <string.h>\nstatic int own(void) { return 1; } int words_length(const char *text) { return strlen(text) + own(); } int words_other(void) { return 2; }");
        _commandLine.Rilica("cc", "-shared", "-fPIC", "-O2", "-Wl,-soname,libwords.so.1", "words.c", "-o", "libwords.so.1.0").Succeeded();
        Assert.Equal(["words_length", "words_other"], _commandLine.ExportsOf("libwords.dll"));

        _commandLine.Rilica("cc", "-shared", "-flto=thin", "-Wl,--rilica-export=words_length,--rilica-assembly-name=Words", "words.c", "-o", "words.so").Succeeded();
        Assert.Equal(["words_length"], _commandLine.ExportsOf("Words.dll"));
    }

    [Fact]
    public void MakesOfEverySourceWhatABuildAsksFor()
    {
        string compiler = Compiler();
        CommandLine.Result Compile(params string[] arguments) => _commandLine.Run(compiler, [], arguments).Succeeded();

        Assert.Equal("", Compile("-c", "-Werror", "-MMD", "hello.c").Error);
        Assert.Equal("BC", KindOf("hello.o"));
        Assert.StartsWith("hello.o: hello.c", File.ReadAllText(At("hello.d")));

        // (the crate cc takes an option for not supported if there is a word about it)
        Assert.Equal("", Compile("-c", "-flto=thin", "hello.c", "-o", "thin.o").Error);
        Assert.Equal("BC", KindOf("thin.o"));
        File.WriteAllText(At("arguments"), "-c -fno-lto -ffat-lto-objects hello.c -o fat.o");
        Assert.Equal(
            "rilica cc: warning: -fno-lto is ignored: objects for Rilica are always LLVM bitcode\n" +
            "rilica cc: warning: -ffat-lto-objects is ignored: objects for Rilica are always LLVM bitcode\n",
            Compile("@arguments").Error);
        Assert.Equal("BC", KindOf("fat.o"));

        File.WriteAllText(At("add.S"), ".globl add\nadd: add w0, w0, w1\n ret\n");
        Compile("-c", "add.S");
        Assert.Equal("ELF", KindOf("add.o"));

        Assert.Contains(".globl\tmain", Compile("-S", "hello.c", "-o", "-").Output);
        Assert.Contains("target triple = \"aarch64-unknown-linux-musl\"", Compile("-S", "-emit-llvm", "hello.c", "-o", "-").Output);
        Assert.Contains("clang version", Compile("--version").Output);
        Assert.Equal("aarch64-unknown-linux-musl\n", Compile("-dumpmachine").Output);

        var result = _commandLine.Run(compiler, [], "--target=x86_64-linux-gnu", "-c", "hello.c");
        Assert.Equal((1, "rilica cc: error: this compiler is for aarch64-unknown-linux-musl, not x86_64-linux-gnu\n"), (result.ExitCode, result.Error));
    }

    /// <summary>The sysroot of the tests as it is without what <c>eng/libcxx/build.sh</c> adds.</summary>
    private string SysrootWithoutCxx()
    {
        foreach (string directory in (string[])["lib", "include"])
        {
            Directory.CreateDirectory(At($"sysroot/{directory}"));
            foreach (string path in Directory.GetFileSystemEntries(Path.Combine(MuslSysroot.Path!, directory)).Where(static path => !Path.GetFileName(path).Contains("c++", StringComparison.Ordinal)))
            {
                File.CreateSymbolicLink(At($"sysroot/{directory}/{Path.GetFileName(path)}"), path);
            }
        }

        File.CreateSymbolicLink(At("sysroot/sysroot.json"), Path.Combine(MuslSysroot.Path!, "sysroot.json"));
        return At("sysroot");
    }

    /// <summary>A project in C may ask for a compiler of C++ too (it is CMake's default), and has to be built then.</summary>
    [Fact]
    public void CompilesCxxWithoutItsLibrary()
    {
        string sysroot = SysrootWithoutCxx();
        CommandLine.Result Compile(params string[] arguments) => _commandLine.RilicaWith([("RILICA_MUSL_SYSROOT", sysroot)], ["c++", .. arguments]);
        File.WriteAllText(At("add.cc"), "#include <stdio.h>\ntemplate <class T> T add(T a, T b) { return a + b; }\nint main() { printf(\"%d\\n\", add(40, 2)); }\n");
        Assert.Equal(("", ""), (Compile("-Wall", "-Werror", "add.cc", "-o", "add").Succeeded() is var result ? result.Output : "", result.Error));
        Assert.Equal("42\n", _commandLine.Run(At("add"), []).Succeeded().Output);

        File.WriteAllText(At("words.cc"), "#include <string>\nstd::string word() { return \"word\"; }\n");
        result = Compile("-c", "words.cc");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("words.cc:1:", result.Error);
        Assert.Contains("the sysroot has no standard library of C++, which eng/libcxx/build.sh adds", result.Error);
        Assert.DoesNotContain("words.cc:2:", result.Error);
    }

    [Fact]
    public void CompilesCxxWithItsLibrary()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(MuslSysroot.Path!, "lib", "libc++.a")), "The sysroot has no library of C++: eng/libcxx/build.sh builds it.");
        File.WriteAllText(At("words.cc"), """
            #include <iostream>
            #include <stdexcept>
            #include <string>
            int main(int argc, char **argv)
            {
                try { throw std::runtime_error(std::string("thrown ") + argv[1]); }
                catch (const std::exception &e) { std::cout << e.what() << std::endl; }
            }
            """);
        Assert.Equal("", _commandLine.Rilica("c++", "-Wall", "-Werror", "words.cc", "-o", "words").Succeeded().Error);
        Assert.Equal("thrown and caught\n", _commandLine.Run(At("words"), [], "and caught").Succeeded().Output);
    }

    [Fact]
    public void SaysThatALinkLacksTheLibraryOfCxx()
    {
        File.WriteAllText(At("new.cc"), "int main(int argc, char **) { return *new int(argc) - 1; }\n");
        var result = _commandLine.RilicaWith([("RILICA_MUSL_SYSROOT", SysrootWithoutCxx())], "c++", "-O0", "new.cc", "-o", "new");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("  _Znwm", result.Error);
        Assert.Contains("\nnote: the sysroot has no standard library of C++, which eng/libcxx/build.sh adds\n", result.Error);
    }

    [Fact]
    public void KeepsWhatIsOfTheHostOut()
    {
        string compiler = Compiler();
        Directory.CreateDirectory(At("host"));
        File.WriteAllText(At("host/ofhost.h"), "");
        File.WriteAllText(At("ask.c"), "#if __has_include(<ofhost.h>)\n#error the host's\n#endif\n");
        (string, string?)[] environment = [("CPATH", At("host")), ("C_INCLUDE_PATH", At("host")), ("RILICA_VERBOSE", "1")];

        var result = _commandLine.Run(compiler, environment, "-c", "ask.c").Succeeded();
        Assert.Contains("rilica cc: clang does not see these variables, which are for programs of the host: CPATH C_INCLUDE_PATH\n", result.Error);
        // (the path of the clang, which may have been given by its name)
        Assert.Matches($"rilica cc: /.*{Regex.Escape(Path.GetFileName(Clang.Path!))} --no-default-config --target=aarch64-unknown-linux-musl ", result.Error);

        // (clang's own variable for more arguments, and a sysroot that a Makefile leaves empty)
        _commandLine.Run(compiler, [("CCC_OVERRIDE_OPTIONS", "+-fno-lto")], "--sysroot=", "-c", "ask.c", "-H", "-include", "stdio.h", "-o", "ask.o").Succeeded();
        Assert.Equal("BC", KindOf("ask.o"));
        Assert.DoesNotContain(" /usr/include", _commandLine.Run(compiler, [], "--sysroot=", "-c", "ask.c", "-H", "-include", "stdio.h").Error);
    }

    [Fact]
    public void DoesNotRunItselfAsClang()
    {
        _commandLine.Script("clang-script", $"exec '{CommandLine.Dotnet}' '{CommandLine.Tool}' cc \"$@\"");
        var result = _commandLine.RilicaWith([("RILICA_CLANG", At("clang-script"))], "cc", "-c", "hello.c");
        Assert.Equal((1, ""), (result.ExitCode, result.Output));
        Assert.Contains("is no clang", result.Error);

        // (one that says a version, and so is taken for clang)
        _commandLine.Script("clang-script", $"[ \"$1\" != --version ] || {{ echo clang version 20.1.0; exit; }}\nexec '{CommandLine.Dotnet}' '{CommandLine.Tool}' cc \"$@\"");
        result = _commandLine.RilicaWith([("RILICA_CLANG", At("clang-script"))], "cc", "-c", "hello.c");
        Assert.Equal((1, "rilica cc: error: the clang that this command runs has run it again: RILICA_CLANG has to name clang itself\n"), (result.ExitCode, result.Error));
    }

    [Fact]
    public void KeepsWhatIsOfACrossCompilerOut()
    {
        // (a clang that finds a GCC for the processor beside itself, as where Ubuntu's gcc-aarch64-linux-gnu is installed. Later
        // versions than 18 do not look there)
        const string gcc = "usr/lib/gcc-cross/aarch64-linux-gnu/13";
        foreach (string directory in (string[])["usr/bin", gcc, "usr/aarch64-linux-gnu/include", "usr/aarch64-linux-gnu/lib"])
        {
            Directory.CreateDirectory(At(directory));
        }

        File.CreateSymbolicLink(At("usr/bin/clang"), _commandLine.Run("sh", [], "-c", $"command -v '{Clang.Path}'").Succeeded().Lines.Single());
        File.WriteAllText(At(gcc + "/crtbegin.o"), "");
        File.WriteAllText(At("usr/aarch64-linux-gnu/include/stdio.h"), "#error glibc's\n");
        File.WriteAllText(At("usr/aarch64-linux-gnu/lib/libm.a"), "glibc's");

        _commandLine.RilicaWith([("RILICA_CLANG", At("usr/bin/clang"))], "cc", "hello.c", "-lm", "-o", "hello").Succeeded();
        Assert.Equal("hello 1\n", _commandLine.Run(At("hello"), []).Succeeded().Output);
    }

    [Fact]
    public void SaysWhatItDoesInAFileThatIsAskedFor()
    {
        string compiler = Compiler();
        var result = _commandLine.Run(compiler, [("RILICA_LOG", At("log"))], "-fno-lto", "hello.c", "-o", "hello").Succeeded();
        Assert.Equal(("", ""), (result.Output, result.Error));
        string log = File.ReadAllText(At("log"));
        Assert.Contains("rilica cc: warning: -fno-lto is ignored", log);
        Assert.Contains("rilica ld.lld: This does the same as: rilica compile ", log);

        // (an error is for whom it always is, and is in the file after what led to it)
        result = _commandLine.Run(compiler, [("RILICA_LOG", At("log"))], "--target=x", "hello.c");
        const string error = "rilica cc: error: this compiler is for aarch64-unknown-linux-musl, not x\n";
        Assert.Equal(error, result.Error);
        Assert.EndsWith(error, File.ReadAllText(At("log")));
    }

    /// <summary>The compiler is one that tells what process it is.</summary>
    [Fact]
    public void BecomesTheCompiler()
    {
        // (macOS has no /proc, and its ps does not know what is ignored)
        string signals = OperatingSystem.IsMacOS()
            ? """
              perl -MPOSIX -e '
                  sigprocmask(SIG_BLOCK, POSIX::SigSet->new, my $blocked = POSIX::SigSet->new);
                  my ($mask, $ignored) = (0, ($SIG{PIPE} // "") eq "IGNORE" ? 1 << 12 : 0);
                  $blocked->ismember($_) and $mask |= 1 << ($_ - 1) for 1 .. 31;
                  printf "SigBlk: %x\nSigIgn: %x\n", $mask, $ignored'
              """
            : "grep -E 'Sig(Blk|Ign)' /proc/self/status";
        string clang = _commandLine.Script("clang", $"[ \"$1\" = --version ] && {{ echo clang version 20.1.8; exit; }}; echo $$ $PPID; {signals}; echo \"[$CPATH]\"; exit 7");
        var result = _commandLine.Run(
            "/bin/sh", [("RILICA_CLANG", clang), ("RILICA_HOME", At("home")), ("RILICA_MUSL_SYSROOT", MuslSysroot.Path), ("CPATH", "/x")],
            "-c", $"echo $$; '{CommandLine.Dotnet}' '{CommandLine.Tool}' cc -c hello.c; echo $?");

        string[] lines = result.Lines;
        Assert.Equal("", result.Error);
        Assert.Equal(lines[0], lines[1].Split(' ')[1]); // (its parent is the shell)
        Assert.Equal(0UL, Mask("SigBlk:"));
        Assert.Equal(0UL, Mask("SigIgn:") & (1UL << 12)); // (SIGPIPE)
        Assert.Equal(["[]", "7"], lines[^2..]);

        ulong Mask(string name) => ulong.Parse(lines.Single(line => line.StartsWith(name, StringComparison.Ordinal))[name.Length..].Trim(), System.Globalization.NumberStyles.HexNumber);
    }

    [Fact]
    public void EndsWithoutAWordWhenNobodyReadsItsOutput()
    {
        // (more than a pipe holds)
        File.WriteAllText(At("long.c"), string.Concat(Enumerable.Repeat("int f(int a);\n", 100_000)));
        var result = _commandLine.Run("/bin/sh", [], "-c", $"'{Compiler()}' -E -P long.c | head -1");
        Assert.Equal((0, ""), (result.ExitCode, result.Error));
        Assert.Single(result.Lines);
    }

    [Fact]
    public void SaysThatThereIsNoCompiler()
    {
        var result = _commandLine.RilicaWith([("RILICA_CLANG", "no-such-clang")], "cc", "-c", "hello.c");
        Assert.Equal((1, "rilica cc: error: RILICA_CLANG names no-such-clang, which is no program\n"), (result.ExitCode, result.Error));

        string compiler = Compiler();
        result = _commandLine.Run("/bin/sh", [], "-c", $"sed 's|--rilica-clang=[^ ]*|--rilica-clang=/no/clang|' '{compiler}' > other && sh other -c hello.c");
        Assert.Equal((127, "rilica cc: error: cannot run /no/clang: No such file or directory\n"), (result.ExitCode, result.Error));
    }
}
