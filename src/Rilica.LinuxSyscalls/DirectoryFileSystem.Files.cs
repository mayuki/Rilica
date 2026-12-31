using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// What a directory does as a layer of an OverlayFileSystem. (The host uses the files of one that is mounted itself by their paths.)
public sealed partial class DirectoryFileSystem
{
    /// <summary>The path for what is to be changed, or an error.</summary>
    private long FindToChange(ReadOnlySpan<string> names, out string path) =>
        Find(names, out path) is < 0 and var error ? error : _isReadOnly ? -(long)LinuxErrno.ReadOnly : 0;

    internal override long Open(ReadOnlySpan<string> names, FileMode mode, FileAccess access, int permissions, out OpenedFile? file)
    {
        file = null;
        bool changes = mode != FileMode.Open || access != FileAccess.Read, makes = mode == FileMode.CreateNew;
        long result = changes ? FindToChange(names, out string path) : Find(names, out path);
        if (result == 0)
        {
            result = OpenHandle(path, mode, access, permissions, out var handle);
            file = result == 0 ? new OpenedHandle(new SharedHandle(handle), access, path) : null;
            if (makes && file is not null)
            {
                HostKernel.CompleteMode(handle, permissions);
            }
        }

        return result;
    }

    private static long OpenHandle(string path, FileMode mode, FileAccess access, int permissions, out SafeFileHandle handle) =>
        HostKernel.OpensFiles
            ? HostKernel.Open(path, mode, access, append: false, nonBlocking: false, followsLink: false, permissions, out handle, takesTerminal: false)
            : HostKernel.OpenByRuntime(path, mode, access, out handle);

    internal override long Rename(ReadOnlySpan<string> from, ReadOnlySpan<string> to, bool replaces)
    {
        long result = FindToChange(from, out string path);
        if (result != 0 || (result = FindToChange(to, out string newPath)) != 0)
        {
            return result;
        }

        return OperatingSystem.IsWindows() && Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null ? -(long)HostDirectory.Rename(path, newPath, replaces)
            : replaces ? HostKernel.Rename(path, newPath) : HostKernel.RenameToNew(path, newPath);
    }

    internal override long Link(ReadOnlySpan<string> from, ReadOnlySpan<string> to)
    {
        long result = FindToChange(from, out string path);
        return result != 0 || (result = FindToChange(to, out string newPath)) != 0 ? result : HostKernel.Link(path, newPath, follows: false);
    }

    internal override long MakeSymbolicLink(ReadOnlySpan<string> names, string target)
    {
        long result = FindToChange(names, out string path);
        if (result != 0)
        {
            return result;
        }

        if (OperatingSystem.IsWindows())
        {
            string[] text = target.Split('/');
            if (text.Any(static name => name is not ("" or "." or "..") && WindowsPaths.IsNoName(name)))
            {
                return -(long)LinuxErrno.Invalid;
            }

            // (Windows has two kinds of links, for files and for directories)
            target = target.Replace('/', '\\');
            string from = target.StartsWith('\\') ? _hostPath : Path.GetDirectoryName(path)!;
            if (Directory.Exists(Path.GetFullPath(Path.Join(from, target))))
            {
                Directory.CreateSymbolicLink(path, target);
                return 0;
            }
        }

        File.CreateSymbolicLink(path, target);
        return 0;
    }

    internal override long SetMode(ReadOnlySpan<string> names, int mode)
    {
        long result = FindToChange(names, out string path);
        if (result == 0)
        {
            HostKernel.SetMode(path, mode);
        }

        return result;
    }

    internal override long SetOwner(ReadOnlySpan<string> names, uint user, uint group)
    {
        long result = FindToChange(names, out string path);
        return result != 0 || OperatingSystem.IsWindows() ? result : HostKernel.SetOwner(path, user, group, follows: false);
    }

    internal override long SetTimes(ReadOnlySpan<string> names, HostKernel.NewTime accessed, HostKernel.NewTime modified)
    {
        long result = FindToChange(names, out string path);
        return result != 0 ? result : HostKernel.SetTimes(path, accessed, modified, follows: false);
    }

