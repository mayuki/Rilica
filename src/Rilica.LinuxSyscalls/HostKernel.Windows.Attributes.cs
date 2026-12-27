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

        /// <summary>
        /// Takes away the name of a file or of a link, also where the file may not be written: that is no matter of the
        /// file's own on Linux. False where the file system cannot do this.
        /// </summary>
        public static bool Delete(string path)
        {
            const int DispositionInformation = 21;
            const uint Remove = 1, AsPosixHasIt = 2, IgnoreReadOnly = 0x10;

            // (that a file may not be written is an attribute, which nobody passes over who may not change it)
            using var file = CreateFile(Extended(path), DeleteAccess | WriteAttributes, ShareAll, 0, OpenExisting, Directories | TheLinkItself, 0);
            uint information = Remove | AsPosixHasIt | IgnoreReadOnly;
            return !file.IsInvalid && SetFileInformation(file, DispositionInformation, &information, sizeof(uint));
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
                Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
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

        [LibraryImport("kernel32", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CreateHardLink(string newPath, string path, nint security);

        [LibraryImport("kernel32", SetLastError = true)]
        private static partial SafeFileHandle ReOpenFile(SafeFileHandle file, uint access, uint share, uint flags);
    }
}
