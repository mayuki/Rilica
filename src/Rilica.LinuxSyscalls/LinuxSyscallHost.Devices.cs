using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>A character device that programs expect in <c>/dev</c>, with the numbers by which Linux knows it.</summary>
internal sealed record Device(string Name, uint Major, uint Minor)
{
    public static readonly Device
        Null = new("null", 1, 3),
        Zero = new("zero", 1, 5),
        Full = new("full", 1, 7),
        Random = new("random", 1, 8),
        RandomWithoutWait = new("urandom", 1, 9),
        Terminal = new("tty", 5, 0);
}

// The devices that the host provides where the operating system has none (Windows): /dev/zero, /dev/full, /dev/random and /dev/urandom.
public sealed partial class LinuxSyscallHost
{
    /// <summary>What <c>stat</c> says of a device: anybody may read and write it.</summary>
    private static HostKernel.FileStatus StatusOf(Device device)
    {
        var status = StatusOf(FileNumber("/dev/" + device.Name), ModeCharacterDevice | 0x1b6, 0, DateTime.UnixEpoch, DateTime.UnixEpoch);
        (status.SpecialMajor, status.SpecialMinor) = (device.Major, device.Minor);
        return status;
    }

    /// <summary>
    /// An open device whose bytes the host makes: zeros, or random ones. It answers as Linux's does: it is always at place 0, and what is
    /// done with the contents of a file is refused.
    /// </summary>
    private sealed class DeviceFile(LinuxSyscallHost host, Device device, FileAccess access, long flags) : FileDescriptor(access)
    {
        private long _flags = flags & (OpenAppend | OpenNonBlocking);

        private bool IsRandom => device == Device.Random || device == Device.RandomWithoutWait;

        public override long GetFlags() => Volatile.Read(ref _flags);

        public override long SetFlags(long flags)
        {
            Volatile.Write(ref _flags, flags & (OpenAppend | OpenNonBlocking));
            return 0;
        }

        public override unsafe long Read(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            foreach (var buffer in buffers)
            {
                var bytes = new Span<byte>(buffer.Start, (int)buffer.Length);
                if (!IsRandom)
                {
                    bytes.Clear();
                    continue;
                }

                // (as for getrandom: two threads do not ask the application's source at the same time)
                lock (host._lock)
                {
                    host.Random(bytes);
                }
            }

            return EmulatedDescriptors.SizeOf(buffers);
        }

        /// <summary>Takes everything and keeps nothing. (Linux mixes it into its random numbers, which this host's source has no use for.)</summary>
        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers) =>
            device == Device.Full ? Error(LinuxErrno.NoSpace) : EmulatedDescriptors.SizeOf(buffers);

        public override long TransferAt(ReadOnlySpan<HostKernel.Buffer> buffers, long place, bool write) => write ? Write(buffers) : Read(buffers);

        public override long Seek(long offset, int from) => 0;

        public override long GetLength() => 0;

        public override long SetLength(long length) => Error(LinuxErrno.Invalid);

        public override bool HasRanges => true;

        public override long Allocate(int mode, long offset, long length) => Error(CanWrite ? LinuxErrno.NoDevice : LinuxErrno.BadDescriptor);

        public override long WriteBack(long offset, long length, uint flags) => Error(LinuxErrno.NotSeekable);

        public override long Synchronize() => Error(LinuxErrno.Invalid);

        public override long GetStatus(out HostKernel.FileStatus status)
        {
            status = StatusOf(device);
            return 0;
        }

        public override long GetFileSystem(out HostKernel.FileSystemStatus status)
        {
            status = HostKernel.FileSystemStatus.Empty(HostKernel.FileSystemStatus.Memory);
            return 0;
        }

        public override long SetMode(int mode) => Error(LinuxErrno.NotPermitted);

        public override long SetOwner(uint user, uint group) => host.LeaveOwner(user, group);

        public override long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified) => 0;

        public override bool HasLocks => false;

        public override long Lock(int command, ref HostKernel.FileLock range, int program) => 0;

        public override long LockWhole(int operation) => 0;

        public override void EndLocks(bool staysOpen, int program)
        {
        }

        /// <remarks>Pages of <c>/dev/zero</c> are the same as those of no file, which programs asked for in this way before <c>MAP_ANONYMOUS</c>.</remarks>
        public override long Map(ProgramMemory memory, long length, int protection, bool shared, long offset) =>
            !CanRead ? Error(LinuxErrno.Access)
            : device != Device.Zero ? Error(LinuxErrno.NoDevice)
            : shared ? memory.MapShared(length, protection)
            : memory.Map(length) ?? Error(LinuxErrno.NoMemory);

        /// <remarks>The host has these devices only on Windows, where it starts no programs of the system's.</remarks>
        public override long GetHandleForOthers(out SafeFileHandle handle)
        {
            handle = new SafeFileHandle();
            return Error(LinuxErrno.NoDevice);
        }

        public override bool IsOfSameFile(FileDescriptor other) => other is DeviceFile file && file.Device == Device;

        private Device Device => device;
    }
}
