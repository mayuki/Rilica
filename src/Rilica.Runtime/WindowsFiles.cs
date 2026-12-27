using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.Runtime;

/// <summary>Which file of Windows' a path or a handle is of, for the hosts of programs that look for that.</summary>
internal static unsafe partial class WindowsFiles
{
    /// <summary>Which file it is, whatever it is called.</summary>
    public readonly record struct FileKey(ulong Volume, UInt128 Number);

    private const uint DeleteAccess = 0x10000, ReadAttributes = 0x80, WriteAttributes = 0x100;

    /// <summary>The beginning of a path that Windows takes as it is, however long.</summary>
    private const string AsItIs = @"\\?\";

    [StructLayout(LayoutKind.Sequential)]
    private struct Id
    {
        public ulong Volume, Low, High;
    }

    /// <summary><c>BY_HANDLE_FILE_INFORMATION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public uint Attributes;
        public fixed uint Times[6];
        public uint Volume, SizeHigh, SizeLow, Links, NumberHigh, NumberLow;
    }

    public static bool TryGetKey(SafeFileHandle file, out FileKey key)
    {
        const int IdInformation = 18;
        Id id;
        if (GetFileInformationByHandleEx(file, IdInformation, &id, (uint)sizeof(Id)) && (id.Low | id.High) != 0)
        {
            key = new(id.Volume, new UInt128(id.High, id.Low));
            return true;
        }

        // (not every file system has numbers of 128 bits, and one that has not says so or answers 0)
        bool isKnown = GetFileInformationByHandle(file, out var information);
        key = new(information.Volume, ((ulong)information.NumberHigh << 32) | information.NumberLow);
        return isKnown;
    }

    /// <summary>Which file a path is of, or null where that cannot be told: some file systems have no numbers.</summary>
    /// <param name="follows">Whether what a link leads to is meant, and not the link.</param>
    public static FileKey? KeyOf(string path, bool follows)
    {
        using var file = Open(path, ReadAttributes, follows);
        return !file.IsInvalid && TryGetKey(file, out var key) && key.Number != 0 ? key : null;
    }

    /// <summary>
    /// Whether two paths are of one file, directory or link. Their names do not tell: one is taken for another in upper or
    /// lower case, and has a short form, and there may be links on the way to it.
    /// </summary>
    public static bool AreSame(string path, string other) =>
        KeyOf(path, follows: false) is { } key ? key == KeyOf(other, follows: false) : string.Equals(path, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The name of a file, a directory or a link as the directory has it that it is in, or as the path writes it where that
    /// cannot be told.
    /// </summary>
    public static string NameOf(string path)
    {
        const uint WithoutVolume = 4;
        using var file = Open(path, ReadAttributes, follows: false);
        char[] found = new char[32768];
        uint length = 0;
        if (!file.IsInvalid)
        {
            fixed (char* start = found)
            {
                length = GetFinalPathNameByHandle(file, start, (uint)found.Length, WithoutVolume);
            }
        }

        return Path.GetFileName(length > 0 && length < found.Length ? new string(found, 0, (int)length) : path);
    }

    /// <summary>
    /// The name of what is at a path as the directory has it, where it may be written there by the one that the file system
    /// makes for it (<c>LONGNA~1</c>). Null where nothing is there, or the directory does not tell. Nothing is opened for
    /// it, which somebody may not be allowed to do.
    /// </summary>
    public static string? LongNameOf(string path)
    {
        // (WIN32_FIND_DATA)
        const int NameAt = 44, NameLength = 260, Size = 592;
        byte* found = stackalloc byte[Size];
        nint search = FindFirstFile(Extended(path), found);
        if (search == -1)
        {
            return null;
        }

        FindClose(search);
        var name = new ReadOnlySpan<char>(found + NameAt, NameLength);
        return new string(name[..name.IndexOf('\0')]);
    }

    /// <summary>
    /// Takes away the name of a file, of a link or of an empty directory, also where it may not be written: that is no
    /// matter of the file's own on Linux. False where the file system cannot do this.
    /// </summary>
    public static bool Delete(string path)
    {
        const int DispositionInformation = 21;
        const uint Remove = 1, AsPosixHasIt = 2, IgnoreReadOnly = 0x10;

        // (that a file may not be written is an attribute, which nobody passes over who may not change it)
        using var file = Open(path, DeleteAccess | WriteAttributes, follows: false);
        uint information = Remove | AsPosixHasIt | IgnoreReadOnly;
        return !file.IsInvalid && SetFileInformationByHandle(file, DispositionInformation, &information, sizeof(uint));
    }

    private static SafeFileHandle Open(string path, uint access, bool follows)
    {
        const uint ShareAll = 7, OpenExisting = 3, Directories = 0x02000000, TheLinkItself = 0x00200000;
        return CreateFile(Extended(path), access, ShareAll, 0, OpenExisting, Directories | (follows ? 0 : TheLinkItself), 0);
    }

    /// <summary>A path that may be longer than the 260 characters which Windows takes otherwise.</summary>
    public static string Extended(string path) =>
        path.Length < 248 || path.StartsWith(AsItIs, StringComparison.Ordinal) ? path :
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC" + path[1..] : AsItIs + path;

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32", EntryPoint = "FindFirstFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFile(string path, void* found);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint search);

    [LibraryImport("kernel32", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* path, uint length, uint flags);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int kind, void* information, uint size);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out Information information);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, void* information, uint size);
}
