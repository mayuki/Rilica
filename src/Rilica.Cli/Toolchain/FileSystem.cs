namespace Rilica.Cli.Toolchain;

/// <summary>What several commands ask of files.</summary>
internal static class FileSystem
{
    private const UnixFileMode Run = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
    private const UnixFileMode ReadAndWrite =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    /// <summary>The path of a file or of a directory where it is, if the last part of a path is a symbolic link.</summary>
    public static string RealPathOf(string path)
    {
        path = Path.GetFullPath(path);
        try
        {
            FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return Path.TrimEndingDirectorySeparator(entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path);
        }
        catch (IOException)
        {
            return path; // (what is wrong with it is told when it is read)
        }
    }

    /// <summary>
    /// The path of a file by way of no symbolic link: two paths of one file have the same. The file itself can be a link, or not
    /// be there.
    /// </summary>
    public static string PathWithoutLinks(string path)
    {
        path = Path.GetFullPath(path);
        return Path.GetDirectoryName(path) is { } directory && Directory.Exists(directory)
            ? Path.Combine(DirectoryWithoutLinks(directory), Path.GetFileName(path))
            : path;
    }

    private static string DirectoryWithoutLinks(string path)
    {
        string own = PathWithoutLinks(path);
        string target = RealPathOf(own);
        return target == own ? own : DirectoryWithoutLinks(target); // (which can be by way of other links)
    }

    /// <summary>Writes a script, as a file that may be run by whom the user lets run new programs.</summary>
    public static void WriteScript(string path, string text)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = Run | ReadAndWrite; // (the system takes from it what the umask has)
        }

        using var stream = new FileStream(path, options);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
    }
}
