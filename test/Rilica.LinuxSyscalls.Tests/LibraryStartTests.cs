using System.Diagnostics;
using System.Runtime.InteropServices;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What sets <see cref="LinuxSyscallHost.Default"/>, which is the process's: not beside other tests.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class DefaultHostCollection;

/// <summary>
/// C libraries with a C library that whoever uses them does nothing for but to call their exports
/// (<see cref="LibraryStart"/>).
/// </summary>
[Collection(typeof(DefaultHostCollection))]
public sealed class LibraryStartTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-start-").FullName;

    public LibraryStartTests() => LinuxSyscallHost.Default = null;

    public void Dispose()
    {
        LinuxSyscallHost.Default = null;
        Directory.Delete(_directory, recursive: true);
    }

    private static readonly string[] s_exports = ["constructed", "copy_variable", "directory", "save", "load", "share", "turns", "end", "malloc", "free", "sort"];

    private const string Source =
        """
        #include <errno.h>
        #include <fcntl.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/mman.h>
        #include <sys/stat.h>
        #include <unistd.h>

        static int constructions;
        __attribute__((constructor)) static void construct(void) { constructions++; }
        int constructed(void) { return constructions; }

        long copy_variable(const char *name, char *to, long size)
        {
            const char *value = getenv(name);
            return value ? snprintf(to, size, "%s", value) : -1;
        }
        char *directory(char *to, long size) { return getcwd(to, size); }

        int save(const char *path, const char *text)
        {
            FILE *file = fopen(path, "w");
            if (!file) return -errno;
            fputs(text, file);
            return fclose(file);
        }
        long load(const char *path, char *to, long size)
        {
            FILE *file = fopen(path, "r");
            if (!file) return -errno;
            long got = fread(to, 1, size, file);
            fclose(file);
            return got;
        }

        // What a database does with a file that other processes have too: 0, or the step that failed
        int share(const char *path)
        {
            struct stat by_name, by_descriptor;
            int fd = open(path, O_RDWR);
            if (fd < 0 || fstat(fd, &by_descriptor) || stat(path, &by_name)) return 1;
            if (by_name.st_ino != by_descriptor.st_ino || by_name.st_dev != by_descriptor.st_dev) return 2;
            struct flock lock = { .l_type = F_WRLCK, .l_whence = SEEK_SET, .l_start = 1 << 30, .l_len = 1 };
            if (fcntl(fd, F_SETLKW, &lock) || lockf(fd, F_TLOCK, 10)) return 3;
            char *shared = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
            if (shared == MAP_FAILED) return 4;
            shared[0] = 'S';
            if (msync(shared, 4096, MS_SYNC) || munmap(shared, 4096)) return 5;
            return close(fd) ? 6 : 0;
        }

        // Memory of every size, that no other thread's calls have touched
        long turns(long count, int mine)
        {
            for (long i = 0; i < count; i++)
            {
                size_t size = (i * 7919 + mine * 104729) % (i % 16 ? 3000 : 600000) + 1;
                char *p = malloc(size), text[40];
                if (!p) return 1;
                memset(p, mine, size);
                snprintf(text, sizeof text, "%d:%zu", mine, size);
                if (p[0] != mine || p[size - 1] != mine || atoi(text) != mine) return 2;
                free(p);
            }
            return 0;
        }
        void end(int code) { exit(code); }
        void sort(int *values, long count, int (*compare)(const void *, const void *)) { qsort(values, count, sizeof *values, compare); }
        """;

    private static CompiledProgram Build() => LinuxProgram.BuildSelfStarting(Source, s_exports);

    /// <summary>It is in the process with all that this has, the right to start others included.</summary>
    [Fact]
    public void StartsOtherPrograms()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Other programs are started on Linux and on macOS.");
        using var library = LinuxProgram.BuildSelfStarting("#include <stdlib.h>\nint run(const char *command) { return system(command); }", "run");
        nint command = Marshal.StringToCoTaskMemUTF8("exit 5");
        Assert.Equal(5 << 8, library.Call<int>("run", command));
        Marshal.FreeCoTaskMem(command);
    }

    /// <summary>Calls a function of a library with the addresses of texts, and of a buffer whose text is returned after its result.</summary>
    private static unsafe (T Result, string Text) WithBuffer<T>(CompiledProgram library, string name, params string[] texts)
    {
        const int Size = 5000;
        nint[] arguments = [.. texts.Select(Marshal.StringToCoTaskMemUTF8)];
        nint buffer = Marshal.AllocCoTaskMem(Size);
        NativeMemory.Clear((void*)buffer, Size);
        try
        {
            T result = library.Call<T>(name, [.. arguments.Select(static a => (object)a), buffer, (long)Size - 1]);
            return (result, Marshal.PtrToStringUTF8(buffer)!);
        }
        finally
        {
            Array.ForEach(arguments, Marshal.FreeCoTaskMem);
            Marshal.FreeCoTaskMem(buffer);
        }
    }

    private static int Save(CompiledProgram library, string path, string text)
    {
        nint p = Marshal.StringToCoTaskMemUTF8(path), t = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return library.Call<int>("save", p, t);
        }
        finally
        {
            Marshal.FreeCoTaskMem(p);
            Marshal.FreeCoTaskMem(t);
        }
    }

    [Fact]
    public void IsStartedByAFirstCallAsAPartOfItsProcess()
    {
        Environment.SetEnvironmentVariable("RILICA_START_TEST", "ein Wört");
        try
        {
            using var library = Build();
            Assert.Null(LinuxSyscallHost.Default);
            Assert.Equal((8L + 1, "ein Wört"), WithBuffer<long>(library, "copy_variable", "RILICA_START_TEST"));
            Assert.Equal(1, library.Call<int>("constructed"));
            Assert.True(LinuxSyscallHost.Default?.HasNetwork);

            // The files are the process's, by the paths the process has for them
            string directory = OperatingSystem.IsWindows() ? "/" + Environment.CurrentDirectory.Replace('\\', '/') : Environment.CurrentDirectory;
            Assert.Equal(directory, WithBuffer<nint>(library, "directory").Text);
            string path = Path.Combine(_directory, "tëxt.txt");
            Assert.Equal(0, Save(library, path, "content"));
            Assert.Equal("content", File.ReadAllText(path));
            Assert.Equal((7L, "content"), WithBuffer<long>(library, "load", Path.GetRelativePath(Environment.CurrentDirectory, path)));
            Assert.Equal(-(long)LinuxErrno.NoEntry, WithBuffer<long>(library, "load", path + ".none").Result);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RILICA_START_TEST", null);
        }
    }

    [Fact]
    public void SeveralLibrariesAndThreadsShareTheDefaultHost()
    {
        using CompiledProgram first = Build(), second = Build();
        CompiledProgram[] libraries = [first, second, first, second, first, second];
        long[] results = new long[libraries.Length];
        using var start = new Barrier(libraries.Length);
        var threads = Enumerable.Range(0, libraries.Length).Select(i => new Thread(() =>
        {
            start.SignalAndWait();
            for (int call = 0; call < 40; call++)
            {
                results[i] += libraries[i].Call<long>("turns", 50L, i + 1);
            }
        })).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());

        Assert.All(results, static result => Assert.Equal(0, result));
        Assert.Equal((1, 1), (first.Call<int>("constructed"), second.Call<int>("constructed")));
    }

    [Fact]
    public void SharesAFileWithOtherProcesses()
    {
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        using var library = Build();
        string path = Path.Combine(_directory, "shared.txt");
        Assert.Equal(0, Save(library, path, "shared"));
        nint name = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            Assert.Equal(0, library.Call<int>("share", name));
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }

        Assert.Equal("Shared", File.ReadAllText(path));
    }

    [Fact]
    public void ADefaultHostOfTheCallersIsUsedAsItIs()
    {
        using var host = new LinuxSyscallHost { RootDirectory = _directory };
        host.EnvironmentVariables["RILICA_START_TEST"] = "of the host";
        LinuxSyscallHost.Default = host;
        using var library = Build();

        Assert.Equal((11L, "of the host"), WithBuffer<long>(library, "copy_variable", "RILICA_START_TEST"));
        Assert.Equal(0, Save(library, "/own.txt", "x"));
        Assert.True(File.Exists(Path.Combine(_directory, "own.txt")));
        Assert.Same(host, LinuxSyscallHost.Default);
    }

    [Fact]
    public void AHostOfAMemoryIsNoneForSuchALibrary()
    {
        using var memory = LinearMemory.Allocate(1 << 20);
        using var host = new LinuxSyscallHost(memory);
        LinuxSyscallHost.Default = host;
        using var library = Build();

        var error = Assert.Throws<TypeInitializationException>(() => library.Call<int>("constructed"));
        Assert.Contains("a memory of its own", Assert.IsType<InvalidOperationException>(error.InnerException).Message);
    }

    [Fact]
    public async Task ALibraryThatEndsThrowsToItsCaller()
    {
        using var library = Build();
        Assert.Equal(3, Assert.Throws<LinuxExitException>(() => library.Call("end", 3)).ExitCode);

        // The thread has let go of the library
        Assert.Equal(1, library.Call<int>("constructed"));
        var other = OwnThread.Run(() => library.Call<int>("constructed"));
        Assert.Equal(1, await other.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ALibraryInOneAssemblyHasAHostOfItsOwn()
    {
        using CompiledProgram first = LinuxProgram.BuildInOneAssembly(Source, s_exports), second = LinuxProgram.BuildInOneAssembly(Source, s_exports);
        string path = Path.Combine(_directory, "one.txt");
        Assert.Equal(0, Save(first, path, "of the first"));
        Assert.Equal((12L, "of the first"), WithBuffer<long>(second, "load", path));
        long[] results = new long[4];
        Parallel.For(0, results.Length, i => results[i] = (i % 2 == 0 ? first : second).Call<long>("turns", 200L, i + 1));
        Assert.All(results, static result => Assert.Equal(0, result));
        Assert.Equal((1, 1), (first.Call<int>("constructed"), second.Call<int>("constructed")));

        // The host's own assembly has no part in it, and nobody sees the host
        Assert.Null(LinuxSyscallHost.Default);
        Assert.DoesNotContain(first.Assembly.GetReferencedAssemblies(), static name => name.Name!.StartsWith("Rilica", StringComparison.Ordinal));
        Assert.Equal(
            ["Callbacks", "Exports", "FunctionPointers"],
            first.Assembly.GetExportedTypes().Select(static type => type.Name).Order());
    }

    [Fact]
    public void TheHostOfALibraryInOneAssemblyIsSetByWhoeverSeesIt()
    {
        using var library = LinuxProgram.BuildInOneAssembly(Source, s_exports, typeof(LinuxSyscallHost).FullName!);
        var user = library.LoadUser(
            """
            using Rilica.LinuxSyscalls;
            using Rilica.Test.Program;
            public static class User
            {
                public static unsafe int Run(string directory)
                {
                    var host = new LinuxSyscallHost { RootDirectory = directory };
                    LinuxSyscallHost.Default = host;
                    fixed (byte* path = "/own.txt"u8, text = "x"u8)
                    {
                        return Exports.save(path, text) == 0 && LinuxSyscallHost.Default == host ? Exports.constructed() : -1;
                    }
                }
            }
            """);

        Assert.Equal(1, user.GetType("User")!.GetMethod("Run")!.Invoke(null, [_directory]));
        Assert.Equal("x", File.ReadAllText(Path.Combine(_directory, "own.txt")));
        Assert.Null(LinuxSyscallHost.Default);
    }

    /// <summary>
    /// A program compiled ahead, with a library: what the assembly has the runtime do by itself (the initializers, the
    /// references by name) is there without a JIT and with what is not used left out.
    /// </summary>
    /// <param name="muslMalloc">Whether the library's <c>malloc</c> is musl's, or .NET's.</param>
    /// <param name="oneAssembly">Whether the library's assembly is all that the program refers to.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void WorksCompiledAhead(bool muslMalloc, bool oneAssembly)
    {
        byte[] image;
        using (var library = oneAssembly ? LinuxProgram.BuildInOneAssembly(Source, s_exports) : LinuxProgram.BuildSelfStarting(Source, muslMalloc, [], s_exports))
        {
            image = library.Image;
        }

        File.WriteAllBytes(Path.Combine(_directory, "Rilica.Test.Program.dll"), image);
        string[] references = oneAssembly ? [] : [typeof(LinearMemory).Assembly.Location, typeof(LinuxSyscallHost).Assembly.Location];
        File.WriteAllText(Path.Combine(_directory, "app.csproj"),
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <InvariantGlobalization>true</InvariantGlobalization>
                <PublishAot>true</PublishAot>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="Rilica.Test.Program.dll" />
                {string.Concat(references.Select(static path => $"<Reference Include=\"{path}\" />"))}
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_directory, "Program.cs"),
            """
            using Rilica.Test.Program;

            long[] results = new long[4];
            Parallel.For(0, results.Length, i => results[i] = Exports.turns(200, i + 1));
            unsafe
            {
                byte[] value = new byte[100];
                fixed (byte* name = "RILICA_START_TEST"u8, to = value, path = "saved.txt"u8, text = "saved"u8)
                {
                    int* numbers = stackalloc int[] { 5, -3, 9, 0 };
                    Exports.sort(numbers, 4, Callbacks.Create(&Compare));
                    Console.WriteLine($"{numbers[0]} {numbers[1]} {numbers[2]} {numbers[3]}");

                    // (a method whose code several types share: what Native AOT has for its address is not one of code)
                    Exports.sort(numbers, 4, Callbacks.Create(&Order<string>.Descending));
                    Console.WriteLine($"{numbers[0]} {numbers[1]} {numbers[2]} {numbers[3]} {Order<string>.Type}");
                    long length = Exports.copy_variable(name, to, value.Length);
                    int saved = Exports.save(path, text), shared = Exports.share(path);
                    Console.WriteLine($"{results.Sum()} {Exports.constructed()} {System.Text.Encoding.UTF8.GetString(to, (int)length)} {saved} {shared}");
                }

                static int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
            }

            static unsafe class Order<T>
            {
                public static Type Type;

                public static int Descending(void* a, void* b)
                {
                    Type = typeof(T);
                    return (*(int*)b).CompareTo(*(int*)a);
                }
            }
            """);

        var (code, output) = Run("dotnet", ["publish", "-c", "Release", "-o", Path.Combine(_directory, "out"), "--nologo"]);
        if (code != 0)
        {
            // (what the SDK says where it has no compiler for the platform, no linker, or no network to get it from)
            Assert.SkipWhen(
                new[] { "NU1101", "NU1102", "NU1301", "NETSDK1207", "Platform linker" }.Any(output.Contains),
                "Native AOT cannot be used here: " + output);
        }

        Assert.True(code == 0, output);
        Assert.Equal((0, "-3 0 5 9\n9 5 0 -3 System.String\n0 1 a value 0 0"), Run(Path.Combine(_directory, "out", "app"), [], ("RILICA_START_TEST", "a value")));
        Assert.Equal("Saved", File.ReadAllText(Path.Combine(_directory, "saved.txt")));
    }

    private (int Code, string Output) Run(string file, string[] arguments, params (string Name, string Value)[] environment)
    {
        var info = new ProcessStartInfo(file, arguments) { WorkingDirectory = _directory, RedirectStandardOutput = true, RedirectStandardError = true };

        // (the tests' own host tells its children where its runtime is, which the published program is not to look at)
        foreach (string name in info.Environment.Keys.Where(static name => name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            info.Environment.Remove(name);
        }

        if (OperatingSystem.IsWindows())
        {
            // (the script of Visual Studio that Native AOT finds the linker by calls vswhere.exe by its name alone)
            string installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer");
            info.Environment["PATH"] += Path.PathSeparator + installer;
        }

        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (output + error.Result).ReplaceLineEndings("\n").Trim());
    }
}
