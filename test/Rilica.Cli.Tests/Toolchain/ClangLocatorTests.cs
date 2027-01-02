using Rilica.Cli.Toolchain;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>Where clang is looked for, on every system. (What else there is to it is in <see cref="ToolchainDirectoryTests"/>, whose compilers are scripts.)</summary>
public sealed class ClangLocatorTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rilica-clang-");

    public void Dispose() => _directory.Delete(recursive: true);

    /// <summary>A program is a file that may be run, or on Windows one with a name that says so.</summary>
    [Fact]
    public void FindsAProgramByItsNameAlone()
    {
        string clang = Program("clang"), clang20 = Program("clang-20");
        string path = $"{Path.Combine(_directory.FullName, "none")}{Path.PathSeparator}{_directory.FullName}";

        Assert.Equal([clang, clang20], WithoutHomebrew(ClangLocator.Candidates(null, path)));
        Assert.Equal([clang20], ClangLocator.Candidates("clang-20", path));
        Assert.Equal([clang], ClangLocator.Candidates(clang, path));
        Assert.Equal([clang], ClangLocator.Candidates(Path.Combine(_directory.FullName, "clang"), null));
    }

    /// <summary>Homebrew has its versions of LLVM on no path, and what macOS has as <c>clang</c> may ask for the installation of Xcode's tools.</summary>
    [Fact]
    public void KnowsThePlacesOfMacOS()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Only macOS has them.");
        Assert.Equal(
            Enumerable.Range(18, 6).Reverse().SelectMany(static version => (string[])[$"/opt/homebrew/opt/llvm@{version}/bin/clang", $"/usr/local/opt/llvm@{version}/bin/clang"]).Where(File.Exists),
            ClangLocator.Candidates(null, "/usr/bin"));
        Assert.Equal(["/usr/bin/clang"], ClangLocator.Candidates("clang", "/usr/bin"));
    }

    /// <summary>The compilers but for those that are found on a machine with macOS whatever the path is.</summary>
    internal static IEnumerable<string> WithoutHomebrew(IEnumerable<string> compilers) => compilers.Where(static clang => !clang.Contains("/opt/llvm@", StringComparison.Ordinal));

    private string Program(string name)
    {
        string path = Path.Combine(_directory.FullName, OperatingSystem.IsWindows() ? $"{name}.exe" : name);
        File.WriteAllText(path, "");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        return path;
    }
}
