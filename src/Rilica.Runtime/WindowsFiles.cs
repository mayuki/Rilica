using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.Runtime;

/// <summary>Which file of Windows' a path or a handle is of, for the hosts of programs that look for that.</summary>
internal static unsafe partial class WindowsFiles
{
    /// <summary>Which file it is, whatever it is called.</summary>
    public readonly record struct FileKey(ulong Volume, UInt128 Number);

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
        const uint ReadAttributes = 0x80, ShareAll = 7, OpenExisting = 3, Directories = 0x02000000, TheLinkItself = 0x00200000;
        using var file = CreateFile(Extended(path), ReadAttributes, ShareAll, 0, OpenExisting, Directories | (follows ? 0 : TheLinkItself), 0);
        return !file.IsInvalid && TryGetKey(file, out var key) && key.Number != 0 ? key : null;
    }

    /// <summary>
    /// Whether two paths are of one file, directory or link. Their names do not tell: one is taken for another in upper or
    /// lower case, and has a short form, and there may be links on the way to it.
    /// </summary>
    public static bool AreSame(string path, string other) =>
        KeyOf(path, follows: false) is { } key ? key == KeyOf(other, follows: false) : string.Equals(path, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>A path that may be longer than the 260 characters which Windows takes otherwise.</summary>
    public static string Extended(string path) =>
        path.Length < 248 || path.StartsWith(AsItIs, StringComparison.Ordinal) ? path :
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC" + path[1..] : AsItIs + path;

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out Information information);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, void* information, uint size);
}
