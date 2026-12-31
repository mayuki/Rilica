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
