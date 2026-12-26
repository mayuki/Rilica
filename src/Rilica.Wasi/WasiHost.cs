using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rilica.Runtime;

namespace Rilica.Wasi;

/// <summary>Fills a buffer with bytes that cannot be foreseen.</summary>
public delegate void WasiRandomSource(Span<byte> buffer);

/// <summary>
/// What a program built for WASI (<c>wasi_snapshot_preview1</c>, the interface wasi-libc is written to) asks of its
/// host: its arguments and environment, clocks, random bytes, the standard streams, and files under the directories
/// the host opens for it. The program is one that <c>rilica compile</c> made of wasm32 bitcode with the module's
/// imports bound to <see cref="WasiSnapshotPreview1"/>.
/// </summary>
/// <remarks>
/// <para>
/// The functions the program calls are static methods, and find their host by the thread: the one that
/// <see cref="Run"/> or <see cref="Enter"/> made the thread's, or <see cref="Default"/> for a thread that has none.
/// </para>
/// <para>
/// A path is kept under the directory it is opened in by its text alone (<c>..</c> does not leave it). A symbolic
/// link of the host's file system is followed wherever it leads: the directories given to a program should hold
/// none that leave them.
/// </para>
/// </remarks>
public sealed partial class WasiHost : IDisposable
{
    [ThreadStatic]
    private static WasiHost? t_current;

    private readonly LinearMemory _memory;
    private TimeProvider _time = TimeProvider.System;
    private long _started;

    public WasiHost(LinearMemory memory)
    {
        _memory = memory;
        _started = _time.GetTimestamp();
        _descriptors =
        [
            new StreamDescriptor(StandardStreams.OpenInput(), !Console.IsInputRedirected),
            new StreamDescriptor(StandardStreams.OpenOutput(1), !Console.IsOutputRedirected),
            new StreamDescriptor(StandardStreams.OpenOutput(2), !Console.IsErrorRedirected),
        ];
        for (int i = 0; HostProcess.ClosedStreams >> i != 0; i++)
        {
            if ((HostProcess.ClosedStreams & (1 << i)) != 0)
            {
                _descriptors[i] = null;
            }
        }
    }

    /// <summary>The host of the threads that entered none: a program that is called from any thread has its host here.</summary>
    public static WasiHost? Default { get; set; }

    /// <summary>The host of the program that this thread runs.</summary>
    internal static WasiHost Current =>
        t_current ?? Default ?? throw new InvalidOperationException(
            "A program called WASI on a thread that has no host: call it inside WasiHost.Run or WasiHost.Enter, or set WasiHost.Default.");

    /// <summary>The program's arguments, its name first.</summary>
    public List<string> Arguments { get; } = [];

    /// <summary>The program's environment.</summary>
    public Dictionary<string, string> EnvironmentVariables { get; } = new(StringComparer.Ordinal);

    /// <summary>What the program reads as its standard input: the process's, until it is set.</summary>
    public Stream StandardInput
    {
        get => StandardStream(0);
        set => _descriptors[0] = new StreamDescriptor(value, isTerminal: false);
    }

    /// <summary>What the program writes as its standard output: the process's, until it is set.</summary>
    public Stream StandardOutput
    {
        get => StandardStream(1);
        set => _descriptors[1] = new StreamDescriptor(value, isTerminal: false);
    }

    /// <summary>What the program writes as its standard error: the process's, until it is set.</summary>
    public Stream StandardError
    {
        get => StandardStream(2);
        set => _descriptors[2] = new StreamDescriptor(value, isTerminal: false);
    }

    private Stream StandardStream(int descriptor) =>
        (_descriptors[descriptor] as StreamDescriptor)?.Stream ?? throw new InvalidOperationException("The stream is closed.");

    /// <summary>The clocks the program reads: the system's, until it is set.</summary>
    public TimeProvider TimeProvider
    {
        get => _time;
        set
        {
            _time = value;
            _started = value.GetTimestamp();
        }
    }

    /// <summary>Where the program's random bytes come from: the system's generator, until it is set.</summary>
    public WasiRandomSource Random { get; set; } = RandomNumberGenerator.Fill;

