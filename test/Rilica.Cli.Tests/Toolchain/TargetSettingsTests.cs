using Rilica.Cli.Toolchain;
using Rilica.Compiler;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary><c>rilica.json</c>: what the build of a project of C cannot say of a program or of a library.</summary>
public sealed class TargetSettingsTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    /// <summary>The path of a file as the messages have it.</summary>
    private string At(string name) => Path.GetFullPath(_commandLine.At(name));

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), text);
    }

    /// <summary>The settings of an output in a directory where a link runs.</summary>
    private TargetSettings? Find(string output, string directory = "", string? given = null)
    {
        Directory.CreateDirectory(At(directory));
        return TargetSettings.Find(output, At(directory), given);
    }

    private string ErrorOf(string settings)
    {
        Write("rilica.json", settings);
        string message = Assert.Throws<ToolchainException>(() => Find("app")).Message;
        Assert.StartsWith(At("rilica.json") + ": ", message);
        return message[(At("rilica.json").Length + 2)..];
    }

    [Fact]
    public void AreThoseOfTheNearestFile()
    {
        Assert.Null(Find("app", "a/b")?.File);

        Write("rilica.json", """{ "targets": { "a/b/app": { "namespace": "Outer" } } }""");
        Assert.Equal(("Outer", At("rilica.json")), (Find("app", "a/b")!.Namespace, Find("app", "a/b")!.File));

        Write("a/rilica.json", """{ "targets": { "b/app": { "namespace": "Inner" } } }""");
        Assert.Equal("Inner", Find("app", "a/b")!.Namespace);
        Assert.Equal("Outer", Find("a/b/app")!.Namespace);
    }

    [Fact]
    public void AreThoseOfTheFileThatTheEnvironmentNames()
    {
        Write("rilica.json", "{ this is not read");
        Write("settings/of-the-build.json", """{ "targets": { "../a/app": { "namespace": "Named" } } }""");

        Assert.Equal("Named", Find("app", "a", At("settings/of-the-build.json"))!.Namespace);
        Assert.Equal("Named", Find("app", "a", "../settings/of-the-build.json")!.Namespace);
        Assert.Equal(
            $"RILICA_SETTINGS names {At("a/none.json")}, which is not there",
            Assert.Throws<ToolchainException>(() => Find("app", "a", "none.json")).Message);
    }

    [Theory]
    [InlineData("app", "src", true)]
    [InlineData("./app", "src", true)]
    [InlineData("../src/app", "test", true)]
    [InlineData("src/app", "", true)]
    [InlineData("app", "", false)] // (a file of the same name elsewhere)
    [InlineData("app", "test", false)]
    [InlineData("app", "src/src", false)]
    [InlineData("app.exe", "src", false)]
    public void AreOfOnePath(string output, string directory, bool isIt)
    {
        Write("rilica.json", """{ "defaults": { "namespace": "Others" }, "targets": { "src/app": { "namespace": "Its" } } }""");

        var settings = Find(output, directory)!;

        Assert.Equal((isIt, isIt ? "Its" : "Others"), (settings.IsTarget, settings.Namespace));
    }

    [Fact]
    public void AreOfOneFileAlsoByWayOfLinks()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Symbolic links need a privilege on Windows.");
        Write("real/rilica.json", """{ "targets": { "src/app": { "namespace": "Its" }, "linked/lib": { "namespace": "Library" } } }""");
        Directory.CreateDirectory(At("real/src"));
        Directory.CreateSymbolicLink(At("link"), At("real"));
        Directory.CreateSymbolicLink(At("real/linked"), "src");

        Assert.Equal("Its", Find("src/app", "real", At("link/rilica.json"))!.Namespace);
        Assert.Equal("Its", Find("app", "link/src")!.Namespace);
        Assert.Equal("Library", Find("lib", "real/src")!.Namespace);
    }

    [Fact]
    public void ReadsEveryItem()
    {
        Write("rilica.json",
            """
            {
              // what holds for all
              "defaults": { "lto": true, "debug": "portable", "namespace": "All" },
              "targets": {
                "lib/libfoo.so.1.2": {
                  "assemblyName": "Foo", "namespace": "Example.Foo", "exports": ["foo_init", "foo_run"], "lto": false, "debug": true, "copyTo": "dist/Foo.dll",
                  "headers": ["foo.h", "more/foo.h"], "headerFlags": ["-Iinc"], "untyped": ["foo_run"],
                },
                "lib/libbar.so": { "types": "bar.types.json" },
              },
            }
            """);

        var settings = Find("libfoo.so.1.2", "lib")!;

        Assert.Equal(("Foo", "Example.Foo", false, DebugInformation.Embedded), (settings.AssemblyName, settings.Namespace, settings.LinkTimeOptimization, settings.Debug));
        Assert.Equal(["foo_init", "foo_run"], settings.Exports);
        Assert.Equal(At("dist/Foo.dll"), settings.CopyTo);
        Assert.Equal(["foo.h", "more/foo.h"], settings.Headers);
        Assert.Equal((null, "-Iinc", "foo_run"), (settings.Types, Assert.Single(settings.HeaderFlags), Assert.Single(settings.Untyped)));
        Assert.Equal("bar.types.json", Find("lib/libbar.so")!.Types);

        var others = Find("conftest")!;
        Assert.Equal((null, "All", true, DebugInformation.Portable, null), (others.AssemblyName, others.Namespace, others.LinkTimeOptimization, others.Debug, others.CopyTo));
        Assert.Empty(others.Exports);
    }

    [Theory]
    [InlineData("true", DebugInformation.Embedded)]
    [InlineData("false", DebugInformation.None)]
    [InlineData("\"embedded\"", DebugInformation.Embedded)]
    [InlineData("\"portable\"", DebugInformation.Portable)]
    [InlineData("\"none\"", DebugInformation.None)]
    public void ReadsTheKindOfDebugInformation(string value, DebugInformation expected)
    {
        Write("rilica.json", $$"""{ "defaults": { "debug": {{value}} } }""");
        Assert.Equal(expected, Find("app")!.Debug);
    }

    [Theory]
    [InlineData("""{ "target": {} }""", "unknown item 'target'")]
    [InlineData("""{ "targets": { "src/app": { "copyto": "app.dll" } } }""", "targets: src/app: unknown item 'copyto'")]
    [InlineData("""{ "defaults": { "optimize": true } }""", "defaults: unknown item 'optimize'")]
    [InlineData("""{ "defaults": { "copyTo": "app.dll" } }""", "defaults: copyTo is of one target, and not of all")]
    [InlineData("""{ "defaults": { "headers": ["a.h"] } }""", "defaults: headers is of one target, and not of all")]
    [InlineData("""{ "defaults": { "untyped": ["f"] } }""", "defaults: untyped is of one target, and not of all")]
    [InlineData("""{ "targets": { "a": { "headers": "a.h" } } }""", "targets: a: headers has to be a list of the paths of headers")]
    [InlineData("""{ "targets": { "a": { "headers": ["a.h"], "headerFlags": "-DX" } } }""", "targets: a: headerFlags has to be a list of options for clang")]
    [InlineData("""{ "targets": { "a": { "headers": ["a\u0000.h"] } } }""", "targets: a: headers has to be without the character \\u0000")]
    [InlineData("""{ "targets": { "a": { "types": "\u0000" } } }""", "targets: a: types has to be without the character \\u0000")]
    [InlineData("""{ "targets": { "a\u0000": {} } }""", "targets: the path of a target has the character \\u0000")]
    [InlineData("""{ "targets": { "a": { "types": ["a.json"] } } }""", "targets: a: types has to be a string")]
    [InlineData("""{ "targets": { "a": { "headers": ["a.h"], "types": "a.json" } } }""", "targets: a: types names the types that are made of headers, and headers the headers: only one of them can be")]
    [InlineData("""{ "targets": { "a": { "headerFlags": ["-DX"], "types": "a.json" } } }""", "targets: a: headerFlags is for headers")]
    [InlineData("""{ "targets": { "a": { "untyped": ["f"] } } }""", "targets: a: untyped is for headers or types: without them, every function has the types of the program")]
    [InlineData("""{ "defaults": { "lto": "yes" } }""", "defaults: lto has to be true or false")]
    [InlineData("""{ "defaults": { "debug": "full" } }""", "defaults: debug has to be portable, embedded, none, true or false")]
    [InlineData("""{ "defaults": { "namespace": "a-b" } }""", "defaults: namespace has to be names of C# with dots between them, not 'a-b'")]
    [InlineData("""{ "targets": { "a": { "assemblyName": "lib/Foo" } } }""", "targets: a: assemblyName has to be a name, not 'lib/Foo'")]
    [InlineData("""{ "targets": { "a": { "assemblyName": 1 } } }""", "targets: a: assemblyName has to be a string")]
    [InlineData("""{ "targets": { "a": { "exports": "f" } } }""", "targets: a: exports has to be a list of the names of functions")]
    [InlineData("""{ "targets": { "a": { "exports": [] } } }""", "targets: a: exports has to be a list of the names of functions")]
    [InlineData("""{ "targets": { "a": { "exports": ["f", ""] } } }""", "targets: a: exports has to be a list of the names of functions")]
    [InlineData("""{ "targets": { "a": { "copyTo": "dist/" } } }""", "targets: a: copyTo has to be the path of a .dll, not 'dist/'")]
    [InlineData("""{ "targets": { "q": {}, "./q": {} } }""", "targets: q and ./q are the same file")]
    [InlineData("""{ "targets": { "a": { "copyTo": "x/a.dll" }, "b": { "copyTo": "./x/a.dll" } } }""", "targets: a and b have the same copyTo")]
    [InlineData("""{ "targets": { "a": { "copyTo": "" } } }""", "targets: a: copyTo has to be the path of a .dll, not ''")]
    [InlineData("""{ "targets": { "a": true } }""", "targets: a: has to be an object")]
    [InlineData("""{ "targets": { "app": {}, "./app": {} } }""", "targets: app and ./app are the same file")]
    [InlineData("""[]""", "has to be an object")]
    public void RefusesWhatItDoesNotKnow(string settings, string error) => Assert.Equal(error, ErrorOf(settings));

    [Fact]
    public void RefusesWhatIsNoJson()
    {
        Assert.StartsWith("'x' is an invalid start of a value.", ErrorOf("""{ "defaults": x }"""));
        Assert.Contains("lto", ErrorOf("""{ "defaults": { "lto": true, "lto": false } }"""));
    }

    // ---- links ----

    /// <summary>Runs a link in the directory as clang starts it, and returns how it ended.</summary>
    private CommandLine.Result Link(string line)
    {
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        return _commandLine.RilicaWith([("RILICA_SETTINGS", null)], ["ld.lld", $"--sysroot={MuslSysroot.Path}", .. line.Split(' ')]);
    }

    private void Links(string line) => Assert.Equal(new(0, "", ""), Link(line));

    private void LinksLibrary(string output, string more = "") => Links($"-shared -o {output} {more}crti.o f.o -lc");

    private string ErrorOfLink(string line)
    {
        var result = Link(line);
        Assert.Equal((1, ""), (result.ExitCode, result.Output));
        return result.Error.TrimEnd();
    }

    [Fact]
    public void GiveALibraryItsNameAndItsFunctions()
    {
        _commandLine.Compile("f.o", "int f(void) { return 1; } int g(void) { return 2; } int h(void) { return 3; }", "-g");
        Write("rilica.json",
            """
            {
              "defaults": { "namespace": "Example" },
              "targets": { "lib/libfoo.so.1.2": { "assemblyName": "Foo", "exports": ["f", "h"], "debug": "portable", "copyTo": "dist/net/Foo.dll" } }
            }
            """);
        Directory.CreateDirectory(At("lib"));

        LinksLibrary("lib/libfoo.so.1.2");

        Assert.Equal(["Foo.dll", "Foo.pdb", "libfoo.so.1.2"], NamesIn("lib"));
        Assert.Equal(["Foo.dll", "Foo.pdb"], NamesIn("dist/net"));
        Assert.Equal(File.ReadAllBytes(At("lib/libfoo.so.1.2")), File.ReadAllBytes(At("dist/net/Foo.dll")));
        Assert.Equal(["f", "h"], _commandLine.ExportsOf("dist/net/Foo.dll", "Example"));

        // The same name in another directory is another library, and has what holds for all
        LinksLibrary("libfoo.so.1.2");
        Assert.Equal(["f", "g", "h"], _commandLine.ExportsOf("libfoo.dll", "Example"));

        // What the command line says comes first. A copy that is there is replaced
        LinksLibrary("lib/libfoo.so.1.2", "--rilica-namespace=Other --rilica-export=g --rilica-debug=none ");
        Assert.Equal(["g"], _commandLine.ExportsOf("dist/net/Foo.dll", "Other"));
        Assert.Equal(["Foo.dll", "libfoo.so.1.2"], NamesIn("lib"));
    }

    private string[] NamesIn(string directory) => [.. Directory.GetFiles(At(directory)).Select(static path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    [Fact]
    public void CopyAProgramThatStarts()
    {
        _commandLine.Compile("hello.o", """
            #include <stdio.h>
            int main(int argc, char **argv) { return printf("hello %d\n", argc) < 0; }
            """);
        Write("rilica.json", """{ "targets": { "hello": { "copyTo": "dist/greeting.dll" } } }""");

        Links("-o conftest crt1.o crti.o hello.o -lc crtn.o");
        Assert.False(Directory.Exists(At("dist")));

        Links("-o hello crt1.o crti.o hello.o -lc crtn.o");
        Assert.Equal(["greeting.dll", "greeting.runtimeconfig.json"], NamesIn("dist"));
        Assert.Equal("hello 2\n", _commandLine.Run(CommandLine.Dotnet, [], At("dist/greeting.dll"), "a").Succeeded().Output);

        // A link that fails leaves the copy of the last one that did not
        Assert.Contains("nothing starts the program", ErrorOfLink("-o hello hello.o -lc"));
        Assert.Equal(["greeting.dll", "greeting.runtimeconfig.json"], NamesIn("dist"));
    }

    [Fact]
    public void CopyOnlyWhatIsNotThereYet()
    {
        _commandLine.Compile("hello.o", "#include <stdio.h>\nint main(void) { return puts(\"hello\") < 0; }", "-g");
        Write("rilica.json", """
            {
              "defaults": { "debug": "portable" },
              "targets": { "hello": { "copyTo": "greeting.dll" }, "build/app": { "copyTo": "alias/app.dll" } }
            }
            """);

        // (under another name beside it, with the same file of symbols)
        Links("-o hello crt1.o crti.o hello.o -lc crtn.o");
        Assert.Equal("hello\n", _commandLine.Run(CommandLine.Dotnet, [], At("greeting.dll")).Succeeded().Output);
        Assert.Equal(
            ["greeting.dll", "greeting.runtimeconfig.json", "hello", "hello.c", "hello.dll", "hello.o", "hello.pdb", "hello.runtimeconfig.json", "rilica.json"],
            NamesIn("."));

        Assert.SkipWhen(OperatingSystem.IsWindows(), "An ordinary user makes no symbolic links there.");
        Directory.CreateDirectory(At("build"));
        Directory.CreateSymbolicLink(At("alias"), "build");
        Links("-o build/app crt1.o crti.o hello.o -lc crtn.o");
        Assert.Equal(["app", "app.dll", "app.pdb", "app.runtimeconfig.json"], NamesIn("build"));
    }

    [Fact]
    public void RefuseWhatCannotBeOfTheOutput()
    {
        _commandLine.Compile("f.o", "int f(void) { return 1; }");
        Write("rilica.json", """
            {
              "targets": {
                "app": { "exports": ["f"], "headers": ["f.h"] },
                "liba.so": { "copyTo": "dist/A.dll" },
                "libb.so": { "copyTo": "libb.dll" },
                "libc.so": { "copyTo": "dir.dll", "assemblyName": "dir" },
                "libd.so": { "copyTo": "in/object.dll", "assemblyName": "object" },
              }
            }
            """);
        Directory.CreateDirectory(At("dir.dll"));

        Assert.Equal(
            $"rilica ld.lld: error: {At("rilica.json")}: exports and headers are for libraries, and app is linked as a program (without -shared)",
            ErrorOfLink("-o app crt1.o crti.o f.o -lc crtn.o"));
        Assert.Equal(
            $"rilica ld.lld: error: cannot copy the assembly to {At("dist/A.dll")}: its name is liba, so the file has to be liba.dll, or assemblyName has to be set",
            ErrorOfLink("-shared -o liba.so crti.o f.o -lc"));
        Assert.Contains($"cannot copy the assembly to {At("dir.dll")}: Is a directory", ErrorOfLink("-shared -o libc.so crti.o f.o -lc"));

        Directory.CreateDirectory(At("in"));
        File.Copy(At("f.o"), At("in/object.dll"));
        Assert.Contains(
            $"cannot copy the assembly to {At("in/object.dll")}: in/object.dll is an input, and the copy would take its place",
            ErrorOfLink("-shared -o libd.so crti.o in/object.dll -lc"));

        // (the link writes that one anyway)
        LinksLibrary("libb.so");
        Assert.Equal(["f"], _commandLine.ExportsOf("libb.dll"));
    }
}
