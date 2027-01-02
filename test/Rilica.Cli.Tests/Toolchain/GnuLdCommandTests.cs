using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary><c>rilica ld.lld</c>: programs that clang links for Linux.</summary>
public sealed class GnuLdCommandTests : IDisposable
{
    private const string Hello =
        """
        #include <stdio.h>
        int main(int argc, char **argv)
        {
            for (int i = 1; i < argc; i++) printf("[%s]", argv[i]);
            puts("hello");
            return argc - 1;
        }
        """;

    /// <summary>What clang has before the inputs, for a program that is not linked in another way.</summary>
    private const string Begin =
        "--sysroot=<sysroot> -EL -z relro --hash-style=gnu --build-id --eh-frame-hdr -m aarch64linux -pie -dynamic-linker /lib/ld-musl-aarch64.so.1";

    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    /// <summary>The path of a file as the lines have it, and so the messages, on every system.</summary>
    private string At(string name) => $"{_commandLine.Directory}/{name}";

    private (int ExitCode, string Output, string Error) Link(string line) => _commandLine.Link(line);

    private void Links(string line) => _commandLine.Links(line);

    private string ErrorOf(string line) => _commandLine.ErrorOfLink(line);

    private CommandLine.Result Run(string assembly, params string[] arguments) => _commandLine.Run(CommandLine.Dotnet, [], [At(assembly), .. arguments]);

    /// <summary>The lines of clang 18 for the ways to link a program.</summary>
    [Theory]
    [InlineData(
        Begin + " -o <dir>/app Scrt1.o crti.o crtbeginS.o -L<sysroot>/lib -plugin-opt=mcpu=generic <dir>/hello.o " +
        "-lgcc --as-needed -lgcc_s --no-as-needed -lc -lgcc --as-needed -lgcc_s --no-as-needed crtendS.o crtn.o")]
    [InlineData(
        "--sysroot=<sysroot> -EL -z relro --hash-style=gnu --build-id --eh-frame-hdr -m aarch64linux -static -o <dir>/app <sysroot>/lib/crt1.o crti.o crtbeginT.o " +
        "-L<sysroot>/lib -plugin-opt=mcpu=generic <dir>/hello.o --start-group -lgcc -lgcc_eh -lc --end-group crtend.o crtn.o")]
    [InlineData(
        "--sysroot=<sysroot> -EL -z relro --hash-style=gnu --build-id --eh-frame-hdr -m aarch64linux -static -pie --no-dynamic-linker -z text -o <dir>/app rcrt1.o crti.o crtbeginS.o " +
        "-L<sysroot>/lib -plugin-opt=mcpu=generic <dir>/hello.o --start-group -lgcc -lgcc_eh -lc --end-group crtendS.o crtn.o")]
    [InlineData(
        "--sysroot=<sysroot> -EL -z relro --hash-style=gnu --build-id --eh-frame-hdr -m aarch64linux -export-dynamic -pie -dynamic-linker /lib/ld-musl-aarch64.so.1 " +
        "-o <dir>/app Scrt1.o crti.o crtbeginS.o -L<sysroot>/lib -plugin-opt=mcpu=generic -plugin-opt=O2 <dir>/hello.o -E -ldl -lm " +
        "-lgcc --as-needed -lgcc_s --no-as-needed -lpthread -lc -lgcc --as-needed -lgcc_s --no-as-needed crtendS.o crtn.o")]
    public void LinksTheLinesOfClang(string line)
    {
        _commandLine.Compile("hello.o", Hello);
        Links(line);

        Assert.Equal(["app", "app.dll", "app.runtimeconfig.json", "hello.c", "hello.o"], _commandLine.Files);
        var result = Run("app.dll", "a b");
        Assert.Equal((1, "[a b]hello\n", ""), (result.ExitCode, result.Output, result.Error));
    }