    internal override long GetFileSystem(out HostKernel.FileSystemStatus status) => HostKernel.GetFileSystem(_hostPath, out status);

    /// <summary>What the system has open for one or more that read and write it at places of their own.</summary>
    private sealed class SharedHandle(SafeFileHandle handle)
    {
        private int _uses = 1;

        public SafeFileHandle Handle => handle;

        public SharedHandle Use()
        {
            Interlocked.Increment(ref _uses);
            return this;
        }

        public void EndUse()
        {
            if (Interlocked.Decrement(ref _uses) == 0)
            {
                handle.Dispose();
            }
        }
    }

    /// <summary>A file that somebody has open. Who has it knows what is one file, and keeps the locks.</summary>
    private sealed class OpenedHandle(SharedHandle shared, FileAccess access, string path) : OpenedFile
    {
        private int _isClosed;

        private SafeFileHandle Handle => shared.Handle;

        public override long GetLength() => RandomAccess.GetLength(Handle);

        public override long SetLength(long length)
        {
            RandomAccess.SetLength(Handle, length);
            HostKernel.FollowGrowth(Handle);
            return 0;
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers, long place) => HostKernel.TransferAt(Handle, buffers, place, write: false);

        /// <remarks>Whoever else writes behind the end is to be kept out by the caller.</remarks>
        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers, ref long place, bool appends)
        {
            place = appends ? RandomAccess.GetLength(Handle) : place;
            long result = HostKernel.TransferAt(Handle, buffers, place, write: true);
            HostKernel.FollowGrowth(Handle);
            return result;
        }

        public override long Allocate(int mode, long offset, long length) =>
            HostKernel.HasRangesOfFiles ? HostKernel.Allocate(Handle, mode, offset, length)
            : mode != 0 ? -(long)LinuxErrno.NotSupported
            : GetLength() >= offset + length ? 0 : SetLength(offset + length);

        public override long Synchronize()
        {
            RandomAccess.FlushToDisk(Handle);
            return 0;
        }

        public override long GetStatus(out HostKernel.FileStatus status) => LinuxSyscallHost.StatusOf(Handle, path, out status);

        public override long GetFileSystem(out HostKernel.FileSystemStatus status) => HostKernel.GetFileSystem(Handle, out status);

        public override long SetMode(int mode)
        {
            HostKernel.SetMode(Handle, mode);
            return 0;
        }

        public override long SetOwner(uint user, uint group) => OperatingSystem.IsWindows() ? 0 : HostKernel.SetOwner(Handle, user, group);

        public override long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified) => HostKernel.SetTimes(Handle, accessed, modified);

        public override bool IsOfSystem => true;

        public override long GetSystemFile(out SafeFileHandle handle)
        {
            handle = Handle;
            return 0;
        }

        public override (FileLocks OfRanges, FileLocks OfAll) Locks => throw new System.Diagnostics.UnreachableException();

        public override object Identity => throw new System.Diagnostics.UnreachableException();

        public override long OpenAgain(FileAccess asked, out OpenedFile? another)
        {
            another = null;
            if ((asked & ~access) == 0)
            {
                another = new OpenedHandle(shared.Use(), asked, path);
                return 0;
            }

            // (only Linux opens a file once more that may have another name by now)
            long result = OperatingSystem.IsLinux() ? HostKernel.OpenAgain(Handle, asked, append: false, out var handle) : OpenHandle(path, FileMode.Open, asked, 0, out handle);
            if (result != 0)
            {
                return result;
            }

            another = new OpenedHandle(new SharedHandle(handle), asked, path);
            if (!OperatingSystem.IsLinux() && !(GetStatus(out var own) == 0 && another.GetStatus(out var found) == 0
                && (own.DeviceMajor, own.DeviceMinor, own.Number) == (found.DeviceMajor, found.DeviceMinor, found.Number)))
            {
                // (another file has the name by now)
                another.Dispose();
                another = null;
                return -(long)LinuxErrno.NoEntry;
            }

            return 0;
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _isClosed, 1) == 0)
            {
                shared.EndUse();
            }
        }
    }
}
