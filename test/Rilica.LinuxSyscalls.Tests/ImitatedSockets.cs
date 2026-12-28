using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>The sockets of Linux, of which is said what those of another system would say.</summary>
internal abstract class ImitatedSockets : LinuxSockets
{
    /// <summary>Waits as Linux does, and then says what another system would.</summary>
    /// <param name="ask">What is asked in its place.</param>
    /// <param name="find">What is found for what was asked and what Linux says.</param>
    protected static long Poll(
        Span<HostKernel.PollEntry> entries, TimeSpan? time, Func<short, short> ask, Func<HostKernel.PollEntry, short> find)
    {
        var asked = new HostKernel.PollEntry[entries.Length];
        for (int i = 0; i < asked.Length; i++)
        {
            asked[i] = entries[i] with { Asked = ask(entries[i].Asked) };
        }

        long result = HostKernel.Poll(asked, time);
        if (result < 0)
        {
            return result;
        }

        result = 0;
        for (int i = 0; i < asked.Length; i++)
        {
            entries[i].Found = find(entries[i] with { Found = asked[i].Found });
            result += entries[i].Found != 0 ? 1 : 0;
        }

        return result;
    }
}

/// <summary>Sockets that are waited for as macOS does it (XNU's <c>poll</c>, which is made of its <c>kqueue</c>).</summary>
internal sealed unsafe class MacOSLikeSockets : ImitatedSockets
{
    private const int Reading = HostKernel.PollInput | HostKernel.PollPriority | HostKernel.PollHangUp;

    public override long Poll(Span<HostKernel.PollEntry> entries, TimeSpan? time)
    {
        // Of several entries with one descriptor the last that asks to read is answered, and the last that asks to write
        var (read, written) = (new HashSet<int>(), new HashSet<int>());
        for (int i = entries.Length - 1; i >= 0; i--)
        {
            ref var entry = ref entries[i];
            entry.Asked = (short)((entry.Asked & ~PollEnd) | ((entry.Asked & PollEnd) != 0 ? HostKernel.PollHangUp : 0));
            if ((entry.Asked & Reading) != 0 && !read.Add(entry.Descriptor))
            {
                entry.Asked &= ~Reading;
            }

            if ((entry.Asked & HostKernel.PollOutput) != 0 && !written.Add(entry.Descriptor))
            {
                entry.Asked &= ~HostKernel.PollOutput;
            }
        }

        // Who asks for the end is woken by anything to read, and is told nothing then
        return Poll(
            entries, time,
            static asked => (short)((asked & ~HostKernel.PollHangUp) | ((asked & Reading) != 0 ? HostKernel.PollInput | PollEnd : 0)),
            static entry =>
            {
                bool sendsNoMore = (entry.Asked & Reading) != 0 && (entry.Found & (PollEnd | HostKernel.PollHangUp)) != 0;
                bool takesNoMore = (entry.Asked & HostKernel.PollOutput) != 0
                    && ((entry.Found & HostKernel.PollHangUp) != 0 || ((entry.Found & HostKernel.PollError) != 0 && IsPipe(entry.Descriptor)));
                return (short)(
                    sendsNoMore || takesNoMore ? HostKernel.PollHangUp | (sendsNoMore ? entry.Asked & Reading : 0)
                    : entry.Found & entry.Asked);
            });
    }

    /// <summary>Sends, and says of a socket of files whose receiver has no room for the message that there is none, and not to try again.</summary>
    public override long Send(SafeHandle socket, ref HostKernel.Message message, int flags)
    {
        const int SocketLevel = 1, SocketType = 3, SocketFamily = 39;
        long result = base.Send(socket, ref message, flags);
        int type = 0, family = 0, length = sizeof(int);
        return result == -(long)LinuxErrno.Again
            && GetOption(socket, SocketLevel, SocketType, &type, ref length) >= 0 && type == Datagram
            && GetOption(socket, SocketLevel, SocketFamily, &family, ref length) >= 0 && family == FamilyUnix ? -(long)LinuxErrno.NoBufferSpace : result;
    }

    /// <summary>Whether it is a pipe, of which nobody reading any more is no error there.</summary>
    private static bool IsPipe(int descriptor)
    {
        const int Kind = 0xf000, Pipe = 0x1000;
        using var handle = new SafeFileHandle(descriptor, ownsHandle: false);
        return HostKernel.GetStatus(handle, out var status) == 0 && (status.Mode & Kind) == Pipe;
    }

    public override short GetEnd(SafeHandle socket, short found, bool isShut, out LinuxErrno error) => GetEndByHalves(socket, found, out error);
}

/// <summary>Sockets that are waited for as Windows does it (<c>WSAPoll</c>).</summary>
internal sealed class WindowsLikeSockets : ImitatedSockets
{
    public override bool WaitsForOthers => false;

    // The end of the other side is always told, whatever is asked for, and as an end alone
    public override long Poll(Span<HostKernel.PollEntry> entries, TimeSpan? time) => Poll(
        entries, time,
        static asked => (short)(asked | PollEnd),
        static entry => (short)((entry.Found & ~PollEnd & entry.Asked)
            | (entry.Found & HostKernel.PollError)
            | ((entry.Found & (PollEnd | HostKernel.PollHangUp)) != 0 ? HostKernel.PollHangUp : 0)));

    public override short GetEnd(SafeHandle socket, short found, bool isShut, out LinuxErrno error) => GetEndByReading(socket, found, isShut, out error);
}
