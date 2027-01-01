using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What of a file system that an application makes is open, whose names may be others by then
public abstract partial class CustomFileSystem
{
    /// <summary>A file that somebody has open, once for all who have. With the lock of <see cref="_open"/>.</summary>
    private sealed class Node(string path, long number)
    {
        /// <summary>Where it is now, or null once it is gone.</summary>
        public string? Path { get; set; } = path;

        public long Number => number;

        /// <summary>What was known of it when it went.</summary>
        public ProgramFileInfo Last { get; set; }

        public int Uses { get; set; }

        public FileLocks OfRanges { get; } = new();
        public FileLocks OfAll { get; } = new();

        /// <summary>For writing, by whichever stream: who writes behind the end is to find it where it is.</summary>
        public Lock Contents { get; } = new();
    }

    private readonly Dictionary<string, Node> _open = new(StringComparer.Ordinal);

    /// <summary>The numbers of those that are open, also of those that are gone: nothing else has one of these.</summary>
    private readonly HashSet<long> _numbers = [];

    /// <summary>
    /// The number that programs tell the file by from others. It comes from the path, so that it is always the same without a list of all files, unless
    /// something open has it that had the path before.
    /// </summary>
    private long NumberOf(string path)
    {
        lock (_open)
        {
            return _open.TryGetValue(path, out var node) ? node.Number : FindNumber(path);
        }
    }

    private long FindNumber(string path)
    {
        // (FNV-1a. The highest bits are left to overlays)
        const ulong Start = 0xcbf29ce484222325, Factor = 0x100000001b3;
        const int BitsOfNumber = 56;
        ulong number = Start;
        foreach (byte each in MemoryMarshal.AsBytes(path.AsSpan()))
        {
            number = (number ^ each) * Factor;
        }

        number = (number ^ (number >> BitsOfNumber)) & ((1UL << BitsOfNumber) - 1);
        while (number == 0 || _numbers.Contains((long)number))
        {
            number = (number + 1) & ((1UL << BitsOfNumber) - 1);
        }

        return (long)number;
    }

    /// <param name="isOther">Whether the file has got another name meanwhile, or none: what was opened may be what is at the path since.</param>
    private long Open(string path, Func<Stream> open, FileAccess access, out OpenedFile? file, out bool isOther)
    {
        (file, isOther) = (null, false);
        Node? node;
        lock (_open)
        {
            if (!_open.TryGetValue(path, out node))
            {
                _open[path] = node = new(path, FindNumber(path));
                _numbers.Add(node.Number);
            }

            node.Uses++;
        }

        try
        {
            file = new Opened(this, node, open() ?? throw new ArgumentNullException(null, $"There is no stream for '{path}'."), access);
            lock (_open)
            {
                isOther = node.Path != path;
            }

            return 0;
        }
        catch (Exception exception)
        {
            return ErrorOf(exception);
        }
        finally
        {
            if (file is null)
            {
                EndUse(node);
            }
        }
    }

    private void EndUse(Node node)
    {
        lock (_open)
        {
            if (--node.Uses == 0)
            {
                _numbers.Remove(node.Number);
                if (node.Path is { } path)
                {
                    _open.Remove(path);
                }
            }
        }
    }

    /// <summary>Is told that nothing is at a path any more, or something else.</summary>
    private void NoteEnd(string path, in ProgramFileInfo info)
    {
        lock (_open)
        {
            if (_open.Remove(path, out var node))
            {
                (node.Path, node.Last) = (null, info);
            }
        }
    }

    /// <summary>Is told that what was at a path is at another one, with all that is in it.</summary>
    private void NoteMove(string from, string to)
    {
        lock (_open)
        {
            foreach (var (path, node) in _open.Where(each => each.Key == from || each.Key.StartsWith(from + "/", StringComparison.Ordinal)).ToArray())
            {
                _open.Remove(path);
                node.Path = to + path[from.Length..];
                _open[node.Path] = node;
            }
        }
    }

    /// <summary>A file that a program or the application has open, by a stream of its own.</summary>
    private sealed unsafe class Opened(CustomFileSystem files, Node node, Stream stream, FileAccess access) : OpenedFile
    {
        /// <summary>For the stream, which has one place and is of one thread at a time.</summary>
        private readonly Lock _lock = new();

        /// <summary>Where a stream is that cannot seek.</summary>
        private long _place;

        /// <summary>What the system was given to read, or null, and what was known of the file then.</summary>
        private SafeFileHandle? _copy;
        private (long Length, DateTimeOffset Time) _copied;

        /// <summary>Copies that were longer than the file became.</summary>
        private List<SafeFileHandle>? _formerCopies;
        private bool _isClosed;

        private string? Path
        {
            get
            {
                lock (files._open)
                {
                    return node.Path;
                }
            }
        }

