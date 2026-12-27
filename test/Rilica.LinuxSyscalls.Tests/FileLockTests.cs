using System.Diagnostics;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The locks that a program has on ranges of a file (<c>fcntl</c>), against another process that has the file open:
/// they are the operating system's, so that a database is safe with both.
/// </summary>
public abstract class FileLockTests : IDisposable
{
    private const string Source =
        """
        struct flock { short type, whence; long start, length; int process; };
        static struct flock lock;
        static long file, second;

        static long ask(long fd, long command, long type, long start, long length)
        {
            lock = (struct flock){ (short)type, 0, start, length, 0 };
            return CALL(25, fd, command, &lock, 0, 0);
        }

        long open_file(long flags) { return file = open_at("data", flags); }
        long open_second(void) { return second = open_at("data", 2); }
        long open_beside(void) { return second = open_at("beside", 0102); }
        long close_file(void) { return close_it(file); }
        long close_second(void) { return close_it(second); }
        long take(long type, long start, long length) { return ask(file, 6, type, start, length); }
        long take_beside(long type, long start, long length) { return ask(second, 6, type, start, length); }
        long wait_for(long type, long start, long length) { return ask(file, 7, type, start, length); }
        long look(long type, long start, long length) { return ask(file, 5, type, start, length); }
        long take_own(long is_second, long type, long start, long length) { return ask(is_second ? second : file, 37, type, start, length); }
        long wait_own(long is_second, long type, long start, long length) { return ask(is_second ? second : file, 38, type, start, length); }
        long look_own(long is_second, long type, long start, long length) { return ask(is_second ? second : file, 36, type, start, length); }
        long found_type(void) { return lock.type; }
        long found_start(void) { return lock.start; }
        long found_length(void) { return lock.length; }
        long found_process(void) { return lock.process; }
        long go_to(long place) { return CALL(62, file, place, 0, 0, 0); }
        long from_here(long command, long type) { lock = (struct flock){ (short)type, 1, 2, 4, 0 }; return CALL(25, file, command, &lock, 0, 0); }
        long found_whence(void) { return lock.whence; }
        long from_the_end(long type) { lock = (struct flock){ (short)type, 2, -4, 4, 0 }; return CALL(25, file, 6, &lock, 0, 0); }
        long wrong(long fd, long type) { return ask(fd, 6, type, 0, 1); }
        long nowhere(void) { return CALL(25, file, 6, -8, 0, 0); }
        long duplicate(void) { return second = CALL(23, file, 0, 0, 0, 0); }
        long take_whole(long is_second, long operation) { return CALL(32, is_second ? second : file, operation, 0, 0, 0); }
        long whole_of(long fd) { return CALL(32, fd, 1, 0, 0, 0); }
        long touch(void) { char c; return CALL(67, file, &c, 1, 0, 0); }
        """;

    protected const long Read = 0, Write = 1, Unlock = 2, Again = -(long)LinuxErrno.Again;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-locks-").FullName;
    private readonly LinuxProgram _program;

    protected FileLockTests(AddressModel model)
    {
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        File.WriteAllText(FilePath, "0123456789");
        _program = LinuxProgram.BuildFreestanding(Source, model);
        _program.Host.RootDirectory = _directory;
        Assert.InRange(Call("open_file", 2), 3, 100);
    }

    /// <summary>
    /// Whether the system tells which range another process has locked, and which process that is. Windows tells only
    /// that there is a lock (and takes one of the process that asks for one in its way).
    /// </summary>
    private static bool TellsRanges => !OperatingSystem.IsWindows();

    protected string FilePath => Path.Combine(_directory, "data");

    protected long Call(string name, params object[] arguments) => _program.Call<long>(name, [.. arguments.Select(static a => (object)Convert.ToInt64(a))]);

