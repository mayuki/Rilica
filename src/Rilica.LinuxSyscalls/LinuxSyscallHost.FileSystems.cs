using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What a program asks of a file system beside opening, reading and writing: how much room there is, what is neither a file nor
// a directory, a file without a name, a copy, and to have kept what was written.
public sealed partial class LinuxSyscallHost
{
    /// <summary>Tells how large the file system is that a path is on, and what is free of it (<c>statfs</c>).</summary>
    private long GetFileSystem(long path, long buffer)
    {
        var errno = Resolve(CurrentDirectoryDescriptor, path, out _, out string hostPath);
        return errno != LinuxErrno.None ? Error(errno) : GetFileSystem(hostPath, buffer);
    }

    private long GetFileSystem(string hostPath, long buffer)
    {
        if (IsDevice(hostPath) && DescriptorAt(hostPath) is { } number)
        {
            return Find(number) is null ? Error(LinuxErrno.NoEntry) : GetFileSystemOfDescriptor(number, buffer);
        }

        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            return files.GetStatus(names, out _) is < 0 and var missing ? missing
                : files.GetFileSystem(out var told) is < 0 and var error ? error : WriteFileSystem(buffer, in told);
        }

        if (IsOfTheProgramAlone(hostPath) || IsDevice(hostPath))
        {
            return WriteFileSystem(buffer, HostKernel.FileSystemStatus.Empty(HostKernel.FileSystemStatus.Memory));
        }

