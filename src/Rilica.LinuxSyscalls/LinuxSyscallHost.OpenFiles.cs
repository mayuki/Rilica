using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What the program has open of files: those of the operating system, and those of a file system that the application has given it.
public sealed partial class LinuxSyscallHost
{
    /// <summary>What the system tells of a file that it has open: 0, or an error.</summary>
    /// <param name="hostPath">What it was called when it was opened, for a system that does not number files.</param>
    internal static long StatusOf(SafeFileHandle file, string hostPath, out HostKernel.FileStatus status)
    {
        if (HostKernel.HasStatus)
        {
            return HostKernel.GetStatus(file, out status);
        }

        int permissions = OperatingSystem.IsWindows() ? 0x1a4 : (int)File.GetUnixFileMode(file);
        status = StatusOf(FileNumber(hostPath), permissions | ModeRegularFile, RandomAccess.GetLength(file), File.GetLastAccessTimeUtc(file), File.GetLastWriteTimeUtc(file));
        return 0;
    }

    /// <summary>A file, with a place in it that all descriptors of one open file have together.</summary>
    /// <param name="access">What the program may do with it.</param>
    private abstract class FileDescriptor(FileAccess access) : Descriptor
    {
        public bool CanRead { get; } = (access & FileAccess.Read) != 0;
        public bool CanWrite { get; } = (access & FileAccess.Write) != 0;

        /// <summary>Whether a read or a write may have to wait for somebody else: what has no place in it is a pipe among the files.</summary>
        public virtual bool MayWait => false;

        /// <summary>Of the flags of an open file, those that a program can change (<c>O_APPEND</c>, <c>O_NONBLOCK</c>).</summary>
        public abstract long GetFlags();

        /// <inheritdoc cref="GetFlags"/>
        public abstract long SetFlags(long flags);

        public abstract long Read(ReadOnlySpan<HostKernel.Buffer> buffers);

        public abstract long Write(ReadOnlySpan<HostKernel.Buffer> buffers);

        /// <summary>
        /// Reads or writes at a place of the call's own, and leaves the file's where it is. But what is opened to be written
        /// behind its end is written there, as Linux has it and POSIX has not.
        /// </summary>
        public abstract long TransferAt(ReadOnlySpan<HostKernel.Buffer> buffers, long place, bool write);

        /// <inheritdoc cref="HostKernel.Seek"/>
        public abstract long Seek(long offset, int from);

        public abstract long GetLength();

        public abstract long SetLength(long length);

        /// <summary>Whether <see cref="Allocate"/> and <see cref="WriteBack"/> know ranges of the file.</summary>
        public abstract bool HasRanges { get; }

        public abstract long Allocate(int mode, long offset, long length);

        public abstract long WriteBack(long offset, long length, uint flags);

        public abstract long Synchronize();

        public abstract long GetStatus(out HostKernel.FileStatus status);

        public abstract long GetFileSystem(out HostKernel.FileSystemStatus status);

        public abstract long SetMode(int mode);

        public abstract long SetOwner(uint user, uint group);

        public abstract long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified);

        /// <summary>Whether there are locks to be had. Otherwise the program gets every one that it asks for.</summary>
        public virtual bool HasLocks => true;

        /// <inheritdoc cref="HostKernel.Lock"/>
        public abstract long Lock(int command, ref HostKernel.FileLock range, int program);

        /// <inheritdoc cref="HostKernel.LockWhole"/>
        public abstract long LockWhole(int operation);

        /// <inheritdoc cref="HostKernel.EndLocks(SafeFileHandle, bool, int)"/>
        public abstract void EndLocks(bool staysOpen, int program);

        /// <summary>Maps a part of the file into the program's memory: where, or an error.</summary>
        public abstract long Map(ProgramMemory memory, long length, int protection, bool shared, long offset);

