using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What is one file to programs, whichever layer has it.
public sealed partial class OverlayFileSystem
{
    /// <summary>What a layer's file is told from others by.</summary>
    /// <param name="Name">The path of one of a lower layer that has several names, or null: each of them has a copy of its own once it is changed.</param>
    private readonly record struct FileKey(uint Major, uint Minor, long Number, string? Name);

    /// <summary>What is kept of a file while it is open, or of anything that was copied to the upper layer.</summary>
    private sealed class FileState
    {
        public FileKey Key { get; set; }

        /// <summary>The number that programs know it by, if that is not made of the layer's own.</summary>
        public long? Number { get; set; }

        /// <summary>By how many it is open.</summary>
        public int Uses { get; set; }

        /// <summary>Whether it is kept although nobody has it open, for its <see cref="Number"/> and its <see cref="Program"/>.</summary>
        public bool IsKept { get; set; }

        /// <summary>What is started by a copy: the upper layer has only what there is to read of it.</summary>
        public HostedProgram? Program { get; set; }

        /// <summary>Where a lower layer has it that programs find, or null.</summary>
        public string[]? NamesBelow { get; set; }

        /// <summary>The copy in the upper layer, for those that had the file open before it was made.</summary>
        public OpenedFile? Copy { get; set; }

        public FileLocks OfRanges { get; } = new();
        public FileLocks OfAll { get; } = new();

        /// <summary>For writing: who writes behind the end is to find it where it is.</summary>
        public Lock Contents { get; } = new();
    }

    /// <summary>By their keys. It is at once the lock for what is kept, which is taken after that for the names.</summary>
    private readonly Dictionary<FileKey, FileState> _files = [];

    /// <summary>
    /// The devices that the layers' files are on, by which files of one number are told apart, with the highest bits of the numbers: a layer
    /// that is an overlay itself tells its own devices apart by these.
    /// </summary>
    private readonly List<(uint Major, uint Minor, long HighestBits)> _devices = [];

    private static FileKey KeyOf(in Found found, string[] names) => KeyOf(found.Status, found.Layer, names);

    private static FileKey KeyOf(HostKernel.FileStatus status, int layer, string[] names) => new(
        status.DeviceMajor, status.DeviceMinor, status.Number, layer > 0 && status.Links > 1 && !status.IsDirectory ? string.Join('/', names) : null);

    /// <summary>What is started by a file, or null for one that is no program.</summary>
    private HostedProgram? ProgramOf(in Found found, string[] names)
    {
        if (_layers[found.Layer].FindProgram(names) is { } program)
        {
            return program;
        }

        lock (_files)
        {
            return found.Layer == 0 && _files.TryGetValue(KeyOf(in found, names), out var state) ? state.Program : null;
        }
    }

    /// <summary>What programs are told of what a layer has.</summary>
    private HostKernel.FileStatus Shown(in Found found, string[] names)
    {
        var status = Shown(found.Status, KeyOf(in found, names));
        if (found.Directory is { Layers.Length: > 1 })
        {
            // (it is not known how many directories are in it: so Linux says it too)
            status.Links = 1;
        }

        return status;
    }

    private HostKernel.FileStatus Shown(HostKernel.FileStatus status, FileState state)
    {
        lock (_files)
        {
            return Shown(status, state.Key);
        }
    }

    private HostKernel.FileStatus Shown(HostKernel.FileStatus status, in FileKey key)
    {
        // Most numbers are small, and the bits that tell the devices apart are zero in them
        const int BitsOfNumber = 56;
        lock (_files)
        {
            if (_files.TryGetValue(key, out var state) && state.Number is { } number)
            {
                status.Number = number;
            }
            else
            {
                long highest = status.Number >>> BitsOfNumber;
                int device = _devices.IndexOf((key.Major, key.Minor, highest));
                if (device < 0)
                {
                    device = _devices.Count;
                    _devices.Add((key.Major, key.Minor, highest));
                }

                status.Number ^= (device ^ highest) << BitsOfNumber;
            }
        }

        (status.DeviceMajor, status.DeviceMinor) = (DeviceMajor, _device);
        return status;
    }

    /// <summary>Takes a layer's file that was just opened.</summary>
    /// <param name="isNew">Whether it was made just now: what is known by its number is of one that was there before.</param>
    private Opened Use(string[] names, int layer, OpenedFile file, bool isNew = false)
    {
        _ = file.GetStatus(out var status);
        var key = KeyOf(status, layer, names);
        lock (_files)
        {
            if (!_files.TryGetValue(key, out var state) || isNew)
            {
                _files[key] = state = new() { Key = key };
            }

            state.Uses++;
            state.NamesBelow = layer > 0 ? names : null;
            return new(this, state, file, isOfUpper: layer == 0);
        }
    }

    private void EndUse(FileState state)
    {
        lock (_files)
        {
            if (--state.Uses > 0)
            {
                return;
            }

            if (!state.IsKept)
            {
                Forget(state);
            }

            var copy = state.Copy;
            state.Copy = null;
            copy?.Dispose();
        }
    }

    private void Forget(FileState state)
    {
        if (_files.TryGetValue(state.Key, out var known) && known == state)
        {
            _files.Remove(state.Key);
        }
    }

