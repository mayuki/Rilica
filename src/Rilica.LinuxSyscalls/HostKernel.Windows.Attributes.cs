using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Rilica.Runtime.WindowsFiles;

namespace Rilica.LinuxSyscalls;

internal static unsafe partial class HostKernel
{
    private static partial class Windows
    {
        private const uint ReadAttributes = 0x80, WriteAttributes = 0x100, DeleteAccess = 0x10000;
        private const uint ShareAll = 7, OpenExisting = 3, Directories = 0x02000000, TheLinkItself = 0x00200000;

        public static long MakeDirectory(string path) => CreateDirectory(Extended(path), 0) ? 0 : LastError();

        /// <summary>Deletes a file where the file system cannot do that as Linux has it (<see cref="Rilica.Runtime.WindowsFiles.Delete"/>).</summary>
        public static long Delete(string path) => DeleteFile(Extended(path)) ? 0 : LastError();

        public static long RenameToNew(string from, string to) => MoveFile(Extended(from), Extended(to), 0) ? 0 : LastError();

        /// <summary>
        /// Whether a file is being deleted, by another thread or by another process: it has its name to the end of that, and Windows
        /// refuses all that is asked of it. (Of any other it tells the attributes, whoever may use it.)
        /// </summary>
        public static bool IsGoing(string path)
        {
            const int Denied = 5;
            return GetFileAttributes(Extended(path)) == uint.MaxValue && Marshal.GetLastPInvokeError() == Denied;
        }

        public static long Link(string path, string newPath, bool follows)
        {
            // (Windows gives a symbolic link itself the other name)
            string file = (follows ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName : null) ?? path;
            if (CreateHardLink(Extended(newPath), Extended(file), 0))
            {
                return 0;
            }

            // A directory has one name, and Linux does not say of it that the user may not do that
            long error = LastError();
            return error == -(long)LinuxErrno.Access && Directory.Exists(file) ? -(long)LinuxErrno.NotPermitted : error;
        }

        public static void SetMode(string path, int mode)
        {
            using var file = CreateFile(Extended(path), ReadAttributes | WriteAttributes, ShareAll, 0, OpenExisting, Directories, 0);
            SetModeOf(file, mode);
        }

        public static void SetMode(SafeFileHandle file, int mode)
        {
            using var other = ReOpenFile(file, ReadAttributes | WriteAttributes, ShareAll, 0);
            SetModeOf(other, mode);
        }

        private static void SetModeOf(SafeFileHandle file, int mode)
        {
            const int AnyoneMayWrite = 0x92;
            if (file.IsInvalid)
            {
                // (.NET itself has exceptions of other types for some of them, which tell a program nothing. To ask for the message
                // takes the last error away)
                int error = Marshal.GetHRForLastWin32Error();
                throw new IOException(Marshal.GetPInvokeErrorMessage(error & 0xffff), error);
            }

            // (what is in a directory has nothing to do with this attribute of it)
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                return;
            }

            // (no attribute at all would be to leave them as they are)
            attributes = (mode & AnyoneMayWrite) != 0 ? attributes & ~FileAttributes.ReadOnly : attributes | FileAttributes.ReadOnly;
            File.SetAttributes(file, attributes == 0 ? FileAttributes.Normal : attributes);
        }

        public static long SetTimes(string path, NewTime accessed, NewTime modified, bool follows)
        {
            using var file = CreateFile(Extended(path), WriteAttributes, ShareAll, 0, OpenExisting, Directories | (follows ? 0 : TheLinkItself), 0);
            return SetTimesOf(file, accessed, modified);
        }

        public static long SetTimes(SafeFileHandle file, NewTime accessed, NewTime modified)
        {
            using var other = ReOpenFile(file, WriteAttributes, ShareAll, 0);
            return SetTimesOf(other, accessed, modified);
        }

        private static long SetTimesOf(SafeFileHandle file, NewTime accessed, NewTime modified)
        {
            if (file.IsInvalid)
            {
                return LastError();
            }

            var now = DateTime.UtcNow;
            if (accessed.Nanoseconds != NewTime.Unchanged)
            {
                File.SetLastAccessTimeUtc(file, TimeOf(accessed, now));
            }

            if (modified.Nanoseconds != NewTime.Unchanged)
            {
                File.SetLastWriteTimeUtc(file, TimeOf(modified, now));
            }

            return 0;

            // (a time that Windows has none for throws, and the program is told that it is not valid)
            static DateTime TimeOf(NewTime time, DateTime now) =>
                time.Nanoseconds == NewTime.Now ? now : DateTime.UnixEpoch.AddSeconds(time.Seconds).AddTicks(time.Nanoseconds / 100);
        }

        [LibraryImport("kernel32", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CreateDirectory(string path, nint security);

        [LibraryImport("kernel32", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool MoveFile(string from, string to, uint flags);

        [LibraryImport("kernel32", EntryPoint = "GetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial uint GetFileAttributes(string path);

        [LibraryImport("kernel32", EntryPoint = "DeleteFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DeleteFile(string path);

        [LibraryImport("kernel32", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CreateHardLink(string newPath, string path, nint security);

        [LibraryImport("kernel32", SetLastError = true)]
        private static partial SafeFileHandle ReOpenFile(SafeFileHandle file, uint access, uint share, uint flags);
    }
}