    /// <summary>How the program waits for a time to pass: the thread sleeps, until it is set.</summary>
    /// <remarks>(A thread sleeps for whole milliseconds and leaves a fraction out, where a program is not to go on before its time.)</remarks>
    public Action<TimeSpan> Sleep { get; set; } = static time => Thread.Sleep(TimeSpan.FromMilliseconds(Math.Ceiling(time.TotalMilliseconds)));

    /// <summary>
    /// Whether a write that nobody can read any more ends the program, as it ends a process (<c>yes | head</c>). WASI has no
    /// signals, and a program is told by the error alone otherwise.
    /// </summary>
    internal bool EndsWithItsPipe { get; set; }

    /// <summary>
    /// Runs the program's start (the exported <c>_start</c>) with this host as the thread's, and returns the code
    /// the program ended with: what it passed to <c>exit</c>, or 0 when its <c>main</c> returned.
    /// </summary>
    public int Run(Action start)
    {
        using var scope = Enter();
        try
        {
            start();
            return 0;
        }
        catch (WasiExitException exit)
        {
            return exit.ExitCode;
        }
        finally
        {
            foreach (var descriptor in _descriptors)
            {
                (descriptor as StreamDescriptor)?.Stream.Flush();
            }
        }
    }

    /// <summary>Makes this host the thread's until what is returned is disposed: for a program that is called more than once.</summary>
    public Scope Enter()
    {
        var previous = t_current;
        t_current = this;
        return new Scope(previous);
    }

    /// <summary>The time for which a host is its thread's.</summary>
    public readonly struct Scope : IDisposable
    {
        private readonly WasiHost? _previous;

        internal Scope(WasiHost? previous) => _previous = previous;

        public void Dispose() => t_current = _previous;
    }

    public void Dispose()
    {
        for (int i = 3; i < _descriptors.Count; i++)
        {
            _descriptors[i]?.Dispose();
            _descriptors[i] = null;
        }
    }

    // ---- The memory ----

    private Span<byte> Bytes(int address, int length) => _memory.GetSpan((uint)address, length);

    private int ReadInt32(int address) => BinaryPrimitives.ReadInt32LittleEndian(Bytes(address, 4));

    private long ReadInt64(int address) => BinaryPrimitives.ReadInt64LittleEndian(Bytes(address, 8));

    private void WriteInt32(int address, int value) => BinaryPrimitives.WriteInt32LittleEndian(Bytes(address, 4), value);

    private void WriteInt64(int address, long value) => BinaryPrimitives.WriteInt64LittleEndian(Bytes(address, 8), value);

    private string ReadString(int address, int length) => Encoding.UTF8.GetString(Bytes(address, length));

    /// <summary>What an exception of the host's own work is to the program, or null for one that is not the program's to see.</summary>
    internal static WasiErrno? ErrnoOf(Exception exception) => exception switch
    {
        // (EBADF, of the same number on Linux and macOS: a standard stream that is open for the other direction only)
        UnauthorizedAccessException { InnerException.HResult: 9 } or IOException { HResult: 9 } => WasiErrno.BadDescriptor,
        FileNotFoundException or DirectoryNotFoundException => WasiErrno.NoEntry,
        UnauthorizedAccessException => WasiErrno.Access,
        PathTooLongException => WasiErrno.NameTooLong,

        // A pointer of the program's that is outside its memory
        TrapException => WasiErrno.Fault,
        NotSupportedException => WasiErrno.NotSupported,
        ObjectDisposedException => WasiErrno.BadDescriptor,
        ArgumentException => WasiErrno.Invalid,
        IOException error => StandardOutputStream.IsClosedPipe(error) ? WasiErrno.BrokenPipe : WasiErrno.IO,
        _ => null,
    };

    // ---- Arguments and environment ----

    private byte[][] ArgumentBytes() => [.. Arguments.Select(HostProcess.BytesOf)];

    private byte[][] EnvironmentBytes() => [.. EnvironmentVariables.Select(static v => Encoding.UTF8.GetBytes($"{v.Key}={v.Value}\0"))];

    internal WasiErrno ArgsSizesGet(int count, int size) => SizesGet(ArgumentBytes(), count, size);

    internal WasiErrno ArgsGet(int pointers, int buffer) => StringsGet(ArgumentBytes(), pointers, buffer);

    internal WasiErrno EnvironSizesGet(int count, int size) => SizesGet(EnvironmentBytes(), count, size);

    internal WasiErrno EnvironGet(int pointers, int buffer) => StringsGet(EnvironmentBytes(), pointers, buffer);