    /// <summary>
    /// Asks for a lock that an open file had until its last descriptor was closed, until it is free. A process that another test
    /// starts at that moment has copies of all descriptors of this one, from when it is made to when its own program begins, and
    /// the lock with them.
    /// </summary>
    private static void AssertSoon<T>(T expected, Func<T> ask)
    {
        var waited = Stopwatch.StartNew();
        var answer = ask();
        while (!Equals(expected, answer) && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(1);
            answer = ask();
        }

        Assert.Equal(expected, answer);
    }

    public void Dispose()
    {
        _program?.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void AreSeenByAnotherProcess()
    {
        using var other = new OtherProcess(FilePath);

        // Two may read, and none may write then
        Assert.Equal(0, Call("take", Read, 100, 10));
        Assert.Equal("0", other.Ask("lock r 100 10"));
        Assert.Equal(OtherProcess.Holder('r', 100, 10, Environment.ProcessId), other.Ask("who w 105 1"));
        Assert.Equal($"{Again}", other.Ask("lock w 109 5"));
        Assert.Equal(Again, Call("take", Write, 100, 10));

        // Beside the range the file is free
        Assert.Equal("0", other.Ask("lock w 110 5"));
        Assert.Equal(0, Call("take", Write, 90, 10));

        // A reader becomes the writer once it is the only one left, and gives a part of its range back
        Assert.Equal("0", other.Ask("lock u 100 10"));
        Assert.Equal(0, Call("take", Write, 100, 10));
        Assert.Equal($"{Again}", other.Ask("lock r 100 1"));
        Assert.Equal(0, Call("take", Unlock, 100, 5));
        Assert.Equal("0", other.Ask("lock r 100 5"));
        Assert.Equal(OtherProcess.Holder('w', 105, 5, Environment.ProcessId), other.Ask("who r 100 10"));
    }

    [Fact]
    public void OfAnotherProcessAreSeen()
    {
        using var other = new OtherProcess(FilePath);
        Assert.Equal("0", other.Ask("lock w 4 2"));
        Assert.Equal("0", other.Ask("lock r 1073741826 510"));

        Assert.Equal(Again, Call("take", Read, 0, 0));
        Assert.Equal(0, Call("look", Read, 0, 0));
        Assert.Equal(TellsRanges ? (Write, 4, 2, other.Id) : (Write, 0, 0, -1), (Call("found_type"), Call("found_start"), Call("found_length"), Call("found_process")));
        Assert.Equal(0, Call("look", Write, 1073741900, 1));
        Assert.Equal(TellsRanges ? (Read, 1073741826, 510, other.Id) : (Read, 1073741900, 1, -1), (Call("found_type"), Call("found_start"), Call("found_length"), Call("found_process")));

        // What is not in the way is as it was asked for, but for the kind
        Assert.Equal(0, Call("look", Read, 1073741900, 1));
        Assert.Equal((Unlock, 1073741900, 1), (Call("found_type"), Call("found_start"), Call("found_length")));
    }

    [Fact]
    public void KeepNobodyFromOpeningTheFile()
    {
        // (.NET has a lock of its own on a file it opens, which some systems take for one of these)
        using var other = new OtherProcess(FilePath);
        Assert.Equal("0", other.Ask("lock w 0 0"));
        Assert.InRange(Call("open_second"), 3, 100);
        if (TellsRanges)
        {
            Assert.Equal("nobody", other.Ask("who w 0 0"));
        }

        Assert.Equal(0, Call("close_second"));
        Assert.Equal(Again, Call("take", Read, 0, 1));
    }

    [Fact]
    public async Task AreWaitedFor()
    {
        using var other = new OtherProcess(FilePath);
        Assert.Equal("0", other.Ask("lock w 0 10"));
        var waiting = Task.Run(() => Call("wait_for", Write, 5, 10), TestContext.Current.CancellationToken);
        Assert.NotSame(waiting, await Task.WhenAny(waiting, Task.Delay(200, TestContext.Current.CancellationToken)));
        Assert.Equal("0", other.Ask("lock u 0 10"));
        Assert.Equal(0, await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        // And the other process waits for the program's
        other.Tell("wait r 14 1");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(0, Call("take", Unlock, 0, 0));
        Assert.Equal("0", other.Read());
    }

    [Fact]
    public void EndWhereAnyDescriptorOfTheFileIsClosed()
    {
        // (as POSIX has it, and as a database knows)
        using var other = new OtherProcess(FilePath);
        Assert.Equal(0, Call("take", Write, 0, 1));
        Assert.InRange(Call("open_second"), 3, 100);
        Assert.Equal($"{Again}", other.Ask("lock r 0 1"));
        Assert.Equal(0, Call("close_second"));
        Assert.Equal("0", other.Ask("lock r 0 1"));
    }

    [Fact]
    public void EndWhereADescriptorOfTheSameOpenFileIsClosed()
    {
        // (the file stays open, and the operating system knows of one descriptor only)
        using var other = new OtherProcess(FilePath);
        Assert.Equal(0, Call("take", Write, 0, 1));
        Assert.Equal(0, Call("take_own", 0, Write, 5, 1));
        Assert.InRange(Call("duplicate"), 3, 100);
        Assert.Equal(0, Call("take_own", 1, Write, 5, 1));
        Assert.Equal($"{Again}", other.Ask("lock r 0 1"));
        Assert.Equal(0, Call("close_second"));
        Assert.Equal("0", other.Ask("lock r 0 1"));

        // Those of the open file are there as long as it is
        Assert.Equal($"{Again}", other.Ask("lock r 5 1"));
        Assert.Equal(0, Call("close_file"));
        AssertSoon("0", () => other.Ask("lock r 5 1"));
    }

    private const long Shared = 1, Exclusive = 2, AtOnce = 4, Free = 8;

    [Fact]
    public void OfAWholeFileAreThoseOfItsOpenFile()
    {
        // (flock: what opened the file has the lock, and all descriptors of that together)
        Assert.InRange(Call("open_second"), 3, 100);
        Assert.Equal(0, Call("take_whole", 0, Shared));
        Assert.Equal(0, Call("take_whole", 1, Shared));
        Assert.Equal(Again, Call("take_whole", 0, Exclusive | AtOnce));
        Assert.Equal(0, Call("take_whole", 1, Free));
        Assert.Equal(0, Call("take_whole", 0, Exclusive | AtOnce));
        Assert.Equal(Again, Call("take_whole", 1, Shared | AtOnce));

        // They have nothing to do with reading and writing, nor with the locks of ranges, but on macOS: there the one kind
        // is in the way of the other, also for the process and the open file that have it
        long range = OperatingSystem.IsMacOS() ? Again : 0;
        Assert.Equal(range, Call("take_own", 1, Write, 0, 0));
        Assert.Equal(0, Call("take_own", 1, Unlock, 0, 0));
        Assert.Equal(range, Call("take", Write, 0, 0));
        Assert.Equal(0, Call("take", Unlock, 0, 0));
        Assert.Equal(1, Call("touch"));
        Assert.Equal(0, Call("close_second"));

        // Another descriptor of the same open file gives it back, and closing one of the two does not
        Assert.InRange(Call("duplicate"), 3, 100);
        Assert.Equal(0, Call("close_second"));
        using var program = LinuxProgram.BuildFreestanding(Source, _program.Program.Linked.AddressModel);
        program.Host.RootDirectory = _directory;
        program.Call<long>("open_file", 2L);
        Assert.Equal(Again, program.Call<long>("take_whole", 0L, Exclusive | AtOnce));
        Call("duplicate");
        Assert.Equal(0, Call("take_whole", 1, Free));
        Assert.Equal(0, program.Call<long>("take_whole", 0L, Exclusive | AtOnce));
        Assert.Equal(0, program.Call<long>("close_file"));
        AssertSoon(0, () => Call("take_whole", 0, Exclusive | AtOnce));

        Assert.Equal(-(long)LinuxErrno.Invalid, Call("take_whole", 0, 3));
        Assert.Equal(-(long)LinuxErrno.BadDescriptor, Call("whole_of", 77));
    }

    [Fact]
    public void OfAWholeFileAreSeenByAnotherProcess()
    {
        // (a file that is open is not locked by that: .NET would have one that is read shared by all who read it)
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such locks: programs that Rilica compiled have them among each other.");
        using var other = new OtherProcess(FilePath);
        Assert.Equal("0", other.Ask($"whole x {Exclusive | AtOnce}"));
        Assert.Equal(Again, Call("take_whole", 0, Shared | AtOnce));
        Assert.InRange(Call("open_second"), 3, 100);
        Assert.Equal("0", other.Ask($"whole x {Free}"));
        Assert.Equal(0, Call("take_whole", 1, Exclusive));
        Assert.Equal($"{Again}", other.Ask($"whole x {Shared | AtOnce}"));
        Assert.Equal(0, Call("close_second"));
        AssertSoon("0", () => other.Ask($"whole x {Shared | AtOnce}"));
    }

    [Fact]
    public async Task OfAWholeFileAreWaitedFor()
    {
        Assert.InRange(Call("open_second"), 3, 100);
        Assert.Equal(0, Call("take_whole", 0, Exclusive));
        var waiting = Task.Run(() => Call("take_whole", 1, Exclusive), TestContext.Current.CancellationToken);
        Assert.NotSame(waiting, await Task.WhenAny(waiting, Task.Delay(200, TestContext.Current.CancellationToken)));
        Assert.Equal(1, Call("touch"));
        Assert.Equal(0, Call("take_whole", 0, Free));
        Assert.Equal(0, await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(Again, Call("take_whole", 0, Shared | AtOnce));
    }

    [Fact]
    public void AreNotLostByWhatElseIsDoneWithTheFile()
    {
        // Nothing that the host does for a program opens the file once more and closes it, which would end its locks
        using var program = LinuxProgram.BuildFreestanding(
            """
            struct flock { short type, whence; long start, length; int process; } lock = { 1, 0, 0, 1, 0 };
            static char buffer[4096];
            long use(void)
            {
                long fd = open_at("used", 0102), directory = open_at("/", 0);
                if (fd < 0 || directory < 0) return 1;
                if (CALL(25, fd, 6, &lock, 0, 0)) return 2;
                if (CALL(79, HERE, "used", buffer, 0, 0) || CALL(80, fd, buffer, 0, 0, 0)) return 3;
                if (CALL(48, HERE, "used", 0, 0, 0) || CALL(61, directory, buffer, 4096, 0, 0) <= 0) return 4;
                if (write_to(fd, "text") != 4 || CALL(46, fd, 2, 0, 0, 0) || CALL(82, fd, 0, 0, 0, 0)) return 5;
                if (CALL(62, fd, 0, 0, 0, 0) || read_from(fd, buffer, 9) != 2) return 6;
                if (CALL(78, HERE, "used", buffer, 9, 0) != -22) return 7;
                if (CALL(45, "used", 3, 0, 0, 0) || CALL(53, HERE, "used", 0600, 0, 0) || CALL(88, HERE, "used", 0, 0, 0)) return 8;
                if (CALL(52, fd, 0644, 0, 0, 0) || CALL(88, fd, 0, 0, 0, 0) || CALL(37, HERE, "used", HERE, "second", 0)) return 9;
                if (CALL(276, HERE, "used", HERE, "renamed", 0)) return 10;
                return CALL(25, fd, 4, 02000, 0, 0);
            }
            """, _program.Program.Linked.AddressModel);
        program.Host.RootDirectory = _directory;
        Assert.Equal(0, program.Call<long>("use"));
        using var other = new OtherProcess(Path.Combine(_directory, "renamed"));
        Assert.Equal($"{Again}", other.Ask("lock r 0 1"));
    }

    [Fact]
    public void OfAnOpenFileAreItsOwn()
    {
        // (F_OFD_SETLK: two descriptors of one program that opened the file each are as two processes)
        using var other = new OtherProcess(FilePath);
        Assert.InRange(Call("open_second"), 3, 100);
        Assert.Equal(0, Call("take_own", 0, Write, 0, 10));
        Assert.Equal(Again, Call("take_own", 1, Read, 9, 1));
        Assert.Equal($"{Again}", other.Ask("lock r 0 1"));
        Assert.Equal(0, Call("look_own", 1, Read, 9, 1));
        Assert.Equal((Write, 0, 10, -1), (Call("found_type"), Call("found_start"), Call("found_length"), Call("found_process")));
    }

    [Fact]
    public void BeginAtTheEndOfTheFileOrWhereTheProgramIsInIt()
    {
        using var other = new OtherProcess(FilePath);
        Assert.Equal(0, Call("from_the_end", Write));
        Assert.Equal(OtherProcess.Holder('w', 6, 4, Environment.ProcessId), other.Ask("who w 0 0"));
        Assert.Equal(0, Call("take", Unlock, 0, 0));

        // (lockf of the C library locks from the place that the next read is from)
        Assert.Equal(20, Call("go_to", 20));
        Assert.Equal(0, Call("from_here", 6, Write));
        Assert.Equal(OtherProcess.Holder('w', 22, 4, Environment.ProcessId), other.Ask("who w 0 0"));
        Assert.Equal(0, Call("from_here", 5, Write));
        Assert.Equal((Unlock, 1, 2), (Call("found_type"), Call("found_whence"), Call("found_start")));
        Assert.Equal(0, Call("take", Unlock, 0, 0));
        Assert.Equal("0", other.Ask("lock r 25 1"));
        Assert.Equal(0, Call("from_here", 5, Write));
        Assert.Equal((Read, 0, TellsRanges ? 25 : 22), (Call("found_type"), Call("found_whence"), Call("found_start")));
    }

    [Fact]
    public void AreOfTheKindThatTheFileIsOpenFor()
    {
        Assert.Equal(-(long)LinuxErrno.Fault, Call("nowhere"));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("wrong", 3, 7));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("wrong", 1, Read));
        Assert.Equal(-(long)LinuxErrno.BadDescriptor, Call("wrong", 77, Read));
        Assert.Equal(0, Call("close_file"));
        Assert.InRange(Call("open_file", 0), 3, 100);
        Assert.Equal(-(long)LinuxErrno.BadDescriptor, Call("take", Write, 0, 1));
        Assert.Equal(0, Call("take", Read, 0, 1));
    }
}

/// <summary>The same with a memory of the program's own.</summary>
public sealed class IsolatedFileLockTests() : FileLockTests(AddressModel.Isolated);

/// <summary>The same with pointers that are addresses of the host.</summary>
public sealed class HostAddressFileLockTests() : FileLockTests(AddressModel.Host)
{
    [Fact]
    public async Task AreWaitedForWithoutKeepingOtherThreadsFromTheHost()
    {
        // (one of them has to give back what is waited for)
        Assert.InRange(Call("open_second"), 3, 100);
        Assert.Equal(0, Call("take_own", 0, Write, 0, 10));
        var waiting = Task.Run(() => Call("wait_own", 1, Write, 5, 10), TestContext.Current.CancellationToken);
        Assert.NotSame(waiting, await Task.WhenAny(waiting, Task.Delay(200, TestContext.Current.CancellationToken)));
        Assert.Equal(1, Call("touch"));
        Assert.Equal(0, Call("take_own", 0, Unlock, 0, 10));
        Assert.Equal(0, await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(Again, Call("take_own", 0, Write, 5, 1));
    }

    /// <summary>Calls a function that does not wait. (One that does nevertheless would keep the whole test waiting.)</summary>
    private Task<long> CallInTime(string name, params object[] arguments) =>
        Task.Run(() => Call(name, arguments)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    /// <summary>
    /// Has the program lock ten bytes and give back the first five, while another process waits for the others.
    /// </summary>
    /// <remarks>
    /// Windows takes a lock back as a whole only, so that the other process may get what the program is to keep. The program
    /// then has it again when that one has given it back, and waits for it until then.
    /// </remarks>
    /// <param name="giving">What gives them back, which has ended where nobody else has what is kept.</param>
    /// <returns>What the other process answers once it has the lock, which it may have already.</returns>
    private Task<string> GiveBackAPartThatAnotherWaitsFor(OtherProcess other, out Task<long> giving)
    {
        Assert.Equal(0, Call("take", Write, 0, 10));
        other.Tell("wait w 5 5");
        Thread.Sleep(200);
        giving = Task.Run(() => Call("take", Unlock, 0, 5));
        var getting = Task.Run(other.Read);
        Task.WaitAny(giving, getting);
        Assert.True(OperatingSystem.IsWindows() || !getting.IsCompleted);
        return getting;
    }

    [Fact]
    public async Task GivenBackInPartKeepNobodyFromTheOthers()
    {
        // (the other process may wait for one of them, and not give back before)
        Assert.InRange(Call("open_beside"), 3, 100);
        using var other = new OtherProcess(FilePath);
        var getting = GiveBackAPartThatAnotherWaitsFor(other, out var giving);
        Assert.Equal(0, await CallInTime("take_beside", Write, 0, 10));
        Assert.Equal(0, await CallInTime("take", Write, 10, 1));

        // What the program keeps is its own, also where the other was first
        if (!giving.IsCompleted)
        {
            Assert.Equal("0", await getting);
            Assert.Equal(Again, await CallInTime("take", Write, 5, 5));
            Assert.Equal(0, await CallInTime("take", Unlock, 8, 3));
            Assert.Equal("0", other.Ask("lock u 5 5"));
            Assert.Equal(0, await giving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal($"{Again}", other.Ask("lock r 7 1"));
            Assert.Equal("0", other.Ask("lock r 8 1"));
            return;
        }

        Assert.Equal(0, await giving);
        Assert.False(getting.IsCompleted);
        Assert.Equal(0, Call("take", Unlock, 5, 5));
        Assert.Equal("0", await getting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("take")]
    [InlineData("close_file")]
    public async Task GivenBackInPartAreNotWaitedForOnceTheRestIsToo(string how)
    {
        using var other = new OtherProcess(FilePath);
        var getting = GiveBackAPartThatAnotherWaitsFor(other, out var giving);
        Assert.Equal(0, await (how == "take" ? CallInTime(how, Unlock, 5, 5) : CallInTime(how)));
        Assert.Equal(0, await giving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal("0", await getting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        // Nothing of it is left
        Assert.InRange(Call("open_file", 2), 3, 100);
        Assert.Equal(Again, Call("take", Read, 5, 1));
        Assert.Equal("0", other.Ask("lock u 5 5"));
        Assert.Equal(0, Call("take", Write, 0, 10));
    }

    [Fact]
    public async Task AreHadAgainWhereAWaitEndedWithTheDescriptor()
    {
        using var other = new OtherProcess(FilePath);
        Assert.Equal("0", other.Ask("lock w 0 10"));
        var waiting = Task.Run(() => Call("wait_for", Write, 0, 10), TestContext.Current.CancellationToken);
        Assert.NotSame(waiting, await Task.WhenAny(waiting, Task.Delay(200, TestContext.Current.CancellationToken)));
        Assert.Equal(0, Call("close_file"));

        // (the wait of Linux and of macOS goes on, with a file that nobody else has any more)
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal("0", other.Ask("lock u 0 10"));
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken) is 0 or -(long)LinuxErrno.BadDescriptor);

        Assert.InRange(Call("open_file", 2), 3, 100);
        Assert.Equal(0, Call("take", Write, 0, 10));
        Assert.Equal($"{Again}", other.Ask("lock r 0 1"));
        Assert.Equal(0, Call("take", Unlock, 0, 0));
        Assert.Equal("0", other.Ask("lock w 0 10"));
    }
}
