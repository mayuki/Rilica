using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What is in the files.
public sealed unsafe partial class MemoryFileSystem
{
    private const int ModeOfProgram = 0x1ed;

    /// <summary>
    /// What a program reads of a file that is one: the beginning of a file of Linux's for this processor (<c>ELF</c>), by which some tell programs
    /// from other files. It says that nothing of it is to be loaded, and so a system that is to start it finds an error.
    /// </summary>
    private static byte[] HeaderOfProgram =>
    [
        0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, // 64 bits, little-endian
        2, 0, 183, 0, 1, 0, 0, 0, // ET_EXEC, EM_AARCH64
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 64, 0, 56, 0, 0, 0, 64, 0, 0, 0, 0, 0,
    ];

    /// <summary>
    /// A file. What is in it is in pieces of one size, so that one that grows is not copied again and again. The first is only as
    /// large as it has to be, since most files are small, and one that nothing was written to is a hole and is not there.
    /// </summary>
    /// <param name="program">What is started by it, or null for a file that only has something in it.</param>
    private sealed class FileNode(long number, int permissions, HostedProgram? program = null) : Node(number, permissions)
    {
        private const int PieceSize = 1 << 17, LeastSize = 1 << 8;

        /// <summary>What a file cannot go beyond: the table of its pieces would take more than what is in it.</summary>
        private const long MaximumLength = 1L << 42;

        /// <summary>For what is in the file. It is taken after the file system's, if both are.</summary>
        private readonly Lock _lock = new();

        /// <summary>What is behind the end of the file, or the end of a piece, is zero.</summary>
        private byte[]?[] _pieces = program is null ? [] : [HeaderOfProgram];
        private long _length = program is null ? 0 : HeaderOfProgram.Length;

        /// <summary>What has the contents in place of the pieces, once a program or a process has to have them from the system.</summary>
        private SafeFileHandle? _system;

        /// <summary>By how many the file is open.</summary>
        private int _uses;

        public FileLocks OfRanges => field ?? Interlocked.CompareExchange(ref field, new(), null) ?? field;
        public FileLocks OfAll => field ?? Interlocked.CompareExchange(ref field, new(), null) ?? field;

        public override int Kind => ModeRegularFile;

        public HostedProgram? Program => program;

        public override (long Size, long Blocks) Size
        {
            get
            {
                const long SectorsOfPage = ProgramMemory.PageSize / 512;
                lock (_lock)
                {
                    if (_system is not null)
                    {
                        long length = RandomAccess.GetLength(_system);
                        return (length, ProgramMemory.PageUp(length) / 512);
                    }

                    long blocks = 0;
                    for (int i = 0; i < _pieces.Length; i++)
                    {
                        // (a piece that the file ends in is counted up to there)
                        long inFile = Math.Min(_length - ((long)i * PieceSize), _pieces[i]?.Length ?? 0);
                        blocks += (Math.Max(inFile, 0) + ProgramMemory.PageSize - 1) / ProgramMemory.PageSize * SectorsOfPage;
                    }

                    return (_length, blocks);
                }
            }
        }

        public void Use() => Interlocked.Increment(ref _uses);

        public void EndUse()
        {
            Interlocked.Decrement(ref _uses);
            EndIfUnused();
        }

        /// <summary>Gives back what the system has of the file, once that has no name and nobody has it open.</summary>
        public void EndIfUnused()
        {
            if (Links == 0 && Volatile.Read(ref _uses) == 0)
            {
                lock (_lock)
                {
                    _system?.Dispose();
                }
            }
        }

        public long Read(ReadOnlySpan<HostKernel.Buffer> buffers, long place)
        {
            lock (_lock)
            {
                if (_system is not null)
                {
                    return HostKernel.TransferAt(_system, buffers, place, write: false);
                }

                long total = 0;
                foreach (var buffer in buffers)
                {
                    long count = Math.Clamp(_length - place, 0, (long)buffer.Length);
                    for (long read = 0; read < count;)
                    {
                        var (index, start) = Math.DivRem(place, PieceSize);
                        var target = new Span<byte>((byte*)buffer.Start + read, (int)Math.Min(count - read, PieceSize - start));
                        byte[]? piece = index < _pieces.Length ? _pieces[index] : null;
                        int there = (int)Math.Clamp((piece?.Length ?? 0) - start, 0, target.Length);
                        piece.AsSpan((int)Math.Min(start, piece?.Length ?? 0), there).CopyTo(target);
                        target[there..].Clear();
                        read += target.Length;
                        place += target.Length;
                    }

                    total += count;
                    if (count < (long)buffer.Length)
                    {
                        break;
                    }
                }

                return total;
            }
        }