    [Fact]
    public void LinksAWholeArchiveAndMachineCode()
    {
        _commandLine.Compile("main.o", "#include <stdio.h>\nint order = 1; int add(int a, int b); int main(void) { printf(\"%d %d\\n\", order, add(40, 2)); }");
        _commandLine.Archive("libfoo.a", _commandLine.Compile("before.o", "extern int order; __attribute__((constructor)) static void before(void) { order = 2; }"));
        File.WriteAllText(At("add.S"), ".globl add\n.type add, %function\nadd: add w0, w0, w1\n ret\n");
        _commandLine.Run(Clang.Path!, [], $"--target={Clang.TripleAArch64}", "-c", "add.S", "-o", "add.o").Succeeded();

        string line = $"--sysroot=<sysroot> -s {Begin["--sysroot=<sysroot> ".Length..]} -o <dir>/app Scrt1.o crti.o crtbeginS.o -L<dir> -L<sysroot>/lib <dir>/main.o <dir>/add.o " +
            "{0} -rpath /opt/x/lib --gc-sections -lgcc -lc crtendS.o crtn.o";
        Links(string.Format(line, "-lfoo"));
        Assert.Equal("1 42\n", Run("app.dll").Succeeded().Output);
        Links(string.Format(line, "--whole-archive -lfoo --no-whole-archive"));
        Assert.Equal("2 42\n", Run("app.dll").Succeeded().Output);
    }

    [Fact]
    public void JoinsObjectsIntoOneWhoseObjectsAreAllLinked()
    {
        _commandLine.Compile("main.o", "#include <stdio.h>\nint order = 1; int add(int a, int b); int main(void) { printf(\"%d %d\\n\", order, add(40, 2)); }");
        _commandLine.Compile("before.o", "extern int order; __attribute__((constructor)) static void before(void) { order = 2; }");
        File.WriteAllText(At("add.S"), ".globl add\n.type add, %function\nadd: add w0, w0, w1\n ret\n");
        _commandLine.Run(Clang.Path!, [], $"--target={Clang.TripleAArch64}", "-c", "add.S", "-o", "add.o").Succeeded();
        _commandLine.Archive("libadd.a", "add.o");

        // (one of one, and an archive)
        Links("--sysroot=<sysroot> -EL -m aarch64linux -r -o <dir>/first.o <dir>/before.o");
        Links("--sysroot=<sysroot> -EL -m aarch64linux -r -o <dir>/joined.o <dir>/first.o --whole-archive <dir>/libadd.a --no-whole-archive");
        Links(Begin + " -o <dir>/app Scrt1.o <dir>/main.o <dir>/joined.o -lc");
        Assert.Equal("2 42\n", Run("app.dll").Succeeded().Output);
        Links(Begin + " --rilica-lto -o <dir>/app Scrt1.o <dir>/main.o <dir>/joined.o -lc");
        Assert.Equal("2 42\n", Run("app.dll").Succeeded().Output);

        Assert.Equal(["app", "app.dll", "app.runtimeconfig.json"], _commandLine.Files.Where(static file => file.StartsWith("app", StringComparison.Ordinal)));
    }

    [Fact]
    public void SaysWhatCannotBeJoined()
    {
        _commandLine.Compile("f.o", "int f(void) { return 1; }");
        _commandLine.Archive("libf.a", "f.o");
        const string join = "--sysroot=<sysroot> -m aarch64linux -r -o <dir>/joined.o <dir>/f.o";
        Assert.Equal("-r and -shared may not be used together", ErrorOf(join + " -shared"));
        Assert.Equal(
            $"-r takes all objects of an archive or none: give {At("libf.a")} to the link of the program, or put it between --whole-archive and --no-whole-archive",
            ErrorOf(join + " <dir>/libf.a"));

        // An archive's objects are linked where they are needed, each by itself
        Links(join);
        _commandLine.Archive("libjoined.a", "joined.o");
        Assert.Equal(
            $"{At("libjoined.a")}(joined.o) is an object that `rilica ld.lld -r` made of others, which cannot be in an archive: give it to the link by itself, or put the objects it was made of into the archive",
            ErrorOf(Begin + " -o <dir>/app Scrt1.o <dir>/libjoined.a -lc"));
    }

