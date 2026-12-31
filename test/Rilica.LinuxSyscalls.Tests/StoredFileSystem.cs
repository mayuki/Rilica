namespace Rilica.LinuxSyscalls.Tests;

/// <summary>Files that a test makes by the means that an application has: all that can be done with one, and in memory that all who have a file open share.</summary>
internal class StoredFileSystem(bool isReadOnly = false) : CustomFileSystem(isReadOnly)
{
    private sealed class Entry(bool isDirectory, UnixFileMode mode)
    {
        public bool IsDirectory => isDirectory;
        public UnixFileMode Mode { get; set; } = mode;
        public DateTimeOffset Time { get; set; } = DateTimeOffset.UtcNow;
        public MemoryStream Contents { get; } = new();
    }

    private readonly Dictionary<string, Entry> _entries = [];

    /// <summary>What the host has asked for but for what is only looked at, in order.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Runs as a name changes, without a lock.</summary>
    public Action? Between { get; init; }

    /// <summary>Runs before a file is opened, or something is written, without a lock.</summary>
    public Action<string>? Before { get; set; }

    /// <summary>Runs as a file is closed.</summary>
    public Action<string>? OnClose { get; init; }

    private T Locked<T>(string? call, Func<T> answer)
    {
        lock (_entries)
        {
            if (call is not null)
            {
                Calls.Add(call);
            }

            return answer();
        }
    }

    protected override ProgramFileInfo? GetInfo(string path) => Locked<ProgramFileInfo?>(null, () => _entries.TryGetValue(path, out var entry)
        ? new() { IsDirectory = entry.IsDirectory, Length = entry.Contents.Length, LastWriteTime = entry.Time, Mode = entry.Mode } : null);

    protected override IEnumerable<string> GetNames(string path)
    {
        string start = path.TrimEnd('/') + "/";
        return Locked(null, () => _entries.Keys.Where(key => key.StartsWith(start, StringComparison.Ordinal)).Select(key => key[start.Length..].Split('/')[0]).ToArray());
    }

    protected override Stream OpenFile(string path, FileAccess access)
    {
        Before?.Invoke("open " + path);
        return Locked($"open {path} {access}", () => new Contents(this, _entries[path], path));
    }

    protected override Stream CreateFile(string path, FileAccess access, UnixFileMode mode)
    {
        Between?.Invoke();
        return Locked($"create {path} {access} {Convert.ToString((int)mode, 8)}", () =>
        {
            if (!_entries.TryGetValue(path, out var entry))
            {
                _entries[path] = entry = new(false, mode);
            }

            entry.Contents.SetLength(0);
            entry.Time = DateTimeOffset.UtcNow;
            return new Contents(this, entry, path);
        });
    }

    protected override void MakeDirectory(string path, UnixFileMode mode) => Locked($"directory {path} {Convert.ToString((int)mode, 8)}", () => _entries[path] = new(true, mode));

    protected override void Remove(string path) => Locked($"remove {path}", () => _entries.Remove(path));

    protected override void Move(string from, string to) => Locked<object?>($"move {from} {to}", () =>
    {
        _entries.Remove(to);
        foreach (string path in _entries.Keys.Where(key => key == from || key.StartsWith(from + "/", StringComparison.Ordinal)).ToArray())
        {
            _entries.Remove(path, out var entry);
            _entries[to + path[from.Length..]] = entry!;
        }

        return null;
    });

    protected override void SetMode(string path, UnixFileMode mode) => Locked($"mode {path} {Convert.ToString((int)mode, 8)}", () => _entries[path].Mode = mode);

    protected override void SetLastWriteTime(string path, DateTimeOffset time) => Locked($"time {path}", () => _entries[path].Time = time);

    /// <summary>One of several that read and write the same bytes, each at a place of its own.</summary>
    private sealed class Contents(StoredFileSystem files, Entry entry, string path) : Stream
    {
        private bool _isClosed;

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => true;
        public override long Length => files.Locked(null, () => entry.Contents.Length);

        public override long Position
        {
            get;
            set
            {
                // (as MemoryStream has it, which ends there)
                ArgumentOutOfRangeException.ThrowIfGreaterThan(value, int.MaxValue);
                field = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => files.Locked(null, () =>
        {
            entry.Contents.Position = Position;
            int read = entry.Contents.Read(buffer, offset, count);
            Position += read;
            return read;
        });

        public override void Write(byte[] buffer, int offset, int count)
        {
            files.Before?.Invoke("write " + path);
            files.Locked<object?>(null, () =>
            {
                entry.Contents.Position = Position;
                entry.Contents.Write(buffer, offset, count);
                Position += count;
                entry.Time = DateTimeOffset.UtcNow;
                return null;
            });
        }

        public override void SetLength(long value) => files.Locked<object?>(null, () =>
        {
            entry.Contents.SetLength(value);
            entry.Time = DateTimeOffset.UtcNow;
            return null;
        });

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void Flush() => files.Locked<object?>($"flush {path}", static () => null);

        protected override void Dispose(bool disposing)
        {
            if (!_isClosed)
            {
                _isClosed = true;
                files.Locked<object?>($"close {path}", static () => null);
                files.OnClose?.Invoke(path);
            }
        }
    }
}