        public long Write(ReadOnlySpan<HostKernel.Buffer> buffers, ref long place, bool appends)
        {
            lock (_lock)
            {
                if (appends)
                {
                    place = _system is null ? _length : RandomAccess.GetLength(_system);
                }

                if (_system is not null)
                {
                    long result = HostKernel.TransferAt(_system, buffers, place, write: true);
                    HostKernel.FollowGrowth(_system);
                    return result;
                }

                long total = 0;
                foreach (var buffer in buffers)
                {
                    for (long written = 0; written < (long)buffer.Length;)
                    {
                        long at = place + total;
                        var (index, start) = Math.DivRem(at, PieceSize);
                        if (at >= MaximumLength)
                        {
                            return total > 0 ? total : Answer(LinuxErrno.FileTooLarge);
                        }

                        int count = (int)Math.Min(Math.Min((long)buffer.Length - written, PieceSize - start), MaximumLength - at);
                        try
                        {
                            var source = new ReadOnlySpan<byte>((byte*)buffer.Start + written, count);
                            source.CopyTo(PieceAt((int)index, (int)start + count).AsSpan((int)start));
                        }
                        catch (OutOfMemoryException)
                        {
                            return total > 0 ? total : Answer(LinuxErrno.NoSpace);
                        }

                        written += count;
                        total += count;
                        _length = Math.Max(_length, at + count);
                    }
                }

                return total;
            }
        }

        /// <summary>A piece that has room for a number of bytes.</summary>
        private byte[] PieceAt(int index, int size)
        {
            if (index >= _pieces.Length)
            {
                Array.Resize(ref _pieces, index == 0 ? 1 : Math.Max(index + 1, _pieces.Length * 2));
            }

            ref byte[]? piece = ref _pieces[index];
            if (piece is null || piece.Length < size)
            {
                Array.Resize(ref piece, index > 0 ? PieceSize : (int)Math.Max(System.Numerics.BitOperations.RoundUpToPowerOf2((uint)size), LeastSize));
            }

            return piece;
        }

        public long GetLength()
        {
            lock (_lock)
            {
                return _system is null ? _length : RandomAccess.GetLength(_system);
            }
        }

        public long SetLength(long length)
        {
            lock (_lock)
            {
                if (length > MaximumLength)
                {
                    return Answer(LinuxErrno.FileTooLarge);
                }

                if (_system is not null)
                {
                    RandomAccess.SetLength(_system, length);
                    HostKernel.FollowGrowth(_system);
                    return 0;
                }

                if (length < _length)
                {
                    Clear(length, long.MaxValue);
                }

                _length = length;
                return 0;
            }
        }

        /// <summary>Has a range be zero, and gives back the pieces that lie in it.</summary>
        private void Clear(long start, long end)
        {
            for (long index = start / PieceSize; index < _pieces.Length && index * PieceSize < end; index++)
            {
                if (_pieces[index] is not { } piece)
                {
                    continue;
                }

                long first = Math.Max(start - (index * PieceSize), 0), last = Math.Min(end - (index * PieceSize), piece.Length);
                if (first == 0 && last == piece.Length)
                {
                    _pieces[index] = null;
                }
                else if (first < last)
                {
                    piece.AsSpan((int)first, (int)(last - first)).Clear();
                }
            }
        }

        public long Allocate(int mode, long offset, long length)
        {
            const int KeepSize = 1, PunchHole = 2;
            if ((mode & ~(KeepSize | PunchHole)) != 0 || mode == PunchHole)
            {
                return Answer(LinuxErrno.NotSupported);
            }

            if (offset > MaximumLength - length)
            {
                return Answer(LinuxErrno.FileTooLarge);
            }

            lock (_lock)
            {
                if (_system is not null && HostKernel.HasRangesOfFiles)
                {
                    return HostKernel.Allocate(_system, mode, offset, length);
                }

                if ((mode & PunchHole) != 0)
                {
                    return _system is null ? ClearInFile() : Answer(LinuxErrno.NotSupported);
                }

                // (it is not known how much memory there will be: what is asked for is not taken before it is written)
                return (mode & KeepSize) != 0 || GetLength() >= offset + length ? 0 : SetLength(offset + length);
            }

            long ClearInFile()
            {
                Clear(offset, Math.Min(offset + length, _length));
                return 0;
            }
        }

