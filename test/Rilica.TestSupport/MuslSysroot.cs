using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;

namespace Rilica.TestSupport;

/// <summary>
/// The C library of the tests of programs for Linux on AArch64: musl as bitcode. It is no part of the repository:
/// <c>eng/musl/build.sh</c> builds it, and a test that needs it is skipped where it is not there. So is one of C++'s library,
/// which <c>eng/libcxx/build.sh</c> puts beside it.
/// </summary>
public static class MuslSysroot
{
    private static readonly Lazy<string?> s_path = new(Find);
    private static readonly Lazy<string> s_clangHeaders = new(FindClangHeaders);

    /// <summary>The sysroot's directory (<c>RILICA_MUSL_SYSROOT</c>, or what the script built), or null.</summary>
    /// <exception cref="InvalidOperationException">
    /// It was built from other files than those that are in the repository now, or there is none where one is required
    /// (<see cref="Toolchain.IsRequired"/>).
    /// </exception>
    public static string? Path => s_path.Value;

    /// <summary>Whether the sysroot has the library of C++ too.</summary>
    public static bool HasCxx => Path is not null && File.Exists(PathOf("libc++.a"));

    private static string? Find()
    {
        string? sysroot = FindDirectory();
        if (sysroot is null)
        {
            return Toolchain.IsRequired ? throw new InvalidOperationException("The sysroot of musl is not there: eng/musl/build.sh builds it") : null;
        }

        // A test that fails since the library is an old one looks like one that a change of Rilica's has broken
        return SourcesInRepository() is not { } sources || IsBuiltFrom(sysroot, sources)
            ? sysroot
            : throw new InvalidOperationException($"the musl sysroot at {sysroot} was built from another eng/musl: run eng/musl/build.sh");
    }

    /// <summary>
    /// Whether a sysroot says that it was built from the sources with a number (<see cref="SourcesIn"/>), or from musl's
    /// sources of somebody's own (<c>RILICA_MUSL_SOURCE</c>), who knows what they are.
    /// </summary>
    public static bool IsBuiltFrom(string sysroot, string sources)
    {
        string path = System.IO.Path.Combine(sysroot, "sysroot.json");
        if (!File.Exists(path))
        {
            return false;
        }

        using var description = JsonDocument.Parse(File.ReadAllBytes(path));
        return description.RootElement.GetProperty("libc").GetString()!.EndsWith("(RILICA_MUSL_SOURCE)", StringComparison.Ordinal) ||
            description.RootElement.GetProperty("sources").GetString() == sources;
    }

    /// <summary>The number of what is in <c>eng/musl</c>, or null where the tests run without the repository.</summary>
    private static string? SourcesInRepository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string sources = System.IO.Path.Combine(directory.FullName, "eng", "musl");
            if (File.Exists(System.IO.Path.Combine(sources, "build.sh")))
            {
                return SourcesIn(sources);
            }
        }

        return null;
    }

    /// <summary>The number that <c>eng/musl/build.sh</c> makes of the files of its directory, which it writes into the sysroot.</summary>
    public static string SourcesIn(string directory)
    {
        // (what `find . -type f ! -name '.*' | LC_ALL=C sort | xargs sha256sum` prints)
        var lines = new StringBuilder();
        foreach (string name in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(file => "./" + System.IO.Path.GetRelativePath(directory, file).Replace('\\', '/'))
            .Where(static name => !name[(name.LastIndexOf('/') + 1)..].StartsWith('.'))
            .Order(StringComparer.Ordinal))
        {
            using var file = File.OpenRead(System.IO.Path.Combine(directory, name));
            lines.Append(Convert.ToHexStringLower(SHA256.HashData(file))).Append("  ").Append(name).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString())));
    }

    private static string? FindDirectory()
    {
        static bool IsSysroot(string directory) => File.Exists(System.IO.Path.Combine(directory, "lib", "libc.a"));

        string? fromEnvironment = Environment.GetEnvironmentVariable("RILICA_MUSL_SYSROOT");
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            // (tests start programs in other directories)
            return IsSysroot(fromEnvironment) ? System.IO.Path.GetFullPath(fromEnvironment) : throw new InvalidOperationException(
                $"RILICA_MUSL_SYSROOT ({fromEnvironment}) has no lib/libc.a: a sysroot that eng/musl/build.sh made is expected");
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string built = System.IO.Path.Combine(directory.FullName, "artifacts", "musl-sysroot", "aarch64");
            if (IsSysroot(built))
            {
                return built;
            }
        }

        return null;
    }

    /// <summary>The headers that are the compiler's own (<c>stdarg.h</c>): with the C library's, a program sees none of the host's.</summary>
    private static string FindClangHeaders()
    {
        var start = new System.Diagnostics.ProcessStartInfo(Clang.Path ?? throw new InvalidOperationException("clang was not found (PATH, or RILICA_CLANG)"))
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("-print-resource-dir");
        using var process = System.Diagnostics.Process.Start(start)!;
        string directory = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return System.IO.Path.Combine(directory, "include");
    }

    /// <summary>Compiles a C program against the library's headers and reads the module.</summary>
    public static Module Compile(string source, params string[] options) => CompileFile(source, "program.c", options);

    /// <summary>Compiles a program whose language is that of its file's name.</summary>
    public static Module CompileFile(string source, string fileName, params string[] options) =>
        ModuleLoader.Load(CompileToBitcode(source, fileName, options), fileName);

    /// <inheritdoc cref="CompileFile"/>
    public static byte[] CompileToBitcode(string source, string fileName, params string[] options) => CompileToBitcode(source, fileName, [], options);

    /// <summary>Compiles a program of C++ against the headers of its library, which come before those of C's.</summary>
    public static Module CompileCxx(string source, params string[] options) =>
        ModuleLoader.Load(CompileCxxToBitcode(source, options), "program.cc");

    /// <inheritdoc cref="CompileCxx"/>
    public static byte[] CompileCxxToBitcode(string source, params string[] options) => CompileToBitcode(
        source, "program.cc", ["-isystem", System.IO.Path.Combine(Path!, "include", "c++", "v1")], ["-std=c++20", .. options]);

    private static byte[] CompileToBitcode(string source, string fileName, string[] firstHeaders, string[] options) => Clang.Run(
        source,
        fileName,
        [
            "-nostdinc", .. firstHeaders, "-isystem", System.IO.Path.Combine(Path!, "include"), "-isystem", s_clangHeaders.Value,
            "-O2", "-emit-llvm", .. options,
        ],
        Clang.TripleAArch64);

    /// <summary>The path of a file beside the library (<c>libc.a</c>, <c>crt1.o</c>).</summary>
    public static string PathOf(string name) => System.IO.Path.Combine(Path!, "lib", name);

    /// <summary>
    /// Reads an object that is beside the library: the start of a program (<c>crt1.o</c>) or of a library, which has no
    /// <c>main</c> (<c>crt1-reactor.o</c>), or musl's <c>malloc</c> where the host's would be (<c>malloc-musl.o</c>).
    /// </summary>
    public static Module ReadObject(string name) => ModuleLoader.Load(File.ReadAllBytes(PathOf(name)), name);

    /// <summary>Reads the members of the library, or of another beside it, as the tool does: all at once.</summary>
    public static Module[] ReadLibrary(string name = "libc.a")
    {
        var members = Archive.Read(PathOf(name));
        var modules = new Module[members.Count];
        Parallel.For(0, members.Count, i => modules[i] = ModuleLoader.Load(members[i].Data.Span, $"{name}({members[i].Name})"));
        return modules;
    }
}