        /// <summary>What another program, which is a process of the system's, has the file by: 0, or an error. It is closed with this.</summary>
        public abstract long GetHandleForOthers(out SafeFileHandle handle);

        public abstract bool IsOfSameFile(FileDescriptor other);
    }

    /// <summary>A file of the system's. Its place, and whether it is written behind its end, are the system's to keep, for all that have it open.</summary>
    /// <param name="handle">The system's descriptor.</param>
    /// <param name="hostPath">What the file was called when it was opened.</param>
    /// <param name="standard">What the host's caller has the file as, where it is a standard stream of the process's, or null.</param>
    /// <param name="staysAsItIs">Whether it is in a <see cref="DirectoryFileSystem"/> that can only be read, which the system does not know.</param>
    private sealed class SystemFile(
        SafeFileHandle handle, FileAccess access, string hostPath, Stream? standard = null, bool staysAsItIs = false) : FileDescriptor(access)
    {
        /// <summary>Whether the file is written behind its end, where the system does not know (<see cref="HostKernel.HasFileFlags"/>).</summary>
        private bool _appends;

        public SafeFileHandle Handle { get; } = handle;
        public string HostPath { get; } = hostPath;
        public Stream? StandardStream { get; } = standard;
        public bool StaysAsItIs { get; } = staysAsItIs;
        public override bool StaysOpen => StandardStream is not null;

        public override bool MayWait => _mayWait ??= HostKernel.Seek(Handle, 0, HostKernel.FromHere) < 0;

        private bool? _mayWait;

        public override long GetFlags()
        {
            if (!HostKernel.HasFileFlags)
            {
                return _appends ? OpenAppend : 0;
            }

            long result = HostKernel.GetFileFlags(Handle, out bool append, out bool nonBlocking);
            return result < 0 ? result : (append ? OpenAppend : 0) | (nonBlocking ? OpenNonBlocking : 0);
        }

        public override long SetFlags(long flags)
        {
            _appends = (flags & OpenAppend) != 0;
            return HostKernel.HasFileFlags ? HostKernel.SetFileFlags(Handle, _appends, (flags & OpenNonBlocking) != 0) : 0;
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers) => HostKernel.ReadFile(Handle, buffers);

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            long result = HostKernel.WriteFile(Handle, buffers, _appends);
            HostKernel.FollowGrowth(Handle);
            return result;
        }

        public override long TransferAt(ReadOnlySpan<HostKernel.Buffer> buffers, long place, bool write)
        {
            long result = write && !HostKernel.AppendsAtAnyPlace && GetFlags() is >= 0 and var flags && (flags & OpenAppend) != 0
                ? HostKernel.WriteBehindEnd(Handle, buffers)
                : HostKernel.TransferAt(Handle, buffers, place, write);
            if (write)
            {
                HostKernel.FollowGrowth(Handle);
            }

            return result;
        }

        public override long Seek(long offset, int from) => HostKernel.Seek(Handle, offset, from);

        public override long GetLength() => RandomAccess.GetLength(Handle);

        public override long SetLength(long length)
        {
            RandomAccess.SetLength(Handle, length);
            HostKernel.FollowGrowth(Handle);
            return 0;
        }

        public override bool HasRanges => HostKernel.HasRangesOfFiles;

        public override long Allocate(int mode, long offset, long length) => HostKernel.Allocate(Handle, mode, offset, length);

        public override long WriteBack(long offset, long length, uint flags) => HostKernel.WriteBack(Handle, offset, length, flags);

        public override long Synchronize()
        {
            RandomAccess.FlushToDisk(Handle);
            return 0;
        }

        public override long GetStatus(out HostKernel.FileStatus status) => StatusOf(Handle, HostPath, out status);

        public override long GetFileSystem(out HostKernel.FileSystemStatus status) => HostKernel.GetFileSystem(Handle, out status);

        public override long SetMode(int mode)
        {
            if (StaysAsItIs)
            {
                return Error(LinuxErrno.ReadOnly);
            }

            HostKernel.SetMode(Handle, mode);
            return 0;
        }

        public override long SetOwner(uint user, uint group) => StaysAsItIs ? Error(LinuxErrno.ReadOnly) : HostKernel.SetOwner(Handle, user, group);

        public override long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified) =>
            StaysAsItIs ? Error(LinuxErrno.ReadOnly) : HostKernel.SetTimes(Handle, accessed, modified);

        public override bool HasLocks => HostKernel.HasLocks;

        public override long Lock(int command, ref HostKernel.FileLock range, int program) => HostKernel.Lock(Handle, command, ref range, program);

        public override long LockWhole(int operation) => HostKernel.HasLocks ? HostKernel.LockWhole(Handle, operation) : 0;

        public override void EndLocks(bool staysOpen, int program) => HostKernel.EndLocks(Handle, staysOpen, program);

        public override long Map(ProgramMemory memory, long length, int protection, bool shared, long offset) =>
            memory.MapFile(Handle, length, protection, shared, offset);

        public override long GetHandleForOthers(out SafeFileHandle handle)
        {
            handle = Handle;
            return 0;
        }

        public override bool IsOfSameFile(FileDescriptor other) => other is SystemFile file && HostKernel.AreOfOneFile(Handle, file.Handle);

        public override void Dispose() => Handle.Dispose();
    }

    /// <summary>
    /// A file of a <see cref="ProgramFileSystem"/> that is none of the system's. Its place, and whether it is written behind its end, are kept
    /// here, until a process of the system's has the file too.
    /// </summary>
    /// <param name="parts">The names from the program's root down that it was opened by.</param>
    /// <param name="flags">What it was opened with.</param>
    private sealed class ContentFile(LinuxSyscallHost host, OpenedFile file, string[] parts, FileAccess access, long flags) : FileDescriptor(access)
    {
        /// <summary>For the place, which moves on with each read and write: two threads do not read the same.</summary>
        private readonly Lock _lock = new();
        private long _place;
        private bool _appends = (flags & OpenAppend) != 0, _isNonBlocking = (flags & OpenNonBlocking) != 0;

        /// <summary>
        /// The same file as the system has it open for a process that was given it, or null. The place and the flags are the system's then, which
        /// both go by.
        /// </summary>
        private SystemFile? _given;

        private readonly FileAccess _access = access;

        /// <summary>
        /// What Linux has a link to the descriptor say (<c>/proc/self/fd/5</c>): the path that it was opened by, and that the file is gone where that leads
        /// to another one by now, or to none.
        /// </summary>
        public string Path =>
            "/" + string.Join('/', parts) + (host.IsElsewhere(host.HostPathOf(parts), out var files, out string[] names)
                && files.GetStatus(names, out var found) == 0 && file.GetStatus(out var own) == 0
                && (found.DeviceMajor, found.DeviceMinor, found.Number) == (own.DeviceMajor, own.DeviceMinor, own.Number) ? "" : " (deleted)");

        /// <summary>Whether a transfer would go beyond the last place that a file can have.</summary>
        private static bool GoesTooFar(ReadOnlySpan<HostKernel.Buffer> buffers, long place)
        {
            foreach (var buffer in buffers)
            {
                if ((long)buffer.Length > long.MaxValue - place)
                {
                    return true;
                }

                place += (long)buffer.Length;
            }

            return false;
        }

        public override long GetFlags()
        {
            lock (_lock)
            {
                return _given?.GetFlags() ?? (_appends ? OpenAppend : 0) | (_isNonBlocking ? OpenNonBlocking : 0);
            }
        }

        public override long SetFlags(long flags)
        {
            lock (_lock)
            {
                (_appends, _isNonBlocking) = ((flags & OpenAppend) != 0, (flags & OpenNonBlocking) != 0);
                return _given?.SetFlags(flags) ?? 0;
            }
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            lock (_lock)
            {
                if (_given is not null)
                {
                    return _given.Read(buffers);
                }

                long result = GoesTooFar(buffers, _place) ? Error(LinuxErrno.Invalid) : file.Read(buffers, _place);
                _place += Math.Max(result, 0);
                return result;
            }
        }

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            lock (_lock)
            {
                if (_given is not null)
                {
                    return _given.Write(buffers);
                }

                long place = _place, result = GoesTooFar(buffers, place) ? Error(LinuxErrno.Invalid) : file.Write(buffers, ref place, _appends);
                if (result > 0)
                {
                    _place = place + result;
                }

                return result;
            }
        }

        public override long TransferAt(ReadOnlySpan<HostKernel.Buffer> buffers, long place, bool write) =>
            place < 0 || GoesTooFar(buffers, place) ? Error(LinuxErrno.Invalid) : write ? file.Write(buffers, ref place, (GetFlags() & OpenAppend) != 0) : file.Read(buffers, place);

        public override long Seek(long offset, int from)
        {
            lock (_lock)
            {
                if (_given is not null)
                {
                    return _given.Seek(offset, from);
                }

                long start = from switch { HostKernel.FromStart => 0, HostKernel.FromHere => _place, _ => file.GetLength() };
                return start < 0 ? start
                    : offset < -start ? Error(LinuxErrno.Invalid)
                    : offset > long.MaxValue - start ? Error(LinuxErrno.Overflow)
                    : _place = start + offset;
            }
        }

        public override long GetLength() => file.GetLength();

        public override long SetLength(long length) => file.SetLength(length);

        public override bool HasRanges => true;

        public override long Allocate(int mode, long offset, long length) =>
            !CanWrite ? Error(LinuxErrno.BadDescriptor)
            : offset > long.MaxValue - length ? Error(LinuxErrno.FileTooLarge)
            : file.Allocate(mode, offset, length);

        public override long WriteBack(long offset, long length, uint flags) => 0;

        public override long Synchronize() => file.Synchronize();

        public override long GetStatus(out HostKernel.FileStatus status) => file.GetStatus(out status);

        public override long GetFileSystem(out HostKernel.FileSystemStatus status) => file.GetFileSystem(out status);

        public override long SetMode(int mode) => host.RefuseChangeOf(file) is < 0 and var error ? error : file.SetMode(mode);

        public override long SetOwner(uint user, uint group) =>
            host.RefuseOwner(user, group) is < 0 and var error ? error : file.SetOwner(user, group);

        public override long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified) =>
            !(CanWrite && accessed.Nanoseconds == HostKernel.NewTime.Now && modified.Nanoseconds == HostKernel.NewTime.Now)
            && host.RefuseChangeOf(file) is < 0 and var error ? error : file.SetTimes(accessed, modified);

        public override long Lock(int command, ref HostKernel.FileLock range, int program) =>
            file.Locks.OfRanges.Ask(command, ref range, this, _access, Seek(0, HostKernel.FromHere), file.GetLength(), program);

        public override long LockWhole(int operation) => file.Locks.OfAll.AskWhole(operation, this);

        public override void EndLocks(bool staysOpen, int program) => file.Locks.OfRanges.EndOfProgram(program);

        /// <remarks>
        /// Pages that only the program has are a copy of what is not the system's. So what is written to the file later is not seen in them, which a program
        /// cannot count on by POSIX. All others are the system's, of a file of its own that has the contents from then on. A file that stays as it is needs
        /// none: so C libraries have the files of time zones (<see cref="TimeZoneFileSystem"/>), also where the system maps no files.
        /// </remarks>
        public override unsafe long Map(ProgramMemory memory, long length, int protection, bool shared, long offset)
        {
            if (!CanRead)
            {
                return Error(LinuxErrno.Access);
            }

            if ((shared && !file.StaysAsItIs) || file.IsOfSystem)
            {
                return OpenForSystem(out var handle, out bool isOwn) is < 0 and var error ? error : MapFile(handle, isOwn);
            }

            long whole = file.GetLength();
            if (whole < 0)
            {
                return whole;
            }

            if (memory.MapCopy(length) is not { } start)
            {
                return Error(LinuxErrno.NoMemory);
            }

            long count = Math.Clamp(whole - offset, 0, length);
            for (long read = 0; read < count;)
            {
                int size = (int)Math.Min(count - read, MaximumTransfer);
                long result = file.Read([new HostKernel.Buffer(memory.PointerTo(start + read, size, writes: true), (nuint)size)], offset + read);
                if (result < 0)
                {
                    // (Linux tells of it only as the page is used, by a signal)
                    memory.Unmap(start, start + length);
                    return result == Error(LinuxErrno.NotSeekable) ? Error(LinuxErrno.NoDevice) : result;
                }

                if (result == 0)
                {
                    break;
                }

                read += result;
            }

            return start;

            long MapFile(SafeFileHandle handle, bool isOwn)
            {
                try
                {
                    return memory.MapFile(handle, length, protection, shared, offset);
                }
                finally
                {
                    if (isOwn)
                    {
                        handle.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// The file as the system has it. Where the program may not write it, it is open for reading alone, as far as the system can open
        /// it again: the pages cannot be made such as can be written later (<c>mprotect</c>).
        /// </summary>
        private long OpenForSystem(out SafeFileHandle handle, out bool isOwn)
        {
            isOwn = false;
            long result = file.GetSystemFile(out handle);
            if (result < 0 || CanWrite || !OperatingSystem.IsLinux())
            {
                return result;
            }

            isOwn = true;
            return HostKernel.OpenAgain(handle, FileAccess.Read, append: false, out handle);
        }

        public override long GetHandleForOthers(out SafeFileHandle handle)
        {
            lock (_lock)
            {
                if (_given is null)
                {
                    long result = file.GetSystemFile(out handle);
                    if (result < 0)
                    {
                        return result;
                    }

                    if (OperatingSystem.IsLinux())
                    {
                        result = HostKernel.OpenAgain(handle, _access, _appends, out handle);
                        if (result < 0)
                        {
                            return result;
                        }
                    }
                    else
                    {
                        // (what has no name is open once there: all that have it from here on go by one place)
                        host.LogOnce("a file in memory that another program has is read and written at one place by all who have it open");
                        HostKernel.SetFileFlags(handle, _appends, nonBlocking: false);
                        handle = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
                    }

                    HostKernel.Seek(handle, _place, HostKernel.FromStart);
                    _given = new SystemFile(handle, _access, hostPath: "");
                }

                handle = _given.Handle;
                return 0;
            }
        }

        /// <summary>The same file, open once more, as a path of the descriptor has it (<c>/proc/self/fd/5</c>).</summary>
        public long OpenAgain(FileAccess access, long flags, out Descriptor? opened)
        {
            opened = null;
            bool truncates = (flags & OpenTruncate) != 0;
            if (host.Refuse(file, truncates ? access | FileAccess.Write : access) is < 0 and var error)
            {
                return error;
            }

            // (what is in a lower layer of an overlay is copied before it is emptied)
            long result = file.OpenAgain(truncates ? access | FileAccess.Write : access, out var another);
            if (result < 0)
            {
                return result;
            }

            opened = new ContentFile(host, another!, parts, access, flags);
            return truncates ? another!.SetLength(0) : 0;
        }

        public override bool IsOfSameFile(FileDescriptor other) => other is ContentFile content && content.Identity == Identity;

        private object Identity => file.Identity;

        public override void Dispose()
        {
            var (ofRanges, ofAll) = file.Locks;
            ofRanges.EndOfFile(this);
            ofAll.EndOfFile(this);
            _given?.Dispose();
            file.Dispose();
        }
    }
}
