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

    /// <summary>
    /// Whether two paths are of one file, which is there. A file system can take <c>foo</c> and <c>Foo</c> for one: then its directory lists
    /// only one of them. Where that cannot be told they are the same.
    /// </summary>
    public static bool AreSame(string path, string other)
    {
        (path, other) = (PathWithoutLinks(RealPathOf(path)), PathWithoutLinks(RealPathOf(other)));
        if (path == other || !string.Equals(path, other, StringComparison.OrdinalIgnoreCase))
        {
            return path == other;
        }

        string directory = Path.GetDirectoryName(path)!;
        return directory != Path.GetDirectoryName(other) ||
            Directory.EnumerateFiles(directory).Select(Path.GetFileName).Count(name => name == Path.GetFileName(path) || name == Path.GetFileName(other)) < 2;
    }

    private static string DirectoryWithoutLinks(string path)
    {
        string own = PathWithoutLinks(path);
        string target = RealPathOf(own);
        return target == own ? own : DirectoryWithoutLinks(target); // (which can be by way of other links)
    }

    /// <summary>
    /// Whether a path is of a device as <c>/dev/null</c>, which a file must not take the place of. (<c>/dev/shm</c> has files as any
    /// other directory)
    /// </summary>
    public static bool IsDevice(string path) => Path.GetDirectoryName(Path.GetFullPath(path)) == "/dev" && File.Exists(path);

    /// <summary>
    /// Copies a file with its mode in the place of another, which stays as it is if that fails. The other can be the same file by
    /// way of a link. A device is written to.
    /// </summary>
    public static void Replace(string from, string to)
    {
        string temporary = $"{to}.{Guid.NewGuid():n}";
        try
        {
            if (IsDevice(to))
            {
                File.WriteAllBytes(to, File.ReadAllBytes(from));
                return;
            }

            File.Copy(from, temporary);
            File.Move(temporary, to, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }

            throw new ToolchainException($"cannot write {to}: {e.Message}");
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