    /// <summary>Is told that the upper layer has a copy of what a lower one has: programs are to take it for the same.</summary>
    private void NoteCopy(string[] names, in Found found)
    {
        if (_layers[0].GetStatus(names, out var copy) != 0)
        {
            return;
        }

        lock (_files)
        {
            // (a file of several names is another one than that by its other names from now on)
            var key = KeyOf(in found, names);
            bool keepsNumber = found.Status.IsDirectory || found.Status.Links == 1;
            long number = Shown(found.Status, key).Number;
            if (!_files.Remove(key, out var state))
            {
                state = new();
            }

            state.Program = ProgramOf(in found, names);
            (state.Key, state.Number, state.IsKept, state.NamesBelow) = (KeyOf(copy, 0, names), keepsNumber ? number : null, keepsNumber || state.Program is not null, null);
            if (state.Uses > 0 && _layers[0].Open(names, FileMode.Open, FileAccess.Read, 0, out var opened) == 0)
            {
                state.Copy = opened;
            }

            if (state.IsKept || state.Uses > 0)
            {
                _files[state.Key] = state;
            }
        }
    }

    /// <summary>Is told that a name is gone that something had.</summary>
    private void NoteEnd(string[] names, in Found found)
    {
        lock (_files)
        {
            if (!_files.TryGetValue(KeyOf(in found, names), out var state) || (found.Layer == 0 && !found.Status.IsDirectory && found.Status.Links > 1))
            {
                return;
            }

            (state.IsKept, state.NamesBelow) = (false, null);
            if (state.Uses == 0)
            {
                Forget(state);
            }
        }
    }

    /// <summary>A file that somebody has open: that of a lower layer until there is a copy, and then the copy.</summary>
    private sealed class Opened(OverlayFileSystem files, FileState state, OpenedFile file, bool isOfUpper) : OpenedFile
    {
        private readonly Lock _lock = new();
        private OpenedFile _file = file;
        private OpenedFile? _former;
        private volatile bool _isOfUpper = isOfUpper;
        private bool _isClosed;

        /// <summary>What has the contents now. (One that is no more may yet be read by another thread, and is closed with this.)</summary>
        private OpenedFile File
        {
            get
            {
                if (_isOfUpper || state.Copy is null)
                {
                    return _file;
                }

                lock (_lock)
                {
                    if (!_isOfUpper && state.Copy.OpenAgain(FileAccess.Read, out var copy) == 0)
                    {
                        (_former, _file) = (_file, copy!);
                        _isOfUpper = true;
                    }

                    return _file;
                }
            }
        }

        public override long GetLength() => File.GetLength();

        public override long SetLength(long length)
        {
            lock (state.Contents)
            {
                return File.SetLength(length);
            }
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers, long place) => File.Read(buffers, place);

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers, ref long place, bool appends)
        {
            lock (state.Contents)
            {
                return File.Write(buffers, ref place, appends);
            }
        }

        public override long Allocate(int mode, long offset, long length)
        {
            lock (state.Contents)
            {
                return File.Allocate(mode, offset, length);
            }
        }

        public override long Flush() => File.Flush();

        public override long Synchronize() => File.Synchronize();

        public override long GetStatus(out HostKernel.FileStatus status)
        {
            long result = File.GetStatus(out status);
            status = files.Shown(status, state);
            return result;
        }

        public override long GetFileSystem(out HostKernel.FileSystemStatus status) => files.GetFileSystem(out status);

        public override long SetMode(int mode) => FindToChange() is not 0 and var error ? error : File.SetMode(mode);

        public override long SetOwner(uint user, uint group) => FindToChange() is not 0 and var error ? error : File.SetOwner(user, group);

        public override long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified) =>
            FindToChange() is not 0 and var error ? error : File.SetTimes(accessed, modified);

        /// <summary>Has the file be one of the upper layer. One of a lower layer that has no name any more cannot be changed.</summary>
        private long FindToChange()
        {
            if (_isOfUpper)
            {
                return 0;
            }

            using (new Writing(files._lock))
            {
                if (state.Copy is null)
                {
                    long result = state.NamesBelow is { } names ? files.FindToChange(names) : Error(LinuxErrno.ReadOnly);
                    if (result != 0)
                    {
                        return result;
                    }
                }
            }

            _ = File;
            return _isOfUpper ? 0 : Error(LinuxErrno.Access);
        }

        public override bool IsOfSystem => File.IsOfSystem;

        public override long GetSystemFile(out SafeFileHandle handle) => File.GetSystemFile(out handle);

        public override (FileLocks OfRanges, FileLocks OfAll) Locks => (state.OfRanges, state.OfAll);

        public override object Identity => state;

        public override bool IsProgram => state.Program is not null || File.IsProgram;

        public override long OpenAgain(FileAccess asked, out OpenedFile? another)
        {
            another = null;
            if (IsProgram && asked != FileAccess.Read)
            {
                return Error(LinuxErrno.BusyProgram);
            }

            long result = (asked & FileAccess.Write) != 0 ? FindToChange() : 0;
            if (result != 0)
            {
                return result;
            }

            lock (files._files)
            {
                result = File.OpenAgain(asked, out var opened);
                if (result == 0)
                {
                    state.Uses++;
                    another = new Opened(files, state, opened!, _isOfUpper);
                }

                return result;
            }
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

            // (each although another fails, which a file of the application's own may)
            try
            {
                // (first, since the number may be another file's as soon as this is closed)
                files.EndUse(state);
            }
            finally
            {
                try
                {
                    _file.Dispose();
                }
                finally
                {
                    _former?.Dispose();
                }
            }
        }
    }
}