        /// <summary>What is known of the file now, or was when it went.</summary>
        private long Find(out ProgramFileInfo info)
        {
            string? path = Path;
            info = node.Last;
            return path is null ? 0 : files.Find(path, out info);
        }

        /// <summary>The length by the stream, which may not have told the file system yet what was written to it.</summary>
        private long Length(in ProgramFileInfo info) => stream.CanSeek ? stream.Length : Math.Max(info.Length, _place);

        public override long GetLength()
        {
            lock (_lock)
            {
                try
                {
                    return stream.CanSeek ? stream.Length : Find(out var info) is < 0 and var error ? error : Length(in info);
                }
                catch (Exception exception)
                {
                    return ErrorOf(exception);
                }
            }
        }

        public override long SetLength(long length)
        {
            using var alone = node.Contents.EnterScope();
            lock (_lock)
            {
                try
                {
                    stream.SetLength(length);
                    return 0;
                }
                catch (ArgumentException)
                {
                    return Error(LinuxErrno.FileTooLarge);
                }
                catch (Exception exception)
                {
                    return ErrorOf(exception, unsupported: LinuxErrno.Invalid);
                }
            }
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers, long place)
        {
            lock (_lock)
            {
                long total = 0;
                try
                {
                    if (_copy is not null && !stream.CanSeek)
                    {
                        // (the stream is at its end since)
                        return ReadCopy(_copy, buffers, place);
                    }

                    if (stream.CanSeek && place >= stream.Length)
                    {
                        // (not each stream can be told to go there)
                        return 0;
                    }

                    if (GoTo(place) is < 0 and var error)
                    {
                        return error;
                    }

                    foreach (var buffer in buffers)
                    {
                        var rest = new Span<byte>((void*)buffer.Start, (int)Math.Min((long)buffer.Length, Array.MaxLength));
                        while (!rest.IsEmpty)
                        {
                            // (each by itself: what there was before an error is not to be lost)
                            int count = stream.Read(rest);
                            if (count == 0)
                            {
                                return total;
                            }

                            total += count;
                            _place += count;
                            rest = rest[count..];
                        }
                    }

                    return total;
                }
                catch (Exception exception)
                {
                    return ErrorAfter(total, exception);
                }
            }
        }

        private static long ReadCopy(SafeFileHandle copy, ReadOnlySpan<HostKernel.Buffer> buffers, long place)
        {
            long total = 0;
            foreach (var buffer in buffers)
            {
                int size = (int)Math.Min((long)buffer.Length, Array.MaxLength), count = RandomAccess.Read(copy, new Span<byte>((void*)buffer.Start, size), place + total);
                total += count;
                if (count < size)
                {
                    break;
                }
            }

            return total;
        }

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers, ref long place, bool appends)
        {
            using var alone = node.Contents.EnterScope();
            lock (_lock)
            {
                long total = 0;
                try
                {
                    if (!HasBytes(buffers))
                    {
                        return 0;
                    }

                    place = !appends ? place : stream.CanSeek ? stream.Length : _place;
                    if (GoTo(place) is < 0 and var error)
                    {
                        return error;
                    }

                    foreach (var buffer in buffers)
                    {
                        for (long done = 0; done < (long)buffer.Length;)
                        {
                            int size = (int)Math.Min((long)buffer.Length - done, Array.MaxLength);
                            stream.Write(new ReadOnlySpan<byte>((byte*)buffer.Start + done, size));
                            done += size;
                            total += size;
                            _place += size;
                        }
                    }

                    return total;
                }
                catch (Exception exception)
                {
                    return ErrorAfter(total, exception);
                }
            }
        }

