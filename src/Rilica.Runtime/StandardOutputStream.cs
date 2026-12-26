using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>
/// The standard output or the standard error of the process, with every error that the operating system answers. .NET's
/// (<see cref="Console.OpenStandardOutput()"/>) takes that of a pipe whose reader is gone for a success, so that a program
/// which writes until it is told to stop never does. (A <see cref="FileStream"/> is told, but writes a file at a place
/// that it counts itself: what another process writes to the same open file would be written over.)
/// </summary>
internal sealed unsafe partial class StandardOutputStream : Stream
{
    private const int Interrupted = 4, BrokenPipe = 32;

    private readonly nint _descriptor;

    private StandardOutputStream(nint descriptor) => _descriptor = descriptor;

    /// <summary>The stream of a descriptor.</summary>
    /// <param name="number">1 or 2.</param>
    public static Stream Open(int number)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return new StandardOutputStream(number);
        }

        // (a console and a file are never closed at the other end, and .NET's stream is as good for them)
        const uint Pipe = 3;
        if (OperatingSystem.IsWindows() && GetStdHandle(-10 - number) is not (0 or -1) and var handle && GetFileType(handle) == Pipe)
        {
            return new StandardOutputStream(handle);
        }

        return number == 1 ? Console.OpenStandardOutput() : Console.OpenStandardError();
    }

    /// <summary>Whether an error is that of a pipe whose reader is gone.</summary>
    public static bool IsClosedPipe(IOException error) => OperatingSystem.IsWindows()
        ? (error.HResult & 0xffff) is 109 or 232 or 233 && (error.HResult >>> 16) == 0x8007
        : error.HResult == BrokenPipe;

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        fixed (byte* start = buffer)
        {
            for (int written = 0; written < buffer.Length;)
            {
                written += Write(start + written, buffer.Length - written);
            }
        }
    }

    private int Write(byte* bytes, int count)
    {
        if (OperatingSystem.IsWindows())
        {
            return WriteFile(_descriptor, bytes, count, out int done, 0) ? done : throw ErrorOf(Marshal.GetLastPInvokeError(), Marshal.GetHRForLastWin32Error());
        }

        nint result = write((int)_descriptor, bytes, count);
        if (result >= 0)
        {
            return (int)result;
        }

        int error = Marshal.GetLastPInvokeError();
        if (error == (OperatingSystem.IsMacOS() ? 35 : 11))
        {
            // Another process that has the same open file does not wait for room in it (O_NONBLOCK), but this one does
            const short Output = 4;
            var entry = new PollEntry { Descriptor = (int)_descriptor, Events = Output };
            _ = OperatingSystem.IsMacOS() ? PollOnMacOS(&entry, 1, -1) : poll(&entry, 1, -1);
            return 0;
        }

        return error == Interrupted ? 0 : throw ErrorOf(error, error);

        static IOException ErrorOf(int number, int result) => new(Marshal.GetPInvokeErrorMessage(number), result);
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Flush()
    {
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    [StructLayout(LayoutKind.Sequential)]
    private struct PollEntry
    {
        public int Descriptor;
        public short Events, Happened;
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc", SetLastError = true)]
    private static partial nint write(int descriptor, byte* bytes, nint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(PollEntry* entries, nuint count, int milliseconds);

    // (nfds_t is of 32 bits there)
    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int PollOnMacOS(PollEntry* entries, uint count, int milliseconds);
#pragma warning restore IDE1006

    [LibraryImport("kernel32")]
    private static partial nint GetStdHandle(int kind);

    [LibraryImport("kernel32")]
    private static partial uint GetFileType(nint handle);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(nint handle, byte* bytes, int count, out int written, nint overlapped);
}
