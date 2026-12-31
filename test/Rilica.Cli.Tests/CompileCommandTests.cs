using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

/// <summary>The <c>compile</c> command as its command line is given.</summary>
public sealed class CompileCommandTests : IDisposable
{
    private const string Source =
        """
        extern long imported(long);
        static inline long doubled(long value) {
            return imported(value) * 2;
        }
        long twice(long value) {
            return doubled(value) + 1;
        }
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-compile-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string At(string name) => Path.Combine(_directory, name);

    /// <summary>Runs the tool with a command line.</summary>
    private static int Rilica(params string[] arguments) => (int)typeof(CompileCommand).Assembly.EntryPoint!.Invoke(null, [arguments])!;

    /// <summary>Compiles the program, which was compiled with its lines (clang -g), and returns the tool's exit code.</summary>
    private int Compile(string output, params string[] options)
    {
        string input = At("input.bc");
        File.WriteAllBytes(input, Clang.CompileToBitcode(Source, "-g"));
        return Rilica(["compile", input, "-o", At(output), "--export-all", .. options]);
    }

    private static DebugDirectoryEntryType[] DebugEntriesOf(string assembly)
    {
        using var image = new PEReader(File.OpenRead(assembly));
        return [.. image.ReadDebugDirectory().Select(entry => entry.Type)];
    }

    [Fact]
    public void WritesNoLinesUnlessItIsAskedTo()
    {
        Assert.Equal(0, Compile("plain.dll"));
        Assert.Equal(0, Compile("none.dll", "--debug", "none"));

        Assert.Equal(["input.bc", "none.dll", "plain.dll"], Directory.GetFiles(_directory).Select(Path.GetFileName).Order());
        Assert.DoesNotContain(DebugDirectoryEntryType.CodeView, DebugEntriesOf(At("plain.dll")));
        Assert.DoesNotContain(DebugDirectoryEntryType.EmbeddedPortablePdb, DebugEntriesOf(At("plain.dll")));
        Assert.Equal(File.ReadAllBytes(At("plain.dll")).Length, File.ReadAllBytes(At("none.dll")).Length);
    }

    [Fact]
    public void SaysThatTheDirectoryOfTheOutputIsMissing()
    {
        using var commandLine = new Toolchain.CommandLine();
        File.WriteAllBytes(commandLine.At("input.bc"), Clang.CompileToBitcode(Source));
        var result = commandLine.Rilica("compile", "input.bc", "-o", "nowhere/a.dll", "--export-all");
        Assert.Equal((1, "rilica: error: cannot write nowhere/a.dll: there is no directory nowhere"), (result.ExitCode, result.Error.Trim()));
    }

    [Fact]
    public void WritesAPdbBesideTheAssemblyThatTheAssemblyNames()
    {
        Assert.Equal(0, Compile("program.dll", "--debug", "portable"));

        // What the runtime does for a stack trace, and a debugger: the file beside the assembly, by the name and the
        // identity the assembly has for it
        using var image = new PEReader(File.OpenRead(At("program.dll")));
        Assert.True(image.TryOpenAssociatedPortablePdb(At("program.dll"), File.OpenRead, out var provider, out string? path));
        using (provider)
        {
            Assert.Equal(At("program.pdb"), path);
            var pdb = provider!.GetMetadataReader();
            Assert.Equal("input.c", Path.GetFileName(pdb.GetString(pdb.GetDocument(Assert.Single(pdb.Documents)).Name)));
        }
    }

    [Fact]
    public void PutsThePdbIntoTheAssemblysFile()
    {
        Assert.Equal(0, Compile("program.dll", "--debug", "embedded"));

        Assert.False(File.Exists(At("program.pdb")));
        Assert.Contains(DebugDirectoryEntryType.EmbeddedPortablePdb, DebugEntriesOf(At("program.dll")));
    }

    /// <summary>The lines that the PDB inside an assembly's file has for a function of the program.</summary>
    private static int[] LinesOf(string assembly, string function)
    {
        using var image = new PEReader(File.OpenRead(assembly));
        var metadata = image.GetMetadataReader();
        using var provider = image.ReadEmbeddedPortablePdbDebugDirectoryData(
            image.ReadDebugDirectory().Single(entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb));
        var method = metadata.MethodDefinitions.Single(handle =>
        {
            var definition = metadata.GetMethodDefinition(handle);
            return metadata.GetString(definition.Name) == function && metadata.GetString(metadata.GetTypeDefinition(definition.GetDeclaringType()).Name) == "F0";
        });
        var points = provider.GetMetadataReader().GetMethodDebugInformation(method.ToDebugInformationHandle()).GetSequencePoints();
        return [.. points.Select(point => point.StartLine).Distinct().Order()];
    }

    [Fact]
    public void TakesWhichLineInlinedCodeIsSaidToBeFrom()
    {
        Assert.Equal(0, Compile("default.dll", "--debug", "embedded"));
        Assert.Equal(0, Compile("caller.dll", "--debug", "embedded", "--debug-inlined", "caller"));
        Assert.Equal(0, Compile("callee.dll", "--debug", "embedded", "--debug-inlined", "callee"));

        // The call of `imported` is code of `doubled` (line 3), which the C compiler put into `twice` at line 6
        Assert.Equal([6], LinesOf(At("default.dll"), "twice"));
        Assert.Equal([6], LinesOf(At("caller.dll"), "twice"));
        Assert.Equal([3], LinesOf(At("callee.dll"), "twice"));
    }

    [Theory]
    [InlineData("--debug", "full")]
    [InlineData("--debug-inlined", "both")]
    [InlineData("--unsupported-calls", "maybe")]
    [InlineData("--address-model", "flat")]
    [InlineData("--start", "Rilica.LinuxSyscalls.LibraryStart")]
    [InlineData("--start", "Rilica.LinuxSyscalls.LibraryStart,")]
    public void RefusesAValueOfAnOptionThatItDoesNotKnow(string option, string value)
    {
        Assert.Equal(2, Compile("program.dll", option, value));
        Assert.False(File.Exists(At("program.dll")));
    }

    [Fact]
    public void ADescriptionOfTheHeadersGivesTheExportsTheirTypes()
    {
        using var commandLine = new Toolchain.CommandLine();
        File.WriteAllBytes(commandLine.At("sum.bc"), Clang.CompileToBitcode("int sum(const int *v, unsigned long n) { int s = 0; while (n--) s += v[n]; return s; }", Clang.TripleAArch64, []));
        File.WriteAllText(commandLine.At("sum.types.json"),
            """
            {
              "schema": 1, "target": "aarch64-unknown-linux-musl", "abi": { "pointer": 8, "long": 8, "charIsSigned": false },
              "functions": { "sum": { "returns": "u32", "parameters": [{ "name": "v", "type": "i32*" }, { "name": "n", "type": "u64" }] } }
            }
            """);
        string[] line = ["compile", "sum.bc", "--export", "sum", "--address-model", "host", "--types", "sum.types.json"];
        commandLine.Rilica([.. line, "-o", "typed.dll"]).Succeeded();
        commandLine.Rilica([.. line, "--untyped", "sum", "-o", "untyped.dll"]).Succeeded();
        Assert.Equal("UInt32 sum(Int32*, UInt64)", SumOf("typed.dll"));
        Assert.Equal("Int32 sum(Void*, Int64)", SumOf("untyped.dll"));

        var alone = commandLine.Rilica(["compile", "sum.bc", "--export", "sum", "--untyped", "sum", "-o", "other.dll"]);
        Assert.Equal((2, "rilica: error: --untyped is for --types: without it, every function keeps the types that it has"), (alone.ExitCode, alone.Error.Trim()));

        // What is wrong with the file is told with its name
        File.WriteAllText(commandLine.At("sum.types.json"), """{ "schema": 2 }""");
        var result = commandLine.Rilica([.. line, "-o", "other.dll"]);
        Assert.Equal(
            (1, "rilica: error: sum.types.json: schema 2 is not one that this version of Rilica reads, which is 1"), (result.ExitCode, result.Error.Trim()));
        File.Delete(commandLine.At("sum.types.json"));
        result = commandLine.Rilica([.. line, "-o", "other.dll"]);
        Assert.Equal((1, "rilica: error: there is no file sum.types.json, which --types names"), (result.ExitCode, result.Error.Trim()));
        Assert.False(File.Exists(commandLine.At("other.dll")));

        string SumOf(string assembly)
        {
            using var image = new PEReader(File.OpenRead(commandLine.At(assembly)));
            var metadata = image.GetMetadataReader();
            var exports = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(type => metadata.GetString(type.Name) == "Exports");
            var signature = exports.GetMethods().Select(metadata.GetMethodDefinition).Single(method => metadata.GetString(method.Name) == "sum")
                .DecodeSignature(new Names(), genericContext: null);
            return $"{signature.ReturnType} sum({string.Join(", ", signature.ParameterTypes)})";
        }
    }

    /// <summary>The names of the types of a signature that has nothing but numbers and pointers.</summary>
    private sealed class Names : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetArrayType(string elementType, ArrayShape shape) => throw new NotSupportedException();
        public string GetByReferenceType(string elementType) => throw new NotSupportedException();
        public string GetFunctionPointerType(MethodSignature<string> signature) => throw new NotSupportedException();
        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) => throw new NotSupportedException();
        public string GetGenericMethodParameter(object? genericContext, int index) => throw new NotSupportedException();
        public string GetGenericTypeParameter(object? genericContext, int index) => throw new NotSupportedException();
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => throw new NotSupportedException();
        public string GetPinnedType(string elementType) => throw new NotSupportedException();
        public string GetSZArrayType(string elementType) => throw new NotSupportedException();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => throw new NotSupportedException();
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => throw new NotSupportedException();
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => throw new NotSupportedException();
    }

    /// <summary>Compiles a program that calls a function its header warns of and one that it does not let it call.</summary>
    private int CompileCalls(string calls, params string[] options)
    {
        File.WriteAllBytes(At("calls.bc"), Clang.CompileToBitcode(
            $$"""
            __attribute__((warning("no processes"))) int fork(void);
            __attribute__((error("no jumps"))) void jump(void);
            void f(void) { {{calls}} }
            """));
        return Rilica(["compile", At("calls.bc"), "-o", At("calls.dll"), "--export-all", .. options]);
    }

    [Fact]
    public void CallsThatCannotWorkAreWarningsAndErrorsAsTheOptionSays()
    {
        Assert.Equal(0, CompileCalls("fork();"));
        Assert.Equal(0, CompileCalls("fork();", "--unsupported-calls", "warn"));
        Assert.Equal(1, CompileCalls("jump();"));
        Assert.Equal(1, CompileCalls("fork();", "--unsupported-calls", "error"));
        Assert.Equal(0, CompileCalls("fork(); jump();", "--unsupported-calls", "ignore"));
    }

    /// <summary>Compiles a program that imports a function of WASI and, if it is asked to, one that is none.</summary>
    private int CompileImports(bool withMissing, params string[] options)
    {
        string assembly = typeof(Wasi.WasiSnapshotPreview1).Assembly.Location;
        File.WriteAllBytes(At("imports.bc"), Clang.CompileToBitcode(
            $$"""
            __attribute__((import_module("wasi_snapshot_preview1"))) int fd_close(int);
            __attribute__((import_module("wasi_snapshot_preview1"))) int fd_none(int);
            int f(int v) { return fd_close(v){{(withMissing ? " + fd_none(v)" : "")}}; }
            """,
            Clang.Triple32,
            []));
        return Rilica([
            "compile", At("imports.bc"), "-o", At("imports.dll"), "--export-all",
            "--import", "wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi", .. options.Select(option => option == "WASI" ? assembly : option)]);
    }

    [Fact]
    public void AReferenceTellsAnImportThatItsTypeDoesNotHave()
    {
        Assert.Equal(0, CompileImports(withMissing: false, "--reference", "WASI"));
        Assert.Equal(0, CompileImports(withMissing: true));
        File.Delete(At("imports.dll"));
        Assert.Equal(1, CompileImports(withMissing: true, "--reference", "WASI"));

        // (repeated, with one that no import is bound to; and one that is no file)
        Assert.Equal(1, CompileImports(withMissing: true, "--reference", typeof(Clang).Assembly.Location, "--reference", "WASI"));
        Assert.Equal(1, CompileImports(withMissing: false, "--reference", At("none.dll")));
        Assert.False(File.Exists(At("imports.dll")));
    }

    [Fact]
    public void PutsWhatTheProgramUsesIntoItsAssembly()
    {
        // The runtime beside the assembly of the reference is taken without being named
        Assert.Equal(0, CompileImports(withMissing: false, "--reference", "WASI", "--static-link"));
        var (references, publicTypes) = Shown(At("imports.dll"));
        Assert.DoesNotContain(references, static name => name.StartsWith("Rilica", StringComparison.Ordinal));
        Assert.Contains("Exports", publicTypes);
        Assert.DoesNotContain("WasiHost", publicTypes);

        Assert.Equal(0, CompileImports(withMissing: false, "--reference", "WASI", "--static-link", "--public-type", "Rilica.Wasi.WasiHost"));
        Assert.Contains("WasiHost", Shown(At("imports.dll")).PublicTypes);
    }

    [Fact]
    public void TellsWhatIsMissingForOneAssembly()
    {
        string runtime = typeof(Runtime.LinearMemory).Assembly.Location, wasi = typeof(Wasi.WasiSnapshotPreview1).Assembly.Location;
        Assert.Equal(2, CompileImports(withMissing: false, "--static-link"));
        Assert.Equal(1, CompileImports(withMissing: false, "--static-link", "--reference", runtime));
        Assert.Equal(1, CompileImports(withMissing: false, "--static-link", "--reference", "WASI", "--public-type", "Rilica.Wasi.None"));
        Assert.Equal(1, CompileImports(withMissing: false, "--reference", "WASI", "--public-type", "Rilica.Wasi.WasiHost"));

        // (a host in a directory without the runtime, which is named then)
        File.Copy(wasi, At("Rilica.Wasi.dll"));
        Assert.Equal(2, CompileImports(withMissing: false, "--static-link", "--reference", At("Rilica.Wasi.dll")));
        Assert.False(File.Exists(At("imports.dll")));
        Assert.Equal(0, CompileImports(withMissing: false, "--static-link", "--reference", At("Rilica.Wasi.dll"), "--reference", runtime));
    }

    /// <summary>What an assembly refers to, and the types of it that others see.</summary>
    private static (string[] References, string[] PublicTypes) Shown(string assembly)
    {
        using var image = new PEReader(File.OpenRead(assembly));
        var metadata = image.GetMetadataReader();
        return (
            [.. metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))],
            [.. metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
                .Where(static type => (type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public)
                .Select(type => metadata.GetString(type.Name))]);
    }

    [Fact]
    public void MakesTheProgramsPointersAddressesOfTheHostWhereItIsAskedTo()
    {
        Assert.Equal(0, Compile("host.dll", "--address-model", "host"));
        Assert.Equal(0, Compile("isolated.dll", "--address-model", "isolated", "--assembly-name", "same"));
        Assert.Equal(0, Compile("default.dll", "--assembly-name", "same"));
        Assert.Equal(File.ReadAllBytes(At("default.dll")), File.ReadAllBytes(At("isolated.dll")));
        Assert.Contains("ImageSize", FieldsOf(At("host.dll")));
        Assert.DoesNotContain("ImageSize", FieldsOf(At("default.dll")));
    }

    [Fact]
    public void StartsALibraryByTheTypeItIsGiven()
    {
        int CompileLibrary(string source, params string[] options)
        {
            File.WriteAllBytes(At("library.bc"), Clang.CompileToBitcode(source));
            return Rilica(["compile", At("library.bc"), "-o", At("library.dll"), "--export", "f", "--start", "Host.Starts,Host", .. options]);
        }

        const string Library = "void _initialize(long *p) { } int f(void) { return 1; }";
        Assert.Equal(0, CompileLibrary(Library, "--address-model", "host"));
        using (var image = new PEReader(File.OpenRead(At("library.dll"))))
        {
            var metadata = image.GetMetadataReader();
            Assert.Contains("Host", metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)));
            Assert.Contains("Starts", metadata.TypeReferences.Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Name)));
        }

        File.Delete(At("library.dll"));
        Assert.Equal(1, CompileLibrary(Library));
        Assert.Equal(1, CompileLibrary("int f(void) { return 1; }", "--address-model", "host"));
        Assert.Equal(1, CompileLibrary(Library, "--address-model", "host", "--state", "instance"));
        Assert.False(File.Exists(At("library.dll")));
    }

    private static string[] FieldsOf(string assembly)
    {
        using var image = new PEReader(File.OpenRead(assembly));
        var metadata = image.GetMetadataReader();
        return [.. metadata.FieldDefinitions.Select(handle => metadata.GetString(metadata.GetFieldDefinition(handle).Name))];
    }

    [Fact]
    public void MakesRoomForCallbacks()
    {
        File.WriteAllBytes(At("calls.bc"), Clang.CompileToBitcode("int call(int (*f)(int)) { return f(1); }"));
        bool HasCallbacks(params string[] options)
        {
            Assert.Equal(0, Rilica(["compile", At("calls.bc"), "-o", At("calls.dll"), "--export", "call", .. options]));
            using var image = new PEReader(File.OpenRead(At("calls.dll")));
            var metadata = image.GetMetadataReader();
            return metadata.TypeDefinitions.Any(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name) == "Callbacks");
        }

        Assert.False(HasCallbacks());
        Assert.True(HasCallbacks("--callback-slots", "4"));
        Assert.True(HasCallbacks("--address-model", "host"));
        Assert.False(HasCallbacks("--address-model", "host", "--callback-slots", "0"));
        Assert.Equal(1, Rilica(["compile", At("calls.bc"), "-o", At("none.dll"), "--callback-slots", "-1"]));
    }

    [Theory]
    [InlineData("--max-memory", "4294967296")]
    [InlineData("--unused-low-memory", "4096")]
    [InlineData("--script", "SCRIPT")]
    public void RefusesWhatDoesNotGoWithAddressesOfTheHost(string option, string value)
    {
        File.WriteAllText(At("script.ld"), "SECTIONS { .data : { *(*) } }");
        value = value == "SCRIPT" ? At("script.ld") : value;
        Assert.Equal(0, Compile("isolated.dll", option, value));
        Assert.Equal(1, Compile("host.dll", "--address-model", "host", option, value));
        Assert.False(File.Exists(At("host.dll")));
    }

    [Fact]
    public void InspectNamesTheLandingPadsOfExceptionsAsNotSupported()
    {
        string path = Path.Combine(_directory, "guard.bc");
        File.WriteAllBytes(path, Clang.CompileToBitcode(
            "struct guard { ~guard(); long value; }; long may_throw(long); long passes(long v) { guard g{v}; return may_throw(v) + g.value; }",
            Clang.TripleAArch64, ["-xc++", "-fexceptions"]));
        var output = new StringWriter { NewLine = "\n" };

        Assert.Equal(0, InspectCommand.Run([path], output));
        Assert.Contains(
            """
            Not supported (2 kinds):
                      1  LandingPad
                      1  Resume
            """,
            output.ToString(),
            StringComparison.Ordinal);
    }
}