        private static bool HasBytes(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            foreach (var buffer in buffers)
            {
                if (buffer.Length != 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>What a call answers that has done a part before it failed: that part. The next one has the error.</summary>
        private static long ErrorAfter(long total, Exception exception)
        {
            long error = ErrorOf(exception);
            if (total > 0)
            {
                _ = TakeFailure();
            }

            return total > 0 ? total : error;
        }

        /// <summary>Has the stream be where the next bytes are to be: 0, or an error.</summary>
        private long GoTo(long place)
        {
            if (!stream.CanSeek)
            {
                return place == _place ? 0 : Error(LinuxErrno.NotSeekable);
            }

            try
            {
                if (stream.Position != place)
                {
                    stream.Position = place;
                }

                return 0;
            }
            catch (ArgumentException)
            {
                // (it is the program that says where, and a MemoryStream for one ends at 2 GB)
                return Error(LinuxErrno.FileTooLarge);
            }
        }

        public override long Allocate(int mode, long offset, long length)
        {
            if (mode != 0)
            {
                return Error(LinuxErrno.NotSupported);
            }

            // (what another thread writes behind it meanwhile is not to be cut off)
            lock (node.Contents)
            {
                long now = GetLength();
                return now < 0 || now >= offset + length ? Math.Min(now, 0) : SetLength(offset + length);
            }
        }

        public override long Synchronize() => Flush();

        public override long Flush()
        {
            // (some streams that are only read throw at it)
            if ((access & FileAccess.Write) == 0)
            {
                return 0;
            }

            lock (_lock)
            {
                try
                {
                    stream.Flush();
                    return 0;
                }
                catch (Exception exception)
                {
                    return ErrorOf(exception);
                }
            }
        }

        public override long GetStatus(out HostKernel.FileStatus status)
        {
            lock (_lock)
            {
                status = default;
                long result = Find(out var info);
                if (result != 0)
                {
                    return result;
                }

                try
                {
                    status = files.StatusOf(info with { Length = Length(in info), LinkTarget = null, IsDirectory = false }, node.Number);
                    status.Links = Path is null ? 0u : 1;
                    return 0;
                }
                catch (Exception exception)
                {
                    return ErrorOf(exception);
                }
            }
        }

        public override long GetFileSystem(out HostKernel.FileSystemStatus status) => files.GetFileSystem(out status);

        public override long SetMode(int mode) => Path is { } path ? files.SetMode(path, mode) : 0;

        public override long SetOwner(uint user, uint group) => files.SetOwner([], user, group);

        public override long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified) => Path is { } path ? files.SetTime(path, modified) : 0;

        /// <summary>For a stream that cannot seek, which can be read only once: whoever maps the file goes on to read it.</summary>
        public override bool IsOfSystem => !stream.CanSeek && (access & FileAccess.Write) == 0;

        /// <remarks>Only for what is read alone: it is a copy, and nobody would tell the stream of what is written to that.</remarks>
        public override long GetSystemFile(out SafeFileHandle handle)
        {
            handle = null!;
            if ((access & FileAccess.Write) != 0)
            {
                return Error(LinuxErrno.NoDevice);
            }

            lock (_lock)
            {
                SafeFileHandle? copy = null;
                try
                {
                    _ = Find(out var info);
                    var known = (Length(in info), info.LastWriteTime);
                    if (_copy is null || (stream.CanSeek && _copied != known))
                    {
                        if (GoTo(0) != 0)
                        {
                            return Error(LinuxErrno.NoDevice);
                        }

                        // (one that is longer is not cut: it may be mapped, and its pages are to stay. Nor is it closed before the file is,
                        // since another thread may be about to map it)
                        bool isLonger = _copy is not null && RandomAccess.GetLength(_copy) > known.Item1;
                        copy = _copy is null || isLonger ? HostKernel.OpenNameless([]) : _copy;
                        Copy(copy);
                        if (isLonger)
                        {
                            (_formerCopies ??= []).Add(_copy!);
                        }

                        (_copy, _copied) = (copy, known);
                    }

                    handle = _copy;
                    return 0;
                }
                catch (Exception exception)
                {
                    // (one that was there before may be another thread's to map just now)
                    if (copy != _copy)
                    {
                        copy?.Dispose();
                    }

                    return ErrorOf(exception);
                }
            }
        }

        /// <summary>Has a file of the system's be as the stream is, which is at its beginning.</summary>
        private void Copy(SafeFileHandle copy)
        {
            byte[] bytes = new byte[1 << 16];
            long at = 0;
            for (; stream.Read(bytes) is > 0 and var count; at += count)
            {
                RandomAccess.Write(copy, bytes.AsSpan(0, count), at);
                _place += count;
            }
        }

        public override (FileLocks OfRanges, FileLocks OfAll) Locks => (node.OfRanges, node.OfAll);

        public override object Identity => node;

        public override bool StaysAsItIs => files.FilesStayAsTheyAre;

        public override long OpenAgain(FileAccess asked, out OpenedFile? another)
        {
            another = null;
            return Path is { } path ? files.OpenThere(path, asked, out another) : Error(LinuxErrno.NoEntry);
        }

        public override void Dispose()
        {
            lock (_lock)
            {
                if (_isClosed)
                {
                    return;
                }

                _isClosed = true;
            }

            _copy?.Dispose();
            _formerCopies?.ForEach(static copy => copy.Dispose());
            try
            {
                // (what fails here is told to who closes the file: it may be now that the contents are stored)
                stream.Dispose();
            }
            catch (InvalidDataException exception)
            {
                // (none of input and output by its class)
                _ = ErrorOf(exception);
                throw new IOException(exception.Message, exception);
            }
            catch (Exception exception)
            {
                _ = ErrorOf(exception);
                throw;
            }
            finally
            {
                files.EndUse(node);
            }
        }
    }
}