        long result = HostKernel.GetFileSystem(hostPath, out var status);
        return result == Error(LinuxErrno.NoEntry) ? Error(MissingEntry(hostPath)) : result < 0 ? result : WriteFileSystem(buffer, in status);
    }

    private long GetFileSystemOfDescriptor(long descriptor, long buffer)
    {
        const long Pipes = HostKernel.FileSystemStatus.Pipes;
        var open = Find(descriptor);
        switch (open)
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case DirectoryDescriptor directory:
                return GetFileSystem(HostPathOf(directory.Parts), buffer);

            // (a pipe among the files is on a file system as they are)
            case FileDescriptor file when !(HasDrives && file is SystemFile { HostPath: var path } && WindowsPaths.IsNull(path)):
                long result = file.GetFileSystem(out var status);
                return result < 0 ? result : WriteFileSystem(buffer, in status);

            // What is no file is on one of the kernel's own, which has no room
            default:
                return WriteFileSystem(buffer, HostKernel.FileSystemStatus.Empty(open switch
                {
                    FileDescriptor => HostKernel.FileSystemStatus.Memory,
                    StreamDescriptor { IsTerminal: true } or SystemDescriptor { Kind: SystemKind.Terminal } => HostKernel.FileSystemStatus.Terminals,
                    StreamDescriptor or SystemDescriptor { Kind: SystemKind.Pipe } => Pipes,
                    SystemDescriptor { Kind: SystemKind.Socket } => HostKernel.FileSystemStatus.Sockets,
                    _ => HostKernel.FileSystemStatus.Anonymous,
                }));
        }
    }

    private long WriteFileSystem(long buffer, in HostKernel.FileSystemStatus status)
    {
        MemoryMarshal.Write(_memory.GetWritableSpan(buffer, Marshal.SizeOf<HostKernel.FileSystemStatus>()), in status);
        return 0;
    }

    /// <summary>Goes to the directory that a descriptor is of (<c>fchdir</c>), wherever that is called for by now.</summary>
    private long ChangeDirectoryTo(long descriptor)
    {
        if (Find(descriptor) is null)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (DirectoryOf((int)descriptor) is not { } parts)
        {
            return Error(LinuxErrno.NotDirectory);
        }

        // (a descriptor has the directory's names here. Linux has the directory itself, and goes also to one that was removed)
        if (!IsDirectory(HostPathOf(parts)))
        {
            return Error(LinuxErrno.NoEntry);
        }

        lock (_lock)
        {
            _currentDirectory = parts;
        }

        return 0;
    }

    /// <summary>
    /// Makes a pipe that has a name, or an empty file (<c>mknod</c>, and <c>mkfifo</c> by it). Devices are made by a user that may
    /// do anything, and by no program here. Windows has no such pipes among its files.
    /// </summary>
    private long MakeNode(long directory, long path, long mode)
    {
        const int ModeBlockDevice = 0x6000, ModeSocket = 0xc000;
        int kind = (int)mode & ModeKind;
        if (kind is not (0 or ModeRegularFile or ModeFifo or ModeDirectory or ModeCharacterDevice or ModeBlockDevice or ModeSocket))
        {
            return Error(LinuxErrno.Invalid);
        }

        var errno = ResolveName(directory, path, out string[] parts, out string hostPath, out var end);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            return end == PathEnd.Name ? MakeNodeElsewhere(files, names, kind, mode)
                : RefuseNew(files, names) is not 0 and var refusal ? refusal : Error(LinuxErrno.NoEntry);
        }

        using var name = Use(hostPath);
        if (Path.Exists(hostPath) || IsOfTheProgramAlone(hostPath) || IsDevice(hostPath))
        {
            return Error(LinuxErrno.Exists);
        }

        if (end != PathEnd.Name || !Directory.Exists(Path.GetDirectoryName(hostPath)))
        {
            return Error(MissingEntry(hostPath));
        }

        if (IsReadOnly(parts))
        {
            return Error(LinuxErrno.ReadOnly);
        }

        if (kind is not (0 or ModeRegularFile) && !(kind == ModeFifo && HostKernel.HasNamedPipes))
        {
            return Error(LinuxErrno.NotPermitted);
        }

        int permissions = ModeOfNew(mode, out bool hasMask);
        if (kind != ModeFifo)
        {
            long made = Open(
                new FileToOpen(
                    hostPath, FileMode.CreateNew, FileAccess.Write, Appends: false, IsNonBlocking: false, FollowsLink: true, permissions, IsCompleted: hasMask),
                out var file);
            file?.Dispose();
            return made;
        }

        long result = HostKernel.MakeNamedPipe(hostPath, permissions);
        if (result == 0 && hasMask)
        {
            HostKernel.CompleteMode(hostPath, permissions);
        }

        return result;
    }

    /// <summary>Makes a file that has no name and is gone with its last descriptor (<c>memfd_create</c>).</summary>
    private long MakeFileInMemory(long name, uint flags)
    {
        const uint IsClosedOnExecute = 1, MayBeSealed = 2;
        const int LongestName = 249;
        string text = _memory.ReadCString(name, LongestName + 2);
        if (Encoding.UTF8.GetByteCount(text) > LongestName || (!HostKernel.HasFilesInMemory && (flags & ~(IsClosedOnExecute | MayBeSealed)) != 0))
        {
            return Error(LinuxErrno.Invalid);
        }

        SafeFileHandle file;
        if (!HostKernel.HasFilesInMemory)
        {
            file = HostKernel.OpenNameless([]);
            if (!OperatingSystem.IsWindows())
            {
                // (Linux takes nothing from it by a mask)
                const int Everything = 0x1ff;
                HostKernel.SetMode(file, Everything);
            }
        }
        else if (HostKernel.MakeFileInMemory(text, flags, out file) is < 0 and var error)
        {
            return error;
        }

        lock (_lock)
        {
            return Allocate(new SystemFile(file, FileAccess.ReadWrite, hostPath: ""), (flags & IsClosedOnExecute) != 0);
        }
    }

    /// <summary>
    /// Copies from one file to another (<c>copy_file_range</c>): from and to the places that the program gives, which move on,
    /// or without them the files' own.
    /// </summary>
    private long CopyRange(long from, long at, long to, long atOther, long count, long flags)
    {
        var (source, target) = (Find(from), Find(to));
        if (source is null || target is null)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (flags != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        long? place = PlaceAt(at), other = PlaceAt(atOther);
        if (source is DirectoryDescriptor || target is DirectoryDescriptor)
        {
            return Error(LinuxErrno.IsDirectory);
        }

        if (source is not FileDescriptor { MayWait: false } read || target is not FileDescriptor { MayWait: false } written
            || source is DeviceFile || target is DeviceFile)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (!read.CanRead || !written.CanWrite || (written.GetFlags() & OpenAppend) != 0)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (count < 0 || place < 0 || other < 0 || other > long.MaxValue - count)
        {
            return Error(LinuxErrno.Overflow);
        }

        count = Math.Min(count, MaximumTransfer);
        long copied = (read is SystemFile one && written is SystemFile another ? HostKernel.Copy(one.Handle, ref place, another.Handle, ref other, count) : null)
            ?? CopyHere(read, ref place, written, ref other, count);
        if (copied > 0)
        {
            WritePlace(at, place);
            WritePlace(atOther, other);
        }

        return copied;

        // (the program's pointer comes first, so that nothing is copied where it is a wrong one)
        long? PlaceAt(long address) => address == 0 ? null : BinaryPrimitives.ReadInt64LittleEndian(_memory.GetWritableSpan(address, sizeof(long)));

        void WritePlace(long address, long? value)
        {
            if (value is { } moved)
            {
                _memory.WriteInt64(address, moved);
            }
        }
    }

    /// <inheritdoc cref="HostKernel.Copy"/>
    private long CopyHere(FileDescriptor source, ref long? from, FileDescriptor target, ref long? to, long count)
    {
        long begin = from ?? source.Seek(0, HostKernel.FromHere), other = to ?? target.Seek(0, HostKernel.FromHere);
        long length = source.GetLength();
        if (length < 0)
        {
            return length;
        }

        count = Math.Clamp(length - begin, 0, count);
        if (begin < other + count && other < begin + count && source.IsOfSameFile(target))
        {
            return Error(LinuxErrno.Invalid);
        }

        long copied = CopyBytes(source, begin, count, target, other);
        if (copied > 0)
        {
            MoveOn(source, ref from, begin);
            MoveOn(target, ref to, other);
        }

        return copied;

        void MoveOn(FileDescriptor file, ref long? place, long before)
        {
            if (place is null)
            {
                file.Seek(before + copied, HostKernel.FromStart);
            }
            else
            {
                place = before + copied;
            }
        }
    }

    /// <summary>What a program says that it will read of a file (<c>readahead</c>), which the system finds out by itself.</summary>
    private long ReadAhead(long descriptor) => Find(descriptor) switch
    {
        null or FileDescriptor { CanRead: false } => Error(LinuxErrno.BadDescriptor),
        FileDescriptor { MayWait: false } => 0,
        _ => Error(LinuxErrno.Invalid),
    };

    /// <summary>
    /// Has what was written go to where the files are kept (<c>sync</c>): all that any process wrote, where the program is a part
    /// of this one or all of it, and else what it has open itself.
    /// </summary>
    private long SynchronizeFiles()
    {
        if (HasSurroundings && HostKernel.SynchronizeAll())
        {
            return 0;
        }

        FileDescriptor[] files;
        lock (_lock)
        {
            files = [.. _descriptors.OfType<FileDescriptor>().Where(static file => file.CanWrite).Distinct()];
        }

        foreach (var file in files)
        {
            try
            {
                file.Synchronize();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // (another thread has closed it by now, or the disk is broken: nobody is told of either by this call)
            }
        }

        return 0;
    }

    private long SynchronizeFileSystem(long descriptor) => Find(descriptor) switch
    {
        null => Error(LinuxErrno.BadDescriptor),
        SystemFile file when HostKernel.SynchronizeFileSystem(file.Handle) is { } result => result,
        _ => SynchronizeFiles(),
    };
}
