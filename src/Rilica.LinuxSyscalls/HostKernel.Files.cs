using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// Reading and writing files: at the place that the system has for an open file, which whoever else has it open shares
// (another process that was started with it), and never at one that this library counts for itself.
internal static unsafe partial class HostKernel
{
    /// <summary>What a place is counted from (<see cref="Seek"/>).</summary>
    public const int FromStart = 0, FromHere = 1;

    /// <summary>Whether the system keeps for an open file that it is written behind its end (<see cref="SetFileFlags"/>).</summary>
    public static bool HasFileFlags => !OperatingSystem.IsWindows();

    /// <summary>Whether the system writes behind the end of a file with <c>O_APPEND</c> even if a call names a place (<see cref="TransferAt"/>).</summary>
    public static bool AppendsAtAnyPlace => OperatingSystem.IsLinux();

    /// <summary>The numbers of <c>O_APPEND</c> and <c>O_NONBLOCK</c>, which are of the system and not of the processor.</summary>
    private static readonly (int Append, int NonBlocking) s_fileFlags = OperatingSystem.IsLinux() ? (0x400, NonBlocking) : (8, 4);

    /// <summary>The number of <c>O_NOFOLLOW</c>, which on Linux some processors have of their own.</summary>
    private static readonly int s_noFollow = !OperatingSystem.IsLinux() ? 0x100
        : RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm or Architecture.Armv6 or Architecture.Ppc64le ? 0x8000
        : 0x20000;

