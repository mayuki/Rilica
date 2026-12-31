using System.Buffers;
using System.Runtime.CompilerServices;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// The console of Windows that a program is in, by its standard streams or by /dev/tty. It is asked now and then whether a key was
// pressed, as is all of Windows' that nobody tells of.
internal sealed unsafe partial class EmulatedDescriptors
{
    public override HostDescriptor OpenConsole(int accessMode) => new ConsoleFile(this, Console!.Value.Terminal, accessMode);

    public override HostDescriptor FindConsole(int number)
    {
        lock (_lock)
        {
            return FileOf(null, number);
        }
    }

    /// <summary>A console as a program has it open.</summary>
    private sealed class ConsoleFile(EmulatedDescriptors owner, ConsoleTerminal console, int accessMode) : OpenFile(owner, SystemKind.Terminal)
    {
        private const int LargestRead = 1 << 16, OnlyReads = 0, OnlyWrites = 1;

        private readonly ConsoleStream _output = console.OpenOutput();

        protected override int AccessMode => accessMode;
        public override bool TellsWhenAsked => true;
        public override bool IsUsedHereAlone => false;

        public override short Look() => (short)(HostKernel.PollOutput | (console.IsReadable ? HostKernel.PollInput : 0));

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            if (accessMode == OnlyReads)
            {
                return -(long)LinuxErrno.BadDescriptor;
            }

            lock (_output)
            {
                foreach (var buffer in buffers)
                {
                    _output.Write(new ReadOnlySpan<byte>(buffer.Start, (int)buffer.Length));
                }
            }

            return SizeOf(buffers);
        }

        // ---- Reading ----

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers) =>
            accessMode == OnlyWrites ? -(long)LinuxErrno.BadDescriptor : Read(buffers, static (file, to) => file.Read(to))!.Value;

        public override long? ReadLine(ReadOnlySpan<HostKernel.Buffer> buffers) =>
            IsNonBlocking || accessMode == OnlyWrites ? null : Read(buffers, static (file, to) => file.Console.ReadLine(to));

        private ConsoleTerminal Console => console;

        private long? Read(ReadOnlySpan<HostKernel.Buffer> buffers, Func<ConsoleFile, byte[], long?> read)
        {
            int size = (int)Math.Min(SizeOf(buffers), LargestRead);
            if (size == 0)
            {
                return 0;
            }

            // (one read gives one line at the most, wherever the program wants the parts of it)
            byte[] bytes = new byte[size];
            long? result = read(this, bytes);
            var rest = bytes.AsSpan(0, (int)Math.Max(result ?? 0, 0));
            foreach (var buffer in buffers)
            {
                int count = Math.Min(rest.Length, (int)Math.Min(buffer.Length, LargestRead));
                rest[..count].CopyTo(new Span<byte>(buffer.Start, count));
                rest = rest[count..];
            }

            return result is null ? null : HasUsed(HostKernel.PollInput, result.Value);
        }

        /// <summary>Reads as the terminal's settings have it, which another thread may change meanwhile.</summary>
        private long? Read(byte[] to)
        {
            while (true)
            {
                var (count, time) = console.Patience;
                int enough = Math.Clamp(count, 1, to.Length);
                if (!console.Has(1) || (time is null && !console.Has(enough)))
                {
                    if (count == 0 && time == TimeSpan.Zero)
                    {
                        return 0;
                    }

                    if (IsNonBlocking && !console.Has(1))
                    {
                        return -(long)LinuxErrno.Again;
                    }

                    // (a time that goes with a number is that between two bytes, and does not begin before the first)
                    if (!IsNonBlocking && WaitFor(time is null ? enough : 1, count == 0 ? time : null) is not LinuxErrno.None and var end)
                    {
                        if (end == LinuxErrno.Again)
                        {
                            return 0;
                        }

                        if (!console.Has(1))
                        {
                            return -(long)end;
                        }
                    }
                }

                if (count > 1 && time is not null && !IsNonBlocking)
                {
                    for (int has = console.Count; has < enough && WaitFor(has + 1, time) == LinuxErrno.None; has = console.Count)
                    {
                    }
                }

                if (console.Read(to) is { } read)
                {
                    return read;
                }
            }
        }

        /// <remarks>
        /// This asks for what a console always has, and looks for the bytes itself: that it can be read is said of <c>VMIN</c> of them, and
        /// a read may be for fewer.
        /// </remarks>
        private LinuxErrno WaitFor(int count, TimeSpan? time) => Owner.WaitFor(this, HostKernel.PollOutput, time, () => console.Has(count));

        // ---- Settings ----

        public override long Control(uint request, void* argument)
        {
            const uint Get = 0x5401, Set = 0x5402, SetAndDrop = 0x5404, GetWithSpeeds = 0x802c542a, SetWithSpeeds = 0x402c542b, SetWithSpeedsAndDrop = 0x402c542d;
            const uint StandStill = 0x540a, Drop = 0x540b, WindowSize = 0x5413, SetWindowSize = 0x5414, Waiting = 0x541b, Written = 0x5411;
            switch (request)
            {
                case Get or GetWithSpeeds:
                    Unsafe.WriteUnaligned(argument, console.Settings);
                    if (request == GetWithSpeeds)
                    {
                        const int Speed = 38400;
                        new Span<int>((byte*)argument + sizeof(TerminalSettings), 2).Fill(Speed);
                    }

                    return 0;

                // (what was written is shown by now, for which TCSETSW waits)
                case >= Set and <= SetAndDrop or >= SetWithSpeeds and <= SetWithSpeedsAndDrop:
                    console.Change(Unsafe.ReadUnaligned<TerminalSettings>(argument), drops: request is SetAndDrop or SetWithSpeedsAndDrop);
                    return 0;

                case HostKernel.SendBreak or HostKernel.SendLongBreak or HostKernel.TakeTerminal:
                    return 0;

                case StandStill:
                    return (nint)argument is >= 0 and <= 3 ? 0 : -(long)LinuxErrno.Invalid;

                case Drop:
                    const int Input = 0, Both = 2;
                    if ((nint)argument is < Input or > Both)
                    {
                        return -(long)LinuxErrno.Invalid;
                    }

                    if ((nint)argument is Input or Both)
                    {
                        console.Drop();
                    }

                    return 0;

                case HostKernel.GiveTerminalUp:
                    return -(long)LinuxErrno.NotPermitted;

                case WindowSize:
                    var (rows, columns) = console.WindowSize;
                    ReadOnlySpan<ushort> size = [rows, columns, 0, 0];
                    size.CopyTo(new Span<ushort>(argument, size.Length));
                    return 0;

                // (whoever sits before the window says how large it is)
                case SetWindowSize:
                    return (((ushort*)argument)[0], ((ushort*)argument)[1]) == console.WindowSize ? 0 : -(long)LinuxErrno.Invalid;

                case Waiting:
                    *(int*)argument = console.Count;
                    return 0;

                case Written:
                    *(int*)argument = 0;
                    return 0;

                default:
                    return base.Control(request, argument);
            }
        }
    }
}
