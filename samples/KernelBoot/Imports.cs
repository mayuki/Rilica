using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Rilica.Runtime;

namespace Rilica.Samples.KernelBoot;

/// <summary>
/// The WASI functions the kernel calls (preview 1): the console on file descriptors 1 and 2, two clocks, the command
/// line as the program's arguments, the initrd as a file of a preopened directory, and waiting.
/// </summary>
internal sealed class WasiHost(LinearMemory memory, string commandLine, byte[]? initrd)
{
    public const int Success = 0, Again = 6, BadDescriptor = 8, NoEntry = 44;
    private const int PreopenedDirectory = 3, InitrdFile = 4;

    private readonly byte[] _arguments = Encoding.UTF8.GetBytes("vmlinux\0" + commandLine + "\0");
    private readonly Stopwatch _monotonic = Stopwatch.StartNew();
    private readonly Stream _output = Console.OpenStandardOutput();
    private long _initrdPosition;

    /// <summary>The address of the first CPU's word of pending interrupts (the export <c>wasm_host_irqs</c>), or 0.</summary>
    public long PendingInterrupts { get; set; }

    private Span<byte> At(int pointer, int length) => memory.GetSpan((uint)pointer, length);

    public int ArgsSizesGet(int count, int size)
    {
        BinaryPrimitives.WriteInt32LittleEndian(At(count, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(At(size, 4), _arguments.Length);
        return Success;
    }

    public int ArgsGet(int pointers, int buffer)
    {
        _arguments.CopyTo(At(buffer, _arguments.Length));
        BinaryPrimitives.WriteInt32LittleEndian(At(pointers, 4), buffer);
        BinaryPrimitives.WriteInt32LittleEndian(At(pointers + 4, 4), buffer + 8);
        return Success;
    }

    public int ClockTimeGet(int clock, int time)
    {
        long nanoseconds = clock == 0
            ? (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100
            : (long)(_monotonic.ElapsedTicks * (1e9 / Stopwatch.Frequency));
        BinaryPrimitives.WriteInt64LittleEndian(At(time, 8), nanoseconds);
        return Success;
    }

    public int RandomGet(int buffer, int length)
    {
        RandomNumberGenerator.Fill(At(buffer, length));
        return Success;
    }

    public int Write(int descriptor, int vectors, int count, int written)
    {
        int total = 0;
        for (int i = 0; i < count; i++)
        {
            int buffer = BinaryPrimitives.ReadInt32LittleEndian(At(vectors + (8 * i), 4));
            int length = BinaryPrimitives.ReadInt32LittleEndian(At(vectors + (8 * i) + 4, 4));
            lock (_output)
            {
                _output.Write(At(buffer, length));
            }

            total += length;
        }

        _output.Flush();
        BinaryPrimitives.WriteInt32LittleEndian(At(written, 4), total);
        return Success;
    }

    public int Read(int descriptor, int vectors, int count, int read)
    {
        if (descriptor != InitrdFile || initrd is null)
        {
            // No console input
            return Again;
        }

        int total = 0;
        for (int i = 0; i < count; i++)
        {
            int buffer = BinaryPrimitives.ReadInt32LittleEndian(At(vectors + (8 * i), 4));
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(At(vectors + (8 * i) + 4, 4));
            int take = (int)Math.Min(length, initrd.Length - _initrdPosition);
            initrd.AsSpan((int)_initrdPosition, take).CopyTo(At(buffer, take));
            _initrdPosition += take;
            total += take;
        }

        BinaryPrimitives.WriteInt32LittleEndian(At(read, 4), total);
        return Success;
    }

    public int FileStat(int descriptor, int buffer)
    {
        if (descriptor != InitrdFile || initrd is null)
        {
            return BadDescriptor;
        }

        var stat = At(buffer, 64);
        stat.Clear();
        stat[16] = 4;
        BinaryPrimitives.WriteInt64LittleEndian(stat[32..], initrd.Length);
        return Success;
    }

    public int Prestat(int descriptor, int buffer)
    {
        if (descriptor != PreopenedDirectory || initrd is null)
        {
            return BadDescriptor;
        }

        At(buffer, 8).Clear();
        BinaryPrimitives.WriteInt32LittleEndian(At(buffer + 4, 4), 1);
        return Success;
    }

    public int Open(int directory, int path, int pathLength, int opened)
    {
        if (directory != PreopenedDirectory || initrd is null || Encoding.UTF8.GetString(At(path, pathLength)) != "initrd")
        {
            return NoEntry;
        }

        _initrdPosition = 0;
        BinaryPrimitives.WriteInt32LittleEndian(At(opened, 4), InitrdFile);
        return Success;
    }

    /// <summary>
    /// Waits for the first of the subscribed events: here only the clock's, since there is no console input (a
    /// subscription to it is answered with an error, and the kernel stops asking).
    /// </summary>
    public int Poll(int subscriptions, int events, int count, int eventCount)
    {
        long timeout = -1;
        long clockData = 0;
        int reported = 0;
        for (int i = 0; i < count; i++)
        {
            var subscription = At(subscriptions + (48 * i), 48);
            long userData = BinaryPrimitives.ReadInt64LittleEndian(subscription);
            if (subscription[8] == 0)
            {
                timeout = BinaryPrimitives.ReadInt64LittleEndian(subscription[24..]);
                clockData = userData;
            }
            else
            {
                var failed = At(events + (32 * reported++), 32);
                failed.Clear();
                BinaryPrimitives.WriteInt64LittleEndian(failed, userData);
                BinaryPrimitives.WriteInt16LittleEndian(failed[8..], BadDescriptor);
                failed[10] = subscription[8];
            }
        }

        if (timeout >= 0)
        {
            if (timeout > 0)
            {
                // The wait ends early when an interrupt is raised for this CPU: another CPU sets a bit of the word of
                // pending interrupts and wakes who waits on it
                long capped = Math.Min(timeout, 1_000_000_000);
                if (PendingInterrupts != 0)
                {
                    Ops.AtomicWait32(memory.Pointer + (nint)PendingInterrupts, 0, capped);
                }
                else
                {
                    Thread.Sleep(TimeSpan.FromTicks(capped / 100 + 1));
                }
            }

            var fired = At(events + (32 * reported++), 32);
            fired.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(fired, clockData);
        }

        BinaryPrimitives.WriteInt32LittleEndian(At(eventCount, 4), reported);
        return Success;
    }
}

/// <summary>The WASI imports as the static methods the kernel's assembly calls.</summary>
internal static class WasiImports
{
    public static int args_sizes_get(int count, int size) => Hosts.Wasi.ArgsSizesGet(count, size);

    public static int args_get(int pointers, int buffer) => Hosts.Wasi.ArgsGet(pointers, buffer);

    public static int clock_time_get(int clock, long precision, int time) => Hosts.Wasi.ClockTimeGet(clock, time);

    public static int random_get(int buffer, int length) => Hosts.Wasi.RandomGet(buffer, length);

    public static int fd_write(int descriptor, int vectors, int count, int written) => Hosts.Wasi.Write(descriptor, vectors, count, written);

    public static int fd_read(int descriptor, int vectors, int count, int read) => Hosts.Wasi.Read(descriptor, vectors, count, read);

    public static int fd_close(int descriptor) => WasiHost.Success;

    public static int fd_filestat_get(int descriptor, int buffer) => Hosts.Wasi.FileStat(descriptor, buffer);

    public static int fd_prestat_get(int descriptor, int buffer) => Hosts.Wasi.Prestat(descriptor, buffer);

    public static int path_open(int directory, int flags, int path, int pathLength, int openFlags, long rights, long inheriting, int descriptorFlags, int opened) =>
        Hosts.Wasi.Open(directory, path, pathLength, opened);

    public static int poll_oneoff(int subscriptions, int events, int count, int eventCount) => Hosts.Wasi.Poll(subscriptions, events, count, eventCount);

    public static int sched_yield()
    {
        Thread.Yield();
        return WasiHost.Success;
    }

    public static void proc_exit(int code) => throw new KernelExitException(code);
}

/// <summary>The imports of the module <c>unkernel</c>: the task switch, and devices, of which there are none.</summary>
internal static class UnkernelImports
{
    private const int NoDevice = -19, NotImplemented = -38;

    public static long wasm_switch_to(long previous, long next, int nextIsNew, int previousIsDead) =>
        Hosts.Tasks.SwitchTo(previous, next, nextIsNew, previousIsDead);

    public static int wasm_snapshot_point(int result, long blocker, long freeMap, long freeBits) => NotImplemented;

    public static void wasm_dump_stacktrace(long buffer, long size)
    {
        if (size <= 0)
        {
            return;
        }

        // The host's stack is the kernel's: the methods are named after the kernel's functions
        byte[] trace = Encoding.UTF8.GetBytes(Environment.StackTrace);
        int length = (int)Math.Min(trace.Length, size - 1);
        var destination = Hosts.Memory.GetSpan(buffer, length + 1);
        trace.AsSpan(0, length).CopyTo(destination);
        destination[length] = 0;
    }

    // The kernel for several CPUs asks how many there are, and has each further one started: another instance of
    // its code on the same memory
    public static int wasm_cpu_count() => Hosts.CpuCount;

    public static int wasm_cpu_start(int cpu, long idle) => Hosts.StartCpu(cpu, idle);

    public static long wasm_init_flag() => 0;

    public static void wasm_stack_drop(long task) => Hosts.Tasks.Drop(task);

    public static int wasm_driver_console_size() => 0;

    public static long wasm_driver_net_init(long mac) => NoDevice;

    public static long wasm_driver_fb_init() => NoDevice;

    public static long wasm_driver_input_init() => NoDevice;

    public static long wasm_driver_sound_init() => NoDevice;

    public static int wasm_driver_vsock_init(int guestCid, int receiveMaximum) => NoDevice;

    public static int wasm_driver_shm_init(int requestSize) => NoDevice;

    public static int wasm_driver_virtio_init(int index) => NoDevice;

    public static long wasm_driver_camera_init() => NoDevice;

    public static int wasm_driver_serial_init() => NoDevice;

    public static int wasm_driver_bt_init() => NoDevice;

    public static int wasm_driver_usb_init() => NoDevice;

    public static int wasm_driver_block_info(int device, long info) => NoDevice;
}

/// <summary>
/// The contract with the kernel's CPU, without a CPU: everything that sets one up is accepted, and running user code
/// ends the boot with the report that the kernel got as far as starting a process.
/// </summary>
internal static class CpuStub
{
    public static void CpuInit(long cpu, long size, int abi)
    {
    }

    public static int Run(long cpu, long registers) => throw new KernelExitException(Hosts.UserModeReached);

    public static void SetPgd(long cpu, long pgd)
    {
    }

    public static void FlushAll(long cpu)
    {
    }

    public static void FlushRange(long cpu, long start, long end)
    {
    }

    public static void FlushIcache(long cpu, long address, long size)
    {
    }

    public static void ClearReservation(long cpu)
    {
    }

    public static long IsaSupported() => 0;

    public static long SetIsa(long cpu, long isa) => 0;

    public static void Reset(long cpu)
    {
    }

    public static int CounterIsClock(long cpu) => 0;

    public static int Crc32c(int crc, long pointer, long length)
    {
        uint value = (uint)crc;
        foreach (byte b in Hosts.Memory.GetSpan(pointer, checked((int)length)))
        {
            value = BitOperations.Crc32C(value, b);
        }

        return (int)value;
    }
}

/// <summary>The managed drivers of Rulidot's kernel, absent: each says that it has no device.</summary>
internal static class InputStub
{
    public static int Init(long device) => -19;
}

internal static class NetStub
{
    public static int Init(long device, int flags) => -19;
}

internal static class VsockStub
{
    public static int Init(int guestCid, int receiveMaximum) => -19;
}