    /// <summary>
    /// Whether a place in a file is of 64 bits only for calls of another name, as with glibc where an address is of 32.
    /// (With musl it always is, and newer ones do not have those names.)
    /// </summary>
    private static readonly bool s_hasNamesOf64Bits = OperatingSystem.IsLinux() && !Environment.Is64BitProcess
        && NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "lseek64", out _);

    /// <summary>
    /// The file that a standard stream of the process's is, or null for one that is anything else (a terminal, a pipe). It
    /// stays open when what this returns is closed.
    /// </summary>
    public static SafeFileHandle? OpenStandardFile(int number)
    {
        const int Kind = 0xf000, RegularFile = 0x8000;
        if (!HasStatus || StandardStreams.FileHandleOf(number) is not { } handle)
        {
            return null;
        }

        // (what has no place, which most streams have not, is asked for no more)
        var file = new SafeFileHandle(handle, ownsHandle: false);
        return Seek(file, 0, FromHere) >= 0 && GetStatus(file, out var status) == 0 && (status.Mode & Kind) == RegularFile ? file : null;
    }

    /// <summary>
    /// Whether two descriptors of the process are of one open file. That is asked on Windows alone: elsewhere the system
    /// keeps all that they have in common, and the host need not know.
    /// </summary>
    public static bool AreOfOneOpenFile(SafeFileHandle first, SafeFileHandle second) =>
        OperatingSystem.IsWindows() && Windows.AreOfOneOpenFile(first, second);

    /// <summary>What an open file can be used for.</summary>
    public static FileAccess GetAccess(SafeFileHandle file)
    {
        const int GetStatusFlags = 3, AccessMode = 3;
        return s_isWindows ? Windows.GetAccess(file)
            : (fcntl(file, GetStatusFlags, 0) & AccessMode) switch { 0 => FileAccess.Read, 1 => FileAccess.Write, _ => FileAccess.ReadWrite };
    }

    /// <summary>Whether what is written goes behind the end, and whether nothing waits (which a pipe among the files does).</summary>
    public static long GetFileFlags(SafeFileHandle file, out bool append, out bool nonBlocking)
    {
        const int GetStatusFlags = 3;
        int flags = fcntl(file, GetStatusFlags, 0);
        (append, nonBlocking) = ((flags & s_fileFlags.Append) != 0, (flags & s_fileFlags.NonBlocking) != 0);
        return Math.Min(Answer(flags), 0);
    }

    /// <inheritdoc cref="GetFileFlags"/>
    public static long SetFileFlags(SafeFileHandle file, bool append, bool nonBlocking)
    {
        const int GetStatusFlags = 3, SetStatusFlags = 4;
        int flags = fcntl(file, GetStatusFlags, 0);
        if (flags < 0)
        {
            return Answer(flags);
        }

        // (others are the business of whoever opened the file before the program had it)
        flags = (flags & ~(s_fileFlags.Append | s_fileFlags.NonBlocking)) | (append ? s_fileFlags.Append : 0) | (nonBlocking ? s_fileFlags.NonBlocking : 0);
        return Answer(s_isMacOS ? MacOS.SetFlags(file, SetStatusFlags, flags) : fcntl(file, SetStatusFlags, flags));
    }

    /// <summary>The path of what a descriptor of the process's is of, as the system has it now, or null for what has none.</summary>
    public static string? PathOf(int descriptor) =>
        OperatingSystem.IsLinux() ? new FileInfo($"/proc/self/fd/{descriptor}").LinkTarget : s_isMacOS ? MacOS.PathOf(descriptor) : null;

    /// <summary>What the system's paths of the process's descriptors begin with. (A container of Linux may do without <c>/dev/fd</c>.)</summary>
    public static readonly string PathsOfDescriptors = OperatingSystem.IsLinux() ? "/proc/self/fd/" : "/dev/fd/";

    /// <summary>
    /// The descriptor of the process's that a path is of on macOS, or null, also on other systems. All processes have one
    /// node of a number there (<c>/dev/fd/5</c>), and while two ask for it by the path at once, each for its own, one may be
    /// told of the other's kind, or <c>EBADF</c>. (<c>stat</c> alone: to open it or to ask by <c>access</c> is safe.)
    /// </summary>
    private static SafeFileHandle? DescriptorAt(string path) =>
        s_isMacOS && path.StartsWith(PathsOfDescriptors, StringComparison.Ordinal)
            && int.TryParse(path.AsSpan(PathsOfDescriptors.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            ? new SafeFileHandle(number, ownsHandle: false) : null;

    /// <summary>Whether there is a directory at a path, also at the end of a link.</summary>
    public static bool IsDirectory(string path) =>
        DescriptorAt(path) is { } open ? GetStatus(open, out var status) == 0 && status.IsDirectory : Directory.Exists(path);

    /// <summary>Whether there is anything else than a directory at a path. (A link that leads nowhere is that too.)</summary>
    public static bool IsFile(string path) =>
        DescriptorAt(path) is { } open ? GetStatus(open, out var status) == 0 && !status.IsDirectory : File.Exists(path);

    /// <summary>What a symbolic link says that it leads to, or null for what is none. Not for Windows.</summary>
    public static string? LinkTargetOf(string path)
    {
        // (not FileInfo.LinkTarget, which takes 0.8 µs in place of 0.3 to say that something is no link)
        const int MostBytes = 4096;
        byte* target = stackalloc byte[MostBytes];
        nint length = readlink(path, target, MostBytes);
        return length < 0 ? null : Encoding.UTF8.GetString(target, (int)length);
    }

    /// <summary>The path of what is there without a link in it, or null where nothing is. Not for Windows.</summary>
    public static string? RealPathOf(string path)
    {
        const int MostBytes = 4096;
        byte* real = stackalloc byte[MostBytes];
        return realpath(path, real) is null ? null : Marshal.PtrToStringUTF8((nint)real);
    }

    /// <summary>
    /// Whether a directory is in the file system that has those of the process's descriptors (<c>/proc</c>, and <c>/dev</c> on
    /// macOS), which few others are in.
    /// </summary>
    public static bool IsWhereDescriptorsAre(string directory) =>
        !HasStatus || (GetStatus(directory, 0, out var status) == 0 && (status.DeviceMajor, status.DeviceMinor) == DescriptorsOfTheProcess.Device);

    /// <summary>What is asked for once. (Not a field beside the others: what asks for it needs some of them set before.)</summary>
    private static class DescriptorsOfTheProcess
    {
        public static readonly (uint Major, uint Minor) Device =
            GetStatus(OperatingSystem.IsLinux() ? "/proc/self/fd" : "/dev/fd", 0, out var status) == 0 ? (status.DeviceMajor, status.DeviceMinor) : default;
    }

    /// <summary>Reads at the place that the file has: how many bytes there were, 0 at the end, or an error.</summary>
    public static long ReadFile(SafeFileHandle file, ReadOnlySpan<Buffer> buffers) =>
        buffers.IsEmpty ? 0 : OperatingSystem.IsWindows() ? Windows.Read(file, buffers) : Read(file, buffers);

    /// <summary>Writes at the place that the file has.</summary>
    /// <param name="append">Whether to write behind the end, where the system does not keep that (<see cref="HasFileFlags"/>).</param>
    public static long WriteFile(SafeFileHandle file, ReadOnlySpan<Buffer> buffers, bool append) =>
        buffers.IsEmpty ? 0 : OperatingSystem.IsWindows() ? Windows.Write(file, buffers, append) : Write(file, buffers);

    /// <summary>Reads or writes at a place of the call's own, and leaves the file's where it is.</summary>
    public static long TransferAt(SafeFileHandle file, ReadOnlySpan<Buffer> buffers, long place, bool write) =>
        buffers.IsEmpty ? 0 : OperatingSystem.IsWindows() ? Windows.TransferAt(file, buffers, place, write) : AskAt(file, buffers, place, write);

    /// <summary>
    /// Writes behind the end of a file that has <c>O_APPEND</c>, and leaves its place where it is. That is put back after a
    /// write that moves it, since only such a write finds the end by itself: to ask for the end and to write there would
    /// lose what others write in between.
    /// </summary>
    public static long WriteBehindEnd(SafeFileHandle file, ReadOnlySpan<Buffer> buffers)
    {
        lock (file)
        {
            long before = Seek(file, 0, FromHere);
            if (before < 0)
            {
                return before;
            }

            long result = WriteFile(file, buffers, append: true);
            Seek(file, before, FromStart);
            return result;
        }
    }

    private static long AskAt(SafeFileHandle file, ReadOnlySpan<Buffer> buffers, long place, bool write)
    {
        fixed (Buffer* first = buffers)
        {
            // (not RandomAccess, which reads and writes a pipe among the files as if the call had named no place)
            nint result;
            do
            {
                result = (write, s_hasNamesOf64Bits) switch
                {
                    (false, false) => preadv(file, first, buffers.Length, place),
                    (false, true) => preadv64(file, first, buffers.Length, place),
                    (true, false) => pwritev(file, first, buffers.Length, place),
                    (true, true) => pwritev64(file, first, buffers.Length, place),
                };
            }
            while (IsInterrupted(result) && SystemWait.GoesOn);

            return AnswerOf(result);
        }
    }

    /// <summary>Moves the place in a file, and answers where it is.</summary>
    /// <param name="from">From where: 0 for the file's start, 1 for the place as it is, 2 for the end.</param>
    public static long Seek(SafeFileHandle file, long offset, int from)
    {
        if (OperatingSystem.IsWindows())
        {
            return Windows.Seek(file, offset, from);
        }

        long place = s_hasNamesOf64Bits ? lseek64(file, offset, from) : lseek(file, offset, from);
        return place == -1 ? Answer(-1) : place;
    }

    /// <summary>The directory for temporary files, as it was when it was first asked for, by a path for Windows to take as it is there.</summary>
    /// <remarks>
    /// It is asked for once. Where <c>TMP</c> has a short name in it (<c>C:\Users\LONGNA~1</c>), .NET has Windows find the long one
    /// each time (<c>GetLongPathName</c>), and that sets the error mode of the whole process while it looks, and then sets what it
    /// has found before. Of two threads that do so at once, one finds what the other has set for a moment, and leaves the process with
    /// that: Windows shows its message box then when the program crashes, and the process stays until somebody answers it, though
    /// whoever started it has asked for no such boxes (<c>SEM_NOGPFAULTERRORBOX</c>). .NET does the same for every path with
    /// a <c>~</c> in it that is not to be taken as it is (<see cref="WindowsPaths.AsItIs"/>).
    /// </remarks>
    public static string TemporaryDirectory => Temporary.Directory;

    /// <summary>What is asked for once. (Not a field beside the others: where there is no such directory, only what needs it is to fail.)</summary>
    private static class Temporary
    {
        public static readonly string Directory = OperatingSystem.IsWindows() ? WindowsPaths.AsItIs(Path.GetTempPath()) : Path.GetTempPath();
    }

    /// <summary>
    /// Opens a file once more that the process has open, with a place of its own, for as much as is asked for: 0, or an error. Only
    /// Linux does that for one without a name.
    /// </summary>
    public static long OpenAgain(SafeFileHandle file, FileAccess access, bool append, out SafeFileHandle another)
    {
        bool isHeld = false;
        file.DangerousAddRef(ref isHeld);
        try
        {
            return Open(
                PathsOfDescriptors + file.DangerousGetHandle(), FileMode.Open, access, append, nonBlocking: false, followsLink: true, permissions: 0, out another);
        }
        finally
        {
            file.DangerousRelease();
        }
    }

    /// <summary>Opens a file that has no name, is gone when it is closed, and has some bytes in it, of which none was read.</summary>
    public static SafeFileHandle OpenNameless(ReadOnlySpan<byte> content)
    {
        SafeFileHandle file;
        if (s_isLinux)
        {
            const uint CloseOnExecute = 1;
            file = new(memfd_create("rilica", CloseOnExecute), ownsHandle: true);
            if (file.IsInvalid)
            {
                throw new IOException("There is no file without a name to be had.", Marshal.GetLastPInvokeError());
            }
        }
        else
        {
            string path = Path.Join(TemporaryDirectory, Path.GetRandomFileName());
            file = File.OpenHandle(
                path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, s_isWindows ? FileOptions.DeleteOnClose : FileOptions.None);
            if (!s_isWindows)
            {
                File.Delete(path);
            }
        }

        try
        {
            // (a file of Windows' is behind what was written then, wherever that was)
            RandomAccess.Write(file, content, fileOffset: 0);
            Seek(file, 0, FromStart);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint readlink(string path, byte* target, nint length);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial byte* realpath(string path, byte* real);

    [LibraryImport("libc", SetLastError = true)]
    private static partial long lseek(SafeFileHandle file, long offset, int from);

    [LibraryImport("libc", SetLastError = true)]
    private static partial long lseek64(SafeFileHandle file, long offset, int from);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint preadv(SafeFileHandle file, Buffer* buffers, int count, long place);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint preadv64(SafeFileHandle file, Buffer* buffers, int count, long place);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint pwritev(SafeFileHandle file, Buffer* buffers, int count, long place);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint pwritev64(SafeFileHandle file, Buffer* buffers, int count, long place);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int memfd_create(string name, uint flags);
#pragma warning restore IDE1006
}