    private WasiErrno SizesGet(byte[][] strings, int count, int size)
    {
        WriteInt32(count, strings.Length);
        WriteInt32(size, strings.Sum(static s => s.Length));
        return WasiErrno.Success;
    }

    private WasiErrno StringsGet(byte[][] strings, int pointers, int buffer)
    {
        foreach (byte[] text in strings)
        {
            WriteInt32(pointers, buffer);
            text.CopyTo(Bytes(buffer, text.Length));
            pointers += 4;
            buffer += text.Length;
        }

        return WasiErrno.Success;
    }

    // ---- Clocks, random bytes, waiting ----

    private const int ClockRealtime = 0, ClockMonotonic = 1, ClockProcessCpu = 2, ClockThreadCpu = 3;

    /// <summary>A clock's time in nanoseconds, or null for a clock there is none of.</summary>
    private long? Now(int clock) => clock switch
    {
        ClockRealtime => (_time.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * 100,

        // The time the program has run for stands for the time its processor has worked for it
        ClockMonotonic or ClockProcessCpu or ClockThreadCpu =>
            (long)((Int128)(_time.GetTimestamp() - _started) * 1_000_000_000 / _time.TimestampFrequency),
        _ => null,
    };

    internal WasiErrno ClockTimeGet(int clock, int time)
    {
        if (Now(clock) is not { } now)
        {
            return WasiErrno.Invalid;
        }

        WriteInt64(time, now);
        return WasiErrno.Success;
    }

    internal WasiErrno ClockResGet(int clock, int resolution)
    {
        if (Now(clock) is null)
        {
            return WasiErrno.Invalid;
        }

        WriteInt64(resolution, clock == ClockRealtime ? 100 : Math.Max(1, 1_000_000_000 / _time.TimestampFrequency));
        return WasiErrno.Success;
    }

    internal WasiErrno RandomGet(int buffer, int length)
    {
        Random(Bytes(buffer, length));
        return WasiErrno.Success;
    }

    private const int SubscriptionSize = 48, EventSize = 32;
    private const byte EventClock = 0, EventRead = 1, EventWrite = 2;

    /// <summary>
    /// Waits for the first of what the program subscribes to: a time (C's <c>sleep</c>), or a descriptor to be ready
    /// (<c>poll</c>, <c>select</c>), which every descriptor of this host is taken to be.
    /// </summary>
    internal WasiErrno PollOneoff(int subscriptions, int events, int count, int stored)
    {
        if (count <= 0)
        {
            return WasiErrno.Invalid;
        }

        long shortest = long.MaxValue;
        bool anyDescriptor = false;
        var waits = new long[count];
        for (int i = 0; i < count; i++)
        {
            int subscription = subscriptions + i * SubscriptionSize;
            if (Bytes(subscription + 8, 1)[0] != EventClock)
            {
                anyDescriptor = true;
                continue;
            }

            if (Now(ReadInt32(subscription + 16)) is not { } now)
            {
                return WasiErrno.Invalid;
            }

            // A time is one from now, or one of the clock's (the flag at 40)
            long timeout = ReadInt64(subscription + 24);
            bool isAbsolute = (BinaryPrimitives.ReadUInt16LittleEndian(Bytes(subscription + 40, 2)) & 1) != 0;
            waits[i] = Math.Max(0, isAbsolute ? timeout - now : timeout);
            shortest = Math.Min(shortest, waits[i]);
        }

        if (!anyDescriptor && shortest > 0)
        {
            Sleep(TimeSpan.FromTicks(shortest / 100));
        }

        int written = 0;
        for (int i = 0; i < count; i++)
        {
            int subscription = subscriptions + i * SubscriptionSize;
            byte type = Bytes(subscription + 8, 1)[0];
            if (type == EventClock ? anyDescriptor || waits[i] > shortest : type is not (EventRead or EventWrite))
            {
                continue;
            }

            var @event = Bytes(events + written * EventSize, EventSize);
            @event.Clear();
            Bytes(subscription, 8).CopyTo(@event);
            if (type != EventClock && Get(ReadInt32(subscription + 16)) is null)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(@event[8..], (ushort)WasiErrno.BadDescriptor);
            }

            @event[10] = type;
            written++;
        }

        WriteInt32(stored, written);
        return WasiErrno.Success;
    }
}