    /// <summary>Meson makes a program of this name and starts it.</summary>
    [Fact]
    public void AProgramWhoseNameEndsWithExeIsStartedByItsName()
    {
        _commandLine.Compile("hello.o", Hello);
        Links(Begin + " -o <dir>/hello.exe Scrt1.o <dir>/hello.o -lc");

        Assert.Equal(["hello.c", "hello.exe", "hello.exe.dll", "hello.exe.runtimeconfig.json", "hello.o"], _commandLine.Files);
        Assert.Equal("hello\n", Run("hello.exe.dll").Succeeded().Output);

        // (it is a script for sh, which Windows does not start)
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal("hello\n", _commandLine.Run(At("hello.exe"), []).Succeeded().Output);
        }
    }

    [Fact]
    public void MakesTheAssemblyThatCompileMakes()
    {
        _commandLine.Compile("hello.o", Hello);
        Links(Begin + " -o <dir>/app Scrt1.o <dir>/hello.o -lc");
        Directory.CreateDirectory(At("other"));
        string library = Path.Combine(MuslSysroot.Path!, "lib");
        _commandLine.Rilica("compile", Path.Combine(library, "crt1.o"), At("hello.o"), Path.Combine(library, "libc.a"), "--executable", "-o", "other/app.dll").Succeeded();

        Assert.Equal(File.ReadAllBytes(At("other/app.dll")), File.ReadAllBytes(At("app.dll")));
        Assert.Equal(File.ReadAllBytes(At("other/app.runtimeconfig.json")), File.ReadAllBytes(At("app.runtimeconfig.json")));
    }

    [Fact]
    public void SaysWhatTheCommandLineLacks()
    {
        _commandLine.Compile("hello.o", Hello);
        const string nothing = "nothing starts the program: the command line has no crt1.o (-nostartfiles or -nostdlib)";
        Assert.Equal(nothing, ErrorOf(Begin + " -o <dir>/app -L<sysroot>/lib <dir>/hello.o"));
        Assert.Equal(nothing, ErrorOf(Begin + " -o <dir>/app -L<sysroot>/lib <dir>/hello.o -lgcc --as-needed -lgcc_s --no-as-needed -lc"));

        // (as clang 18 has it where a GCC for AArch64 is installed)
        _commandLine.Compile("Scrt1.o", "void _start(void) {}");
        string another = $"\nnote: {At("Scrt1.o")} is not of the sysroot: if clang has it from an installed GCC, --gcc-toolchain=\"$(rilica sysroot)\" prevents that";
        Assert.Equal(nothing + another, ErrorOf(Begin + " -o <dir>/app <dir>/Scrt1.o <dir>/hello.o -lc"));

        const string note = "\nnote: the command line has no -lc (-nodefaultlibs or -nolibc)";
        string error = ErrorOf(Begin + " -o <dir>/app Scrt1.o crti.o crtbeginS.o -L<sysroot>/lib <dir>/hello.o crtendS.o crtn.o");
        Assert.StartsWith("undefined symbols:\n  ", error);
        Assert.Contains($"\n  printf (referenced by {At("hello.o")})", error);
        Assert.EndsWith(note, error);
        Assert.EndsWith(note, ErrorOf(Begin + " -o <dir>/app Scrt1.o crti.o crtbeginS.o -L<sysroot>/lib <dir>/hello.o -lgcc --as-needed -lgcc_s --no-as-needed crtendS.o crtn.o"));

        // With the C library, the note would send one the wrong way
        _commandLine.Compile("more.o", "extern int f(void), v; int main(void) { return f(); }");
        Assert.Equal($"undefined symbols:\n  f (referenced by {At("more.o")})", ErrorOf("--sysroot=<sysroot> -o <dir>/app crt1.o <dir>/more.o -lc"));
        _commandLine.Compile("data.o", "extern int v; int main(void) { return v; }");
        Assert.StartsWith("undefined data symbols:\n  v", ErrorOf("--sysroot=<sysroot> -o <dir>/app crt1.o <dir>/data.o -lc"));

        Assert.Equal("no input files", ErrorOf("--sysroot=<sysroot> -o <dir>/app"));
        Assert.StartsWith("--rilica-assembly-name is for -shared", ErrorOf("--sysroot=<sysroot> --rilica-assembly-name=x -o <dir>/app crt1.o <dir>/hello.o -lc"));
        Assert.StartsWith("--rilica-export and --rilica-export-file are for -shared", ErrorOf("--sysroot=<sysroot> --rilica-export=main -o <dir>/app crt1.o <dir>/hello.o -lc"));
        Assert.DoesNotContain(_commandLine.Files, static file => file.StartsWith("app", StringComparison.Ordinal));
    }

    [Fact]
    public void StartsAProgramByAStartOfItsOwn()
    {
        Directory.CreateDirectory(At("own"));
        _commandLine.Compile("own/crt1.o",
            """
            #include <stdio.h>
            int __libc_start_main(int (*)(int, char **, char **), int, char **, void (*)(void), void (*)(void), void (*)(void));
            static int mine(int argc, char **argv, char **envp) { puts("mine"); return argc; }
            static void nothing(void) {}
            void _start_c(long *arguments) { __libc_start_main(mine, arguments[0], (char **)(arguments + 1), nothing, nothing, 0); }
            """);
        Links("--sysroot=<sysroot> -o <dir>/app <dir>/own/crt1.o -lc");
        var result = Run("app.dll", "x");
        Assert.Equal((2, "mine\n"), (result.ExitCode, result.Output));

        // (and by one that an archive has)
        File.Copy(At("own/crt1.o"), At("start.o"));
        _commandLine.Archive("libstart.a", "start.o");
        Links("--sysroot=<sysroot> -o <dir>/app <dir>/libstart.a -lc");
        Assert.Equal("mine\n", Run("app.dll").Output);
    }

    [Fact]
    public void ReadsAResponseFileAndItsOwnOptions()
    {
        _commandLine.Compile("hello.o", Hello, "-g");
        File.WriteAllText(At("arguments"), $"--rilica-debug --rilica-lto --rilica-namespace=My.App\n\"{At("hello.o").Replace(@"\", @"\\")}\" -lc");
        Links("--sysroot=<sysroot> -o <dir>/my-app crt1.o @<dir>/arguments");

        Assert.Equal("hello\n", Run("my-app.dll").Succeeded().Output);
        using var image = new PEReader(File.OpenRead(At("my-app.dll")));
        Assert.Contains(image.ReadDebugDirectory(), static entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb);
        Assert.Contains("My.App.MyApp", TypesOf(image.GetMetadataReader()));
        Assert.Equal(["my-app", "my-app.dll", "my-app.runtimeconfig.json"], _commandLine.Files.Where(static file => file.StartsWith("my-app", StringComparison.Ordinal)));
    }

    private static IEnumerable<string> TypesOf(MetadataReader metadata) =>
        metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Select(type => $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}");

    [Fact]
    public void WritesTheAssemblyAloneWhereItIsAskedFor()
    {
        _commandLine.Compile("hello.o", Hello);
        Links("--sysroot=<sysroot> -o <dir>/my-app.dll crt1.o <dir>/hello.o -lc");

        Assert.Equal(["hello.c", "hello.o", "my-app.dll", "my-app.runtimeconfig.json"], _commandLine.Files);
        using var image = new PEReader(File.OpenRead(At("my-app.dll")));
        Assert.Contains(".MyApp", TypesOf(image.GetMetadataReader()));
    }

    /// <summary>Links as Cargo does, by way of rustc.</summary>
    /// <param name="name">The name that Cargo has for the program.</param>
    private void LinksForCargo(string name, string output, string inputs = "hello.o")
    {
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        Directory.CreateDirectory(Path.GetDirectoryName(At(output))!);
        _commandLine.RilicaWith([("CARGO_BIN_NAME", name)], ["ld.lld", $"--sysroot={MuslSysroot.Path}", "-o", output, "crt1.o", .. inputs.Split(' '), "-lc"]).Succeeded();
    }

    private string[] FilesIn(string directory) => [.. Directory.GetFiles(At(directory)).Select(static path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    /// <summary>
    /// The name of the file that Cargo asks for changes with the crate's version and the flags. An application of .NET is built with the name of an
    /// assembly, and finds it by that name.
    /// </summary>
    [Fact]
    public void NamesAProgramOfCargoAfterTheProgram()
    {
        _commandLine.Compile("hello.o", Hello);
        LinksForCargo("", "release/deps/my_tool-0123456789abcdef"); // (as a link that does not know Cargo has left it)
        LinksForCargo("my-tool", "release/deps/my_tool-0123456789abcdef");
        Assert.Equal(["MyTool.dll", "MyTool.runtimeconfig.json"], FilesIn("release"));
        Assert.Equal(["my_tool-0123456789abcdef", "my_tool-0123456789abcdef.dll", "my_tool-0123456789abcdef.runtimeconfig.json"], FilesIn("release/deps"));
        Assert.All(["release/MyTool.dll", "release/deps/my_tool-0123456789abcdef.dll"], file => Assert.Equal("hello\n", Run(file).Succeeded().Output));
        using (var image = new PEReader(File.OpenRead(At("release/MyTool.dll"))))
        {
            var metadata = image.GetMetadataReader();
            Assert.Equal("MyTool", metadata.GetString(metadata.GetAssemblyDefinition().Name));
            Assert.Contains(".MyTool", TypesOf(metadata));
        }

        // (an example stays where it is linked, and is no program of the same name)
        LinksForCargo("my-tool", "release/examples/my_tool-0123456789abcdef");
        Assert.Equal(["MyTool.dll", "MyTool.runtimeconfig.json"], FilesIn("release/examples").Where(static file => file.StartsWith('M')));

        // The next version has the name, and the earlier file starts what it was linked with
        _commandLine.Compile("hello.o", Hello.Replace("hello", "next"));
        LinksForCargo("my-tool", "release/deps/my_tool-fedcba9876543210");
        Assert.Equal("next\n", Run("release/MyTool.dll").Succeeded().Output);
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no sh.");
        foreach (var (hash, output) in (ReadOnlySpan<(string, string)>)[("fedcba9876543210", "next\n"), ("0123456789abcdef", "hello\n")])
        {
            File.Copy(At($"release/deps/my_tool-{hash}"), At("release/my-tool"), overwrite: true);
            Assert.Equal(output, _commandLine.Run(At("release/my-tool"), []).Succeeded().Output);
        }
    }

    /// <summary>As of Rust 1.100 Cargo has a directory with the hash in its name for each that it links, and the file is named after the program alone.</summary>
    [Fact]
    public void NamesAProgramOfCargoThatHasADirectoryOfItsOwn()
    {
        const string first = "release/build/my-pack/0123456789abcdef/out", example = "release/build/my-pack/0011223344556677/out", system = "release/build/my-pack/00000000ffffffff/out";
        _commandLine.Compile("hello.o", Hello);
        LinksForCargo("my-tool", $"{first}/my_tool");
        Assert.Equal(["MyTool.dll", "MyTool.runtimeconfig.json"], FilesIn("release"));
        Assert.Equal(["my_tool", "my_tool.dll", "my_tool.runtimeconfig.json"], FilesIn(first));
        using (var image = new PEReader(File.OpenRead(At("release/MyTool.dll"))))
        {
            var metadata = image.GetMetadataReader();
            Assert.Equal("MyTool", metadata.GetString(metadata.GetAssemblyDefinition().Name));
        }

        // (an example may have the name of a program)
        Directory.CreateDirectory(At($"{example}/../fingerprint"));
        File.WriteAllText(At($"{example}/../fingerprint/output-example-my-tool"), "");
        _commandLine.Compile("hello.o", Hello.Replace("hello", "example"));
        LinksForCargo("my-tool", $"{example}/my_tool");
        Assert.Equal(["MyTool.dll", "MyTool.runtimeconfig.json"], FilesIn("release/examples"));
        Assert.Equal("hello\n", Run("release/MyTool.dll").Succeeded().Output);

        // .NET would load its own assembly for one of this name
        _commandLine.Compile("hello.o", Hello.Replace("hello", "system"));
        LinksForCargo("system", $"{system}/system");
        Assert.Equal("system\n", Run("release/system-00000000ffffffff.dll").Succeeded().Output);

        // The next version has the name, and the earlier file starts what it was linked with
        _commandLine.Compile("hello.o", Hello.Replace("hello", "next"));
        LinksForCargo("my-tool", "release/build/my-pack/fedcba9876543210/out/my_tool");
        Assert.Equal("next\n", Run("release/MyTool.dll").Succeeded().Output);
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no sh.");
        foreach (var (link, from, output) in (ReadOnlySpan<(string, string, string)>)[
            ("release/my-tool", "release/build/my-pack/fedcba9876543210/out/my_tool", "next\n"), ("release/my-tool", $"{first}/my_tool", "hello\n"),
            ("release/examples/my-tool", $"{example}/my_tool", "example\n"), ("release/system", $"{system}/system", "system\n")])
        {
            File.Copy(At(from), At(link), overwrite: true);
            Assert.Equal(output, _commandLine.Run(At(link), []).Succeeded().Output);
        }
    }

    /// <summary>Its own names are those by which the tests of other programs are known.</summary>
    [Fact]
    public void NamesAProgramOfCargoThatIsCalledTest()
    {
        _commandLine.Compile("hello.o", Hello);
        _commandLine.Compile("own.o", "void _RNvCs7C833VON1nb_4test4main(void) { }");
        LinksForCargo("test", "release/deps/test-0123456789abcdef", "hello.o own.o");
        Assert.Equal(["Test.dll", "Test.runtimeconfig.json"], FilesIn("release"));
    }

    /// <summary>Cargo sets the variable for the tests of a program too, which would take its place.</summary>
    [Theory]
    [InlineData("my-tool", "deps/my_tool-0123456789abcdef", "hello.o libtest-0123456789abcdef.rlib")]
    [InlineData("my-tool", "deps/my_tool-0123456789abcdef", "hello.o new.o")] // (with lto = "fat", rustc has put the library into its one object)
    [InlineData("my-tool", "deps/my_tool-0123456789abcdef", "hello.o old.o")]
    [InlineData("my-tool", "deps/other-0123456789abcdef", "hello.o")]
    [InlineData("my-tool", "deps/my_tool", "hello.o")]
    [InlineData("", "deps/my_tool-0123456789abcdef", "hello.o")]
    [InlineData("my-tool", "build/my-pack/0123456789abcdef/out/my_tool-0123456789abcdef", "hello.o")] // (only tests have such a name there)
    [InlineData("my-tool", "build/my-pack/0123456789abcdef/out/my_tool", "hello.o new.o")]
    [InlineData("", "build/my-pack/0123456789abcdef/out/my_tool", "hello.o")]
    [InlineData("system", "deps/system-0123456789abcdef", "hello.o")] // (.NET would load its own)
    public void LeavesOtherNamesOfABuildByCargoAlone(string program, string output, string inputs)
    {
        _commandLine.Compile("hello.o", Hello);
        _commandLine.Archive("libtest-0123456789abcdef.rlib", _commandLine.Compile("other.o", "int other;"));
        _commandLine.Compile("new.o", "void _RINvCs7C833VON1nb_4test15test_main_innerNCNvB2_16test_main_static0EB2_(void) { }");
        _commandLine.Compile("old.o", "void _ZN4test7console17run_tests_console17h0123456789abcdefE(void) { }");
        LinksForCargo(program, output, inputs);
        Assert.DoesNotContain(FilesIn("."), static file => file.EndsWith(".dll", StringComparison.Ordinal));
        Assert.Equal("hello\n", Run($"{output}.dll").Succeeded().Output);
        using var image = new PEReader(File.OpenRead(At($"{output}.dll")));
        var metadata = image.GetMetadataReader();
        Assert.Equal(Path.GetFileName(output), metadata.GetString(metadata.GetAssemblyDefinition().Name));
    }

    /// <summary>Writes an assembly with nothing in it.</summary>
    private void Assembly(string file, string name)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        assembly.DefineDynamicModule(name);
        assembly.Save(At(file));
    }

    [Fact]
    public void ReplacesOnlyWhatALinkOfThisProgramHasMade()
    {
        _commandLine.Compile("hello.o", Hello);
        const string link = "--sysroot=<sysroot> -o <dir>/app crt1.o <dir>/hello.o -lc";
        string refused = $"{At("app.dll")} already exists and was not made by this link: remove it, or give the output another name";

        File.WriteAllText(At("app.dll"), "something else");
        Assert.Equal(refused, ErrorOf(link));
        Assert.Equal("something else", File.ReadAllText(At("app.dll")));
        Assembly("app.dll", "Other");
        Assert.Equal(refused, ErrorOf(link));

        // (one of that name may still be another's, and so may the files beside it)
        Assembly("app.dll", "app");
        File.WriteAllText(At("app.pdb"), "its symbols");
        Assert.Equal(refused, ErrorOf(link));
        Links(link.Replace("/app ", "/app.dll "));
        Assert.Equal("its symbols", File.ReadAllText(At("app.pdb")));

        File.Delete(At("app.pdb"));
        File.WriteAllText(At("app"), "an old program");
        Links(link);
        Assert.Equal("hello\n", Run("app.dll").Succeeded().Output);
        Links(link);

        // Nothing is left of the last link when one fails
        _commandLine.Compile("hello.o", "int f(void); int main(void) { return f(); }");
        ErrorOf(link);
        Assert.Equal(["hello.c", "hello.o"], _commandLine.Files);
    }

    [Fact]
    public void RefusesAnOutputThatCannotBeWrittenOrIsAnInput()
    {
        _commandLine.Compile("hello.o", Hello);
        Directory.CreateDirectory(At("directory"));

        Assert.Equal($"cannot open output file {At("directory")}: Is a directory", ErrorOf("--sysroot=<sysroot> -o <dir>/directory crt1.o <dir>/hello.o -lc"));
        Assert.EndsWith(": No such file or directory", ErrorOf("--sysroot=<sysroot> -o <dir>/none/app crt1.o <dir>/hello.o -lc"));
        Assert.Contains(" is an input, and the output would take its place", ErrorOf("--sysroot=<sysroot> -o <dir>/hello.o crt1.o <dir>/hello.o -lc"));
        Assert.True(File.Exists(At("hello.o")));
    }

    [Fact]
    public void LinksToADeviceToTellWhetherItCan()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no /dev/null.");
        _commandLine.Compile("hello.o", Hello);
        Links("--sysroot=<sysroot> -o /dev/null crt1.o <dir>/hello.o -lc");
        Assert.StartsWith("undefined symbols:", ErrorOf("--sysroot=<sysroot> -o /dev/null crt1.o <dir>/hello.o"));
        Assert.False(File.Exists("/dev/null.dll"));
    }

    [Fact]
    public void SaysWhatItIsAsBuildsLookForIt()
    {
        _commandLine.Compile("hello.o", Hello);
        var (exitCode, version, error) = Link("--version");
        Assert.Equal((0, ""), (exitCode, error));
        Assert.Matches(@"^Rilica \S+ \(LLD 23\.\d+\.\d+ compatible\) \(compatible with GNU linkers\)\r?\n$", version);

        Assert.Equal((0, version, ""), Link("-v"));
        Assert.Equal((0, version, ""), Link("--version --sysroot=<sysroot> -o <dir>/app crt1.o <dir>/hello.o -lc"));
        Assert.False(File.Exists(At("app")));
        Assert.Equal((0, version, ""), Link("-v --sysroot=<sysroot> -o <dir>/app crt1.o <dir>/hello.o -lc"));
        Assert.True(File.Exists(At("app")));

        // (libtool looks for this)
        Assert.Matches(@"(?m)^.*: supported targets:.* elf", Link("--help").Output);
    }

    [Fact]
    public void LinksForClang()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no sh.");
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        File.WriteAllText(At("hello.c"), Hello);
        _commandLine.Script("ld.lld", $"exec '{CommandLine.Dotnet}' '{CommandLine.Tool}' ld.lld \"$@\"");
        CommandLine.Result Compile((string, string?)[] environment, params string[] arguments) => _commandLine.Run(
            Clang.Path!, environment, [$"--target={Clang.TripleAArch64}", $"--sysroot={MuslSysroot.Path}", $"--gcc-toolchain={MuslSysroot.Path}", "-flto=full", $"--ld-path={At("ld.lld")}", .. arguments]);

        var result = Compile([("RILICA_VERBOSE", "1")], "-O2", "hello.c", "-o", "hello").Succeeded();
        Assert.Contains("rilica ld.lld: These arguments have no effect on an assembly: -EL ", result.Error); // (and `-z relro` on some systems)
        Assert.Contains($"rilica ld.lld: This does the same as: rilica compile {MuslSysroot.Path}/lib/crt1.o ", result.Error);

        result = _commandLine.Run(At("hello"), [], "a b", "c");
        Assert.Equal((2, "[a b][c]hello\n", ""), (result.ExitCode, result.Output, result.Error));

        result = Compile([], "-nostartfiles", "hello.c", "-o", "other");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("rilica ld.lld: error: nothing starts the program", result.Error);
        Assert.Equal(["hello", "hello.c", "hello.dll", "hello.runtimeconfig.json", "ld.lld"], _commandLine.Files);
    }
}
