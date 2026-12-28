using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>What programs of C ask of a directory and .NET does not do as they expect it.</summary>
internal static partial class HostDirectory
{
    /// <summary>Linux's numbers for what the host finds out itself.</summary>
    private const int OtherDevice = 18, NotDirectory = 20, IsDirectory = 21, Invalid = 22, NotEmpty = 39;

    /// <summary>
    /// Gives a directory another name, as <c>rename</c> does: in place of an empty directory too, and of nothing else.
    /// </summary>
    /// <param name="replaces">Whether it may take the place of anything, on Windows alone.</param>
    /// <returns>0, or the number of the system's error. On Windows that is Linux's, or an exception of .NET's.</returns>
    public static int Rename(string from, string to, bool replaces = true)
    {
        if (OperatingSystem.IsWindows())
        {
            const int NotTheSameDevice = unchecked((int)0x80070011);
            try
            {
                return RenameOnWindows(from, to, replaces);
            }
            catch (IOException exception) when (exception.HResult == NotTheSameDevice)
            {
                // (a volume that is mounted in a directory has no root of its own to be told by)
                return OtherDevice;
            }
        }

        // Directory.Move puts no directory in the place of another, and to take that away before is not the same: it may
        // be the one that is renamed, by another of its names, or be in it
        return rename(from, to) == 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    private static int RenameOnWindows(string from, string to, bool replaces)
    {
        if (IsIn(from, to))
        {
            return Invalid;
        }

        if (WindowsFiles.AreSame(from, to))
        {
            // What can change is how the name is written, and not where the directory is, whatever way leads there. (A name
            // of another form, as the short one that Windows makes, is no other name to give)
            string written = Path.Join(Path.GetDirectoryName(from), Path.GetFileName(to));
            if (written != from && string.Equals(written, from, StringComparison.OrdinalIgnoreCase))
            {
                Directory.Move(from, written);
            }

            return 0;
        }

        if (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase))
        {
            return OtherDevice;
        }

        if (!replaces)
        {
            // (which refuses that where there is something)
            Directory.Move(from, to);
            return 0;
        }

        bool isLink = IsLink(from), isOverLink = IsLink(to), isOverDirectory = !isOverLink && Directory.Exists(to);
        bool isOverFile = !isOverLink && File.Exists(to);
        if (!isLink && (isOverLink || isOverFile))
        {
            return NotDirectory;
        }

        if (isOverDirectory && isLink)
        {
            return IsDirectory;
        }

        if (isOverDirectory && Directory.EnumerateFileSystemEntries(to).Any())
        {
            return NotEmpty;
        }

        if (isOverLink || isOverFile || isOverDirectory)
        {
            Replace(to, () => Directory.Move(from, to));
        }
        else
        {
            Directory.Move(from, to);
        }

        return 0;
    }

    /// <summary>
    /// Has something put in the place of an empty directory, of a link or of a file, where Windows itself refuses that. What
    /// is there keeps its place if it cannot be done.
    /// </summary>
    /// <param name="move">Gives <paramref name="path"/> to what is to have it, or throws.</param>
    public static void Replace(string path, Action move)
    {
        // Not deleted before the move is done: a file that is open, say, may be in the way of that, and what a directory or
        // a link was could not all be made again. (Its name neither, from a path that writes it otherwise)
        string? directory = Path.GetDirectoryName(path);
        string name = WindowsFiles.NameOf(path), aside = Path.Join(directory, $".{Guid.NewGuid():N}");
        Directory.Move(path, aside);
        try
        {
            move();
        }
        catch
        {
            Directory.Move(aside, Path.Join(directory, name));
            throw;
        }

        if (WindowsFiles.Delete(aside))
        {
            return;
        }

        // (that it may not be written is no matter to who takes its name, as on Linux)
        var attributes = File.GetAttributes(aside);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(aside, attributes & ~FileAttributes.ReadOnly);
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            Directory.Delete(aside);
        }
        else
        {
            File.Delete(aside);
        }
    }

    /// <summary>Whether a path leads through a directory of Windows'.</summary>
    private static bool IsIn(string directory, string path)
    {
        var key = WindowsFiles.KeyOf(directory, follows: false);
        for (string? above = Path.GetDirectoryName(path); above is not null; above = Path.GetDirectoryName(above))
        {
            if (key is null ? string.Equals(above, directory, StringComparison.OrdinalIgnoreCase) : WindowsFiles.KeyOf(above, follows: true) == key)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLink(string path) => new DirectoryInfo(path).LinkTarget is not null;

#pragma warning disable IDE1006 // The name is the C library's
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int rename(string from, string to);
#pragma warning restore IDE1006
}
