using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The place in a file that a program reads and writes at, and whether it writes behind the end (<c>O_APPEND</c>): they are
/// the operating system's, which other processes that have the same open file see and change.
/// </summary>
public abstract partial class FilePlaceTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-place-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string At(string name) => Path.Combine(_directory, name);

    // (Windows has two open one file only where each allows what the other does)
    private SafeFileHandle Open(string name) => File.OpenHandle(At(name), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

    private string Text(string name)
    {
        using var reader = new StreamReader(new FileStream(Open(name), FileAccess.Read));
        return reader.ReadToEnd();
    }

    private LinuxProgram Build(string source)
    {
        var program = LinuxProgram.BuildFreestanding(
            """
            static char buffer[64];
            struct vector { const void *base; long length; };
            long get(long fd, long count) { return read_from(fd, buffer, count) == count ? buffer[0] : -1; }
            long read_some(long fd) { return read_from(fd, buffer, sizeof buffer); }
            long put(long fd) { return write_to(fd, "ab"); }
            long seek(long fd, long offset, long whence) { return CALL(62, fd, offset, whence, 0, 0); }
            long control(long fd, long command, long argument) { return CALL(25, fd, command, argument, 0, 0); }

            """ + source, model);
        program.Host.RootDirectory = _directory;
        return program;
    }

    /// <summary>Has a program read and write a file as its standard input, which the test has open as well.</summary>
    private SafeFileHandle Share(LinuxProgram program, string text)
    {
        File.WriteAllText(At("shared"), text);
        var file = Open("shared");
        program.Host.SetProcessFile(0, file, Stream.Null);
        return file;
    }

    [Fact]
    public void IsTheOneThatTheSystemHas()
    {
        using var program = Build(
            """
            long elsewhere(void)
            {
                // What has a place of its own, and the length of the file, leave it where it is
                if (CALL(67, 0, buffer, 1, 2, 0) != 1 || buffer[0] != '2' || CALL(68, 0, "Z", 1, 1, 0) != 1) return 1;
                if (CALL(223, 0, 2, 0, 1, 0)) return 3; // (posix_fadvise)
                return CALL(46, 0, 4, 0, 0, 0) || CALL(46, 0, 12, 0, 0, 0) ? 2 : 0;
            }
            """);
        using var file = Share(program, "0123456789");

        Assert.Equal('0', program.Call<long>("get", 0L, 3L));
        Assert.Equal(3, PlaceOf(file));
        Move(file, 5);
        Assert.Equal('5', program.Call<long>("get", 0L, 1L));
        Assert.Equal(2, program.Call<long>("put", 0L));
        Assert.Equal((8, "01234 5ab 89"), (PlaceOf(file), Text("shared").Insert(5, " ").Insert(9, " ")));

        Assert.Equal(0, program.Call<long>("elsewhere"));
        Assert.Equal(8, PlaceOf(file));
        Assert.Equal((8, 12, 9), (program.Call<long>("seek", 0L, 0L, 1L), program.Call<long>("seek", 0L, 0L, 2L), program.Call<long>("seek", 0L, -3L, 1L)));
        Assert.Equal(9, PlaceOf(file));
        Assert.Equal((-22, -22), (program.Call<long>("seek", 0L, -1L, 0L), program.Call<long>("seek", 0L, 0L, 7L)));
        Assert.Equal("0Z23\0\0\0\0\0\0\0\0", Text("shared"));
    }

    [Fact]
    public void IsBehindWhatOthersAddWithAppend()
    {
        using var program = Build(
            """
            long put_parts(void)
            {
                struct vector parts[] = { { "c", 1 }, { "", 0 }, { "de", 2 } };
                return CALL(66, 0, parts, 3, 0, 0);
            }
            """);
        using var file = Share(program, "0123");
        const long GetFlags = 3, SetFlags = 4, ReadWrite = 2, Append = 0x400;

        Assert.Equal((ReadWrite, 0, ReadWrite | Append), (Control(GetFlags), Control(SetFlags, Append), Control(GetFlags)));
        using (var other = Open("shared"))
        {
            RandomAccess.Write(other, "xy"u8, 4);
        }

        Assert.Equal((2, 3), (program.Call<long>("put", 0L), program.Call<long>("put_parts")));
        Assert.Equal(("0123xyabcde", 11), (Text("shared"), PlaceOf(file)));

        Assert.Equal((0, ReadWrite), (Control(SetFlags), Control(GetFlags)));
        Move(file, 1);
        Assert.Equal((2, "0ab3xyabcde"), (program.Call<long>("put", 0L), Text("shared")));

        long Control(long command, long argument = 0) => program.Call<long>("control", 0L, command, argument);
    }

    [Fact]
    public void IsBehindTheEndWhereverACallNamesAnother()
    {
        File.WriteAllText(At("log"), "0123");
        using var program = Build(
            """
            long check(void)
            {
                struct vector parts[] = { { "X", 1 }, { "", 0 }, { "YZ", 2 } };
                long log = open_at("log", 02002);
                if (read_from(log, buffer, 1) != 1) return 1;
                if (CALL(68, log, "W", 1, 1, 0) != 1 || CALL(70, log, parts, 3, 0, 0) != 3) return 2; // (pwrite, pwritev)
                if (CALL(68, log, "W", 1, -1, 0) != -22 || CALL(67, log, buffer, 1, 2, 0) != 1 || buffer[0] != '2') return 3;
                if (seek(log, 0, 1) != 1) return 4;

                // Without O_APPEND it is where the call says
                return control(log, 4, 0) || CALL(68, log, "V", 1, 1, 0) != 1 || seek(log, 0, 1) != 1 ? 5 : 0;
            }
            """);
        Assert.Equal((0, "0V23WXYZ"), (program.Call<long>("check"), Text("log")));
    }

    [Fact]
    public void IsBehindTheEndOfAStreamThatIsOpenedForThat()
    {
        // (whose flags are the system's, which the host has not set: `program >> log`)
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows does not tell what a file was opened for.");
        using var program = Build("long check(void) { return CALL(68, 0, \"Z\", 1, 1, 0); }");
        using var file = Share(program, "0123");
        Assert.Equal(0, HostKernel.SetFileFlags(file, append: true, nonBlocking: false));
        Assert.Equal((1, "0123Z"), (program.Call<long>("check"), Text("shared")));
    }

    [Fact]
    public async Task IsOneForOutputAndErrorsThatGoToOneFile()
    {
        // (`program > out 2>&1`: two descriptors of the process, and one open file)
        const int Count = 2000;
        const long GetFlags = 3, SetFlags = 4, Append = 0x400;
        using var program = Build(
            """
            long put_at_start(long count) { while (count-- > 0) if (CALL(68, 1, "#", 1, 0, 0) != 1) return 1; return 0; }
            long put_errors(long count) { while (count-- > 0) if (put(2) != 2) return 1; return 0; }
            """);
        File.WriteAllText(At("out"), "");
        using var output = Open("out");
        using var errors = Duplicate(output);
        program.Host.SetProcessFile(1, output, Stream.Null);
        program.Host.SetProcessFile(2, errors, Stream.Null);

        Assert.Equal((2, 2, 4), (program.Call<long>("put", 1L), program.Call<long>("put", 2L), program.Call<long>("seek", 1L, 0L, 1L)));
        var first = OnItsOwnThread(() => program.Call<long>("put_at_start", (long)Count));
        var second = OnItsOwnThread(() => program.Call<long>("put_errors", (long)Count));
        Assert.Equal((0, 0), (await first, await second));
        Assert.Equal("#bab" + string.Concat(Enumerable.Repeat("ab", Count)), Text("out"));

        Assert.Equal(0, program.Call<long>("control", 1L, SetFlags, Append));
        Assert.Equal(Append, program.Call<long>("control", 2L, GetFlags, 0L) & Append);
    }

    [Fact]
    public void IsOfAFileThatMayBeUsedAsItWasOpened()
    {
        File.WriteAllText(At("file"), "0123");
        using var program = Build(
            """
            long check(void)
            {
                // (O_TRUNC empties a file that is open to be read)
                long emptied = open_at("file", 01000), written = open_at("file", 1);
                if (write_to(emptied, "a") != -9 || CALL(46, emptied, 1, 0, 0, 0) != -22 || read_from(emptied, buffer, 4) != 0) return 1;
                return read_from(written, buffer, 1) != -9 || CALL(67, written, buffer, 1, 0, 0) != -9 || write_to(written, "b") != 1;
            }
            """);
        Assert.Equal((0, "b"), (program.Call<long>("check"), Text("file")));
    }

    [Fact]
    public async Task IsWaitedForWithoutKeepingOtherThreads()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no pipes among its files.");
        using (var make = Process.Start("mkfifo", [At("pipe")]))
        {
            await make.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        using var program = Build(
            """
            long open_pipe(long flags) { return open_at("pipe", flags); }
            long read_at(long fd, long place) { return CALL(67, fd, buffer, 1, place, 0); }
            """);
        const long NonBlocking = 0x800, WouldBlock = -11, NotSeekable = -29;

        // Nobody writes to it yet, and it is opened and read all the same (O_NONBLOCK)
        long reader = program.Call<long>("open_pipe", NonBlocking);
        Assert.Equal((3, 0, NonBlocking), (reader, program.Call<long>("read_some", reader), program.Call<long>("control", reader, 3L, 0L)));
        using var writer = new FileStream(At("pipe"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
        Assert.Equal(WouldBlock, program.Call<long>("read_some", reader));
        Assert.Equal((NotSeekable, NotSeekable), (program.Call<long>("seek", reader, 0L, 1L), program.Call<long>("read_at", reader, 0L)));

        Assert.Equal(0, program.Call<long>("control", reader, 4L, 0L));
        var read = OnItsOwnThread(() => program.Call<long>("read_some", reader));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        var other = OnItsOwnThread(() => program.Call<long>("control", reader, 3L, 0L));
        Assert.Equal(0, await other.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.False(read.IsCompleted);
        writer.Write("text"u8);
        Assert.Equal(4, await read);
    }

    [Fact]
    public async Task IsNotKeptByWhatWaitsForAStreamToBeRead()
    {
        using var program = Build("long check(void) { return close_it(open_at(\"/\", 0)); }");
        using var output = new StuckStream();
        program.Host.StandardOutput = output;
        var write = OnItsOwnThread(() => program.Call<long>("put", 1L));
        Assert.True(output.IsAsked.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var other = OnItsOwnThread(() => program.Call<long>("check"));
        Assert.Equal(0, await other.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        output.IsRead.Set();
        Assert.Equal(2, await write);
    }

    /// <summary>(The threads of the pool may all be with other tests that wait, and none of them free for many seconds.)</summary>
    private static Task<long> OnItsOwnThread(Func<long> call) =>
        Task.Factory.StartNew(call, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>What is written to it waits until it is read.</summary>
    private sealed class StuckStream : MemoryStream
    {
        public ManualResetEventSlim IsAsked { get; } = new();
        public ManualResetEventSlim IsRead { get; } = new();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            IsAsked.Set();
            IsRead.Wait();
        }

        protected override void Dispose(bool disposing)
        {
            IsRead.Set();
            base.Dispose(disposing);
        }
    }

    private static long PlaceOf(SafeFileHandle file) => Move(file, 0, from: 1);

    /// <summary>Moves the place that the system has, as another process would.</summary>
    private static long Move(SafeFileHandle file, long offset, int from = 0) =>
        !OperatingSystem.IsWindows() ? lseek(file, offset, from)
        : SetFilePointerEx(file, offset, out long place, from) ? place : throw new InvalidOperationException(Marshal.GetLastPInvokeErrorMessage());

    /// <summary>Another descriptor of the same open file, as a shell makes one.</summary>
    private static SafeFileHandle Duplicate(SafeFileHandle file)
    {
        const uint SameAccess = 2;
        return !OperatingSystem.IsWindows() ? new SafeFileHandle(dup(file), ownsHandle: true)
            : DuplicateHandle(-1, file, -1, out nint handle, 0, inherit: false, SameAccess) ? new SafeFileHandle(handle, ownsHandle: true)
            : throw new InvalidOperationException(Marshal.GetLastPInvokeErrorMessage());
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc", SetLastError = true)]
    private static partial long lseek(SafeFileHandle file, long offset, int from);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int dup(SafeFileHandle file);
#pragma warning restore IDE1006

    // (-1 is this process)
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(
        nint from, SafeFileHandle file, nint to, out nint made, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFilePointerEx(SafeFileHandle file, long offset, out long place, int from);
}

public sealed class IsolatedFilePlaceTests() : FilePlaceTests(AddressModel.Isolated);

public sealed class HostAddressFilePlaceTests() : FilePlaceTests(AddressModel.Host);
