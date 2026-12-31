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

        Assert.Equal([clang, clang20], ClangLocator.Candidates(null, path));
        Assert.Equal([clang20], ClangLocator.Candidates("clang-20", path));
        Assert.Equal([clang], ClangLocator.Candidates(clang, path));
        Assert.Equal([clang], ClangLocator.Candidates(Path.Combine(_directory.FullName, "clang"), null));
    }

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
