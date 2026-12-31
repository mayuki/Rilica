using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// What is changed of a file but what is in it: its names, its mode, its times.
internal static unsafe partial class HostKernel
{
    /// <summary><c>struct timespec</c>, as a time that a file is to have.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NewTime
    {
        /// <summary>In place of the nanoseconds: the time that it is, and the one that the file has.</summary>
        public const int Now = 0x3fffffff, Unchanged = 0x3ffffffe;

        public nint Seconds, Nanoseconds;
    }

    /// <summary>
    /// What this process's new files are not given of the mode they are made with. (Windows, which has no such mask, has
    /// the usual one.)
    /// </summary>
    /// <remarks>
    /// The system's own way to ask for it (<c>umask</c>) sets another one, which the files have then that other threads make
    /// meanwhile, and which stays where two threads ask at once.
    /// </remarks>
    public static int CreationMask
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return 0x12;
            }

            const string Name = "Umask:";
            if (OperatingSystem.IsLinux() &&
                File.ReadLines("/proc/self/status").FirstOrDefault(static line => line.StartsWith(Name, StringComparison.Ordinal)) is { } line)
            {
                return Convert.ToInt32(line[Name.Length..].Trim(), 8);
            }

            return FindCreationMask() ?? AskForCreationMask();
        }
    }

    /// <summary>The same by a new file, for a system that does not tell it, or null where the process may make no temporary ones.</summary>
    [UnsupportedOSPlatform("windows")]
    internal static int? FindCreationMask()
    {
        const UnixFileMode All = (UnixFileMode)0x1ff;
        try
        {
            using var file = new FileStream(Path.Combine(Path.GetTempPath(), $"rilica-{Guid.NewGuid():N}"), new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                BufferSize = 0,
                UnixCreateMode = All,
                Options = FileOptions.DeleteOnClose,
            });
            return (int)(All & ~File.GetUnixFileMode(file.SafeFileHandle));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly Lock s_creationMaskIsSet = new();

    /// <summary>The same by the system's own way, for want of another one: a mask that is only guessed may give files to others that are to read none.</summary>
    [UnsupportedOSPlatform("windows")]
    internal static int AskForCreationMask()
    {
        lock (s_creationMaskIsSet)
        {
            int mask = umask(0x3f);
            _ = umask(mask);
            return mask;
        }
    }

    /// <summary>
    /// Gives a file or a directory another name, in place of what has it: 0, or an error. On Windows that is for files and
    /// links alone.
    /// </summary>
    public static long Rename(string from, string to)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Answer(rename(from, to));
        }

        // (the file that has the name may be open, which takes more than .NET asks for)
        if (!TryRename(from, to))
        {
            File.Move(from, to, overwrite: true);
        }

        return 0;
    }

    /// <summary>
    /// The same on Windows, in one step: whoever looks finds either of the two by the name. False where the file system cannot
    /// do this.
    /// </summary>
    public static bool TryRename(string from, string to) => s_isWindows && Windows.Rename(from, to);

    /// <summary>Gives a file or a directory a name that nothing has: 0, or an error, also where something has just got it.</summary>
    public static long RenameToNew(string from, string to)
    {
        if (OperatingSystem.IsWindows())
        {
            return Windows.RenameToNew(from, to);
        }

        const uint DoNotReplace = 1;
        long result = Answer(OperatingSystem.IsMacOS() ? renamex_np(from, to, MacOS.DoNotReplace) : RuntimeInformation.ProcessArchitecture switch
        {
            // (renameat2, for which not every C library has a function)
            Architecture.X64 => (int)syscall(316, CurrentDirectory, from, CurrentDirectory, to, DoNotReplace),
            Architecture.Arm64 => (int)syscall(276, CurrentDirectory, from, CurrentDirectory, to, DoNotReplace),
            _ => rename(from, to),
        });

        // (not every file system can do this, and the caller has looked that there is nothing)
        return result is -(long)LinuxErrno.Invalid or -(long)LinuxErrno.NotImplemented or -(long)LinuxErrno.NotSupported ? Answer(rename(from, to)) : result;
    }

    /// <summary>
    /// Takes away the name of a file or of a link, and not of what the link leads to: 0, or an error, also where somebody
    /// else has just taken it away, of which .NET says nothing.
    /// </summary>
    public static long Delete(string path) =>
        !OperatingSystem.IsWindows() ? Answer(unlink(path)) : s_isWindows && WindowsFiles.Delete(path) ? 0 : Windows.Delete(path);

    /// <summary>
    /// Makes a directory: 0, or an error, also where there is one. (.NET does not say so, and a program may take who makes
    /// a directory for the one whose turn it is.)
    /// </summary>
    /// <param name="mode">Its mode, but for what the process's own mask takes away. Windows has none.</param>
    public static long MakeDirectory(string path, int mode) =>
        OperatingSystem.IsWindows() ? Windows.MakeDirectory(path) : Answer(mkdir(path, (uint)mode));

    /// <summary>Gives a file one more name: 0, or an error.</summary>
    /// <param name="follows">Whether the file is meant that a symbolic link leads to, and not the link.</param>
    public static long Link(string path, string newPath, bool follows)
    {
        if (OperatingSystem.IsWindows())
        {
            return Windows.Link(path, newPath, follows);
        }

        int directory = OperatingSystem.IsMacOS() ? MacOS.CurrentDirectory : CurrentDirectory;
        int flags = !follows ? 0 : OperatingSystem.IsMacOS() ? MacOS.FollowSymbolicLink : FollowSymbolicLink;
        return Answer(linkat(directory, path, directory, newPath, flags));
    }

    /// <summary>Whether this process may do something with a file (<c>access</c>): 0, or an error. Not for Windows.</summary>
    public static long Access(string path, int mode) => Answer(access(path, mode));

    /// <summary>Changes the mode of a file or a directory, of which Windows has whether a file may be written.</summary>
    public static void SetMode(string path, int mode)
    {
        if (OperatingSystem.IsWindows())
        {
            Windows.SetMode(path, mode);
        }
        else
        {
            File.SetUnixFileMode(path, (UnixFileMode)mode);
        }
    }

    public static void SetMode(SafeFileHandle file, int mode)
    {
        if (OperatingSystem.IsWindows())
        {
            Windows.SetMode(file, mode);
        }
        else
        {
            File.SetUnixFileMode(file, (UnixFileMode)mode);
        }
    }

    /// <summary>Gives a file to a user and a group, or to one of them: 0, or an error. Where there are users (<see cref="HasUsers"/>).</summary>
    /// <param name="follows">Whether the file is meant that a symbolic link leads to, and not the link.</param>
    public static long SetOwner(string path, uint user, uint group, bool follows) => Answer(follows ? chown(path, user, group) : lchown(path, user, group));

    public static long SetOwner(SafeFileHandle file, uint user, uint group) => Answer(fchown(file, user, group));

    /// <summary>
    /// Gives what was just made the part of its mode that <see cref="CreationMask"/> has taken from it. (A directory may
    /// have more than it was made with, by the one that it is in.) Nothing on Windows.
    /// </summary>
    public static void CompleteMode(string path, int mode)
    {
        if (!OperatingSystem.IsWindows() && (int)File.GetUnixFileMode(path) is var made && (made | mode) != made)
        {
            SetMode(path, made | mode);
        }
    }

    public static void CompleteMode(SafeFileHandle file, int mode)
    {
        if (!OperatingSystem.IsWindows() && (int)File.GetUnixFileMode(file) is var made && (made | mode) != made)
        {
            SetMode(file, made | mode);
        }
    }

    /// <summary>Has a file be of a length: 0, or an error.</summary>
    public static long Truncate(string path, long length)
    {
        if (s_isLinux || s_isMacOS)
        {
            // (to open the file besides, and to close it, would end the locks that the process has on it. macOS refuses it by
            // the path of a descriptor)
            var open = DescriptorAt(path);
            int result;
            do
            {
                result = open is null ? truncate(path, length) : ftruncate(open, length);
            }
            while (result == -1 && Marshal.GetLastPInvokeError() == Interrupted);

            return Answer(result);
        }

        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        RandomAccess.SetLength(file, length);
        FollowGrowth(file);
        return 0;
    }

    /// <summary>Changes when a file was read and written last: 0, or an error.</summary>
    /// <param name="follows">Whether the file is meant that a symbolic link leads to, and not the link.</param>
    public static long SetTimes(string path, NewTime accessed, NewTime modified, bool follows)
    {
        if (OperatingSystem.IsWindows())
        {
            return Windows.SetTimes(path, accessed, modified, follows);
        }

        const int TheLinkItself = 0x100;
        var times = stackalloc[] { OfTheSystem(accessed), OfTheSystem(modified) };
        return Answer(OperatingSystem.IsMacOS()
            ? utimensat(MacOS.CurrentDirectory, path, times, follows ? 0 : MacOS.TheLinkItself)
            : utimensat(CurrentDirectory, path, times, follows ? 0 : TheLinkItself));
    }

    public static long SetTimes(SafeFileHandle file, NewTime accessed, NewTime modified)
    {
        if (OperatingSystem.IsWindows())
        {
            return Windows.SetTimes(file, accessed, modified);
        }

        var times = stackalloc[] { OfTheSystem(accessed), OfTheSystem(modified) };
        return Answer(futimens(file, times));
    }

    private static NewTime OfTheSystem(NewTime time) => !OperatingSystem.IsMacOS() ? time : time.Nanoseconds switch
    {
        NewTime.Now => time with { Nanoseconds = -1 },
        NewTime.Unchanged => time with { Nanoseconds = -2 },
        _ => time,
    };

    private const int FollowSymbolicLink = 0x400;

    private static partial class MacOS
    {
        public const int CurrentDirectory = -2, TheLinkItself = 0x20, FollowSymbolicLink = 0x40;
        public const uint DoNotReplace = 4;
    }

    [LibraryImport("libc")]
    private static partial int umask(int mask);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int rename(string from, string to);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int renamex_np(string from, string to, uint flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial long syscall(long number, int directory, string path, int newDirectory, string newPath, uint flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int unlink(string path);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int mkdir(string path, uint mode);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int linkat(int directory, string path, int newDirectory, string newPath, int flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int access(string path, int mode);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int chown(string path, uint user, uint group);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int lchown(string path, uint user, uint group);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fchown(SafeFileHandle file, uint user, uint group);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int truncate(string path, long length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ftruncate(SafeFileHandle file, long length);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int utimensat(int directory, string path, NewTime* times, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int futimens(SafeFileHandle file, NewTime* times);
}
