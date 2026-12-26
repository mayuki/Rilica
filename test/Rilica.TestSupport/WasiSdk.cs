using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Wasm;

namespace Rilica.TestSupport;

/// <summary>
/// The C library the tests of whole programs are linked with: wasi-libc as wasi-sdk ships it for link-time
/// optimization, which is archives of bitcode. It is no part of the repository: <c>eng/wasi/fetch-sysroot.sh</c>
/// fetches it, and a test that needs it is skipped where it is not there.
/// </summary>
public static class WasiSdk
{
    public const string Triple = "wasm32-wasip1";

    private static readonly Lazy<string?> s_sysroot = new(Find);

    /// <summary>The sysroot's directory (<c>RILICA_WASI_SYSROOT</c>, or what the script fetched), or null.</summary>
    public static string? Sysroot => s_sysroot.Value;

    private static string? Find()
    {
        static bool IsSysroot(string directory) => Directory.Exists(Path.Combine(directory, "lib", Triple, "llvm-lto"));

        string? fromEnvironment = Environment.GetEnvironmentVariable("RILICA_WASI_SYSROOT");
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            return IsSysroot(fromEnvironment) ? fromEnvironment : throw new InvalidOperationException(
                $"RILICA_WASI_SYSROOT ({fromEnvironment}) has no lib/{Triple}/llvm-lto: a sysroot of wasi-sdk with the libraries for LTO is expected");
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string fetched = Path.Combine(directory.FullName, "artifacts", "wasi-sysroot");
            if (Directory.Exists(fetched))
            {
                return Directory.GetDirectories(fetched).Order(StringComparer.Ordinal).LastOrDefault(IsSysroot);
            }
        }

        return null;
    }

    /// <summary>The directory of the libraries of bitcode, which is named after the LLVM that made them.</summary>
    private static string Libraries =>
        Directory.GetDirectories(Path.Combine(Sysroot ?? throw new InvalidOperationException("no sysroot of wasi-sdk"), "lib", Triple, "llvm-lto"))
            .Order(StringComparer.Ordinal).Last();

    /// <summary>Compiles a C program against the library's headers and reads the module.</summary>
    public static Module Compile(string source, params string[] options) => Compile(source, "program.c", options);

    /// <summary>
    /// Compiles a program against the library's headers and reads the module. The file's name says what language
    /// it is of: <c>program.cpp</c> is C++, which is compiled without exceptions, as the sysroot's libc++ is.
    /// </summary>
    public static Module Compile(string source, string fileName, string[] options) => ModuleLoader.Load(CompileToBitcode(source, fileName, options), fileName);

    /// <inheritdoc cref="Compile(string, string, string[])"/>
    public static byte[] CompileToBitcode(string source, string fileName, params string[] options) =>
        Clang.Run(source, fileName, [$"--sysroot={Sysroot}", "-O2", "-emit-llvm", .. options], Triple);

    /// <summary>The path of a file of the library as bitcode (<c>libc.a</c>, <c>crt1-command.o</c>).</summary>
    public static string PathOf(string name) => Path.Combine(Libraries, name);

    /// <summary>Reads an object of the library (<c>crt1-command.o</c>: the program's start).</summary>
    public static Module ReadObject(string name) => ModuleLoader.Load(File.ReadAllBytes(PathOf(name)), name);

    /// <summary>Reads the members of an archive of the library (<c>libc.a</c>), as the tool does: all at once.</summary>
    public static Module[] ReadArchive(string name)
    {
        var members = Archive.Read(PathOf(name));
        var modules = new Module?[members.Count];
        Parallel.For(0, members.Count, i =>
        {
            var data = members[i].Data;
            string memberName = $"{name}({members[i].Name})";
            modules[i] = WasmObjectReader.IsWasm(data.Span)
                ? (data.Length > 8 ? WasmObjectReader.Read(data.Span, memberName) : null)
                : ModuleLoader.Load(data.Span, memberName);
        });
        return [.. modules.OfType<Module>()];
    }
}