        /// <summary>A file of the system's with the contents, which it has from then on.</summary>
        public long GetSystemFile(out SafeFileHandle handle)
        {
            lock (_lock)
            {
                if (_system is null)
                {
                    var file = HostKernel.OpenNameless([]);
                    try
                    {
                        for (int i = 0; i < _pieces.Length; i++)
                        {
                            long start = (long)i * PieceSize;
                            if (_pieces[i] is { } piece && start < _length)
                            {
                                RandomAccess.Write(file, piece.AsSpan(0, (int)Math.Min(piece.Length, _length - start)), start);
                            }
                        }

                        RandomAccess.SetLength(file, _length);
                    }
                    catch
                    {
                        file.Dispose();
                        throw;
                    }

                    (_system, _pieces) = (file, []);
                }

                handle = _system;
                return 0;
            }
        }
    }

    /// <summary>A file that somebody has open.</summary>
    private sealed class Opened : OpenedFile
    {
        private readonly MemoryFileSystem _files;
        private readonly FileNode _node;
        private bool _isClosed;

        public Opened(MemoryFileSystem files, FileNode node)
        {
            (_files, _node) = (files, node);
            node.Use();
        }

        public override long GetLength() => _node.GetLength();

        public override long SetLength(long length) => Changed(_node.SetLength(length));

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers, long place)
        {
            long result = _node.Read(buffers, place);
            if (result > 0)
            {
                Accessed();
            }

            return result;
        }

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers, ref long place, bool appends)
        {
            long result = _node.Write(buffers, ref place, appends);
            return result > 0 ? Changed(result) : result;
        }

        public override long Allocate(int mode, long offset, long length) => Changed(_node.Allocate(mode, offset, length));

        // (it is where it is kept)
        public override long Synchronize() => 0;

        public override long GetStatus(out HostKernel.FileStatus status)
        {
            lock (_files._lock)
            {
                status = _files.StatusOf(_node);
                return 0;
            }
        }

        public override long GetFileSystem(out HostKernel.FileSystemStatus status) => _files.GetFileSystem(out status);

        public override long SetMode(int mode) => Change(() => MemoryFileSystem.SetMode(_node, mode));

        public override long SetOwner(uint user, uint group) => Change(() => MemoryFileSystem.SetOwner(_node, user, group));

        public override long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified) =>
            Change(() => MemoryFileSystem.SetTimes(_node, accessed, modified));

        public override long GetSystemFile(out SafeFileHandle handle) => _node.GetSystemFile(out handle);

        public override (FileLocks OfRanges, FileLocks OfAll) Locks => (_node.OfRanges, _node.OfAll);

        public override object Identity => _node;

        public override bool IsProgram => _node.Program is not null;

        public override long OpenAgain(FileAccess access, out OpenedFile? another)
        {
            if (IsProgram && access != FileAccess.Read)
            {
                another = null;
                return Answer(LinuxErrno.BusyProgram);
            }

            another = new Opened(_files, _node);
            return 0;
        }

        public override void Dispose()
        {
            lock (_files._lock)
            {
                if (!_isClosed)
                {
                    _isClosed = true;
                    _node.EndUse();
                }
            }
        }

        private long Change(Action change)
        {
            lock (_files._lock)
            {
                change();
                return 0;
            }
        }

        private long Changed(long result)
        {
            if (result >= 0)
            {
                lock (_files._lock)
                {
                    _node.Change();
                }
            }

            return result;
        }

        /// <summary>
        /// Has the file be read just now, if it was not since it was changed, or for a day: so Linux does it too, unless it is asked for
        /// more (<c>relatime</c>), and most reads change nothing.
        /// </summary>
        private void Accessed()
        {
            const long Day = 24 * 60 * 60;
            var now = Now;
            lock (_files._lock)
            {
                if (IsNotAfter(_node.Accessed, _node.Modified) || IsNotAfter(_node.Accessed, _node.Changed) || now.Seconds - _node.Accessed.Seconds >= Day)
                {
                    _node.Accessed = now;
                }
            }

            static bool IsNotAfter(HostKernel.Time one, HostKernel.Time other) => (one.Seconds, one.Nanoseconds).CompareTo((other.Seconds, other.Nanoseconds)) <= 0;
        }
    }
}
