using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Threads that ask for files at the same time: none waits for what the system tells another one, and what only one of them
/// can do is done by one.
/// </summary>
public sealed partial class ConcurrentFileTests : IDisposable
{
    private const long Here = -100, DoNotReplace = 1, RemoveDirectory = 0x200, Exclusive = 0xc1, OrMade = 0x41;
    private const long NoEntry = -2, Exists = -17;
    private const long MakeDirectory = 34, Unlink = 35, MakeLink = 36, Truncate = 45, Access = 48, OpenAt = 56, Close = 57, ReadDirectory = 61, SetMask = 166,
        ParentProcess = 173, RenameAt = 276, ReadLink = 78, StatAt = 79;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-concurrent-files-").FullName;
    private readonly LinuxSyscallHost _host = new();
    private readonly List<nint> _texts = [];

    public ConcurrentFileTests() => _host.RootDirectory = _directory;

    public void Dispose()
    {
        _host.Dispose();
        _texts.ForEach(Marshal.FreeCoTaskMem);
        Directory.Delete(_directory, recursive: true);
    }

    private static long Call(long number, long a = 0, long b = 0, long c = 0, long d = 0, long e = 0) => SyscallImports.__rilica_syscall(number, a, b, c, d, e, 0);

    private long Text(string text)
    {
        nint address = Marshal.StringToCoTaskMemUTF8(text);
        _texts.Add(address);
        return address;
    }

    private Thread Start(Action action)
    {
        var thread = new Thread(() =>
        {
            using var scope = _host.Enter();
            action();
        })
        { IsBackground = true };
        thread.Start();
        return thread;
    }

    /// <summary>
    /// A file on which somebody has a lease is made shorter once that is given back (<c>F_SETLEASE</c>): so long the system
    /// does not answer.
    /// </summary>
    [Fact]
    public void OthersGoOnWhileTheSystemHasNotAnswered()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64, "Linux alone has leases.");

        // (the signal that says that somebody waits is one that nobody minds)
        const int SetSignal = 10, SetLease = 1024, ForReading = 0, None = 2, Urgent = 23;
        string file = Path.Join(_directory, "file");
        File.WriteAllText(file, "text");
        using var held = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.SkipUnless(
            fcntl(held, SetSignal, Urgent) == 0 && fcntl(held, SetLease, ForReading) == 0, "The file system has no leases, or this user may not have one.");

        long path = Text("/file"), root = Text("/"), shortened = 1, answered = 1;
        var waits = Start(() => Volatile.Write(ref shortened, Call(Truncate, path, 1)));
        Assert.True(SpinWait.SpinUntil(() => HasSignal(held), TimeSpan.FromSeconds(30)), "Nobody waits for the lease.");
        var goesOn = Start(() => answered = Call(ParentProcess) < 0 ? -1 : Call(Access, Here, root));
        bool isAnswered = goesOn.Join(TimeSpan.FromSeconds(20));
        Assert.Equal(1, Volatile.Read(ref shortened));

        Assert.Equal(0, fcntl(held, SetLease, None));
        waits.Join();
        goesOn.Join();
        Assert.True(isAnswered, "Another thread waited for the file as well.");
        Assert.Equal((0, 0), (shortened, answered));
        Assert.Equal(1, new FileInfo(file).Length);

        // (what the lease is to become says that somebody wants the file)
        static bool HasSignal(SafeHandle held) => fcntl(held, 1025, 0) != ForReading;
    }

    [Fact]
    public void OneThreadMakesANameAndOneTakesItAway()
    {
        const int Threads = 4, Rounds = 200;
        long name = Text("/name"), target = Text("nothing");
        long[] own = [.. Enumerable.Range(0, Threads).Select(i => Text($"/own-{i}"))];
        for (int i = 0; i < Threads; i++)
        {
            File.WriteAllText(Path.Join(_directory, $"own-{i}"), "");
        }

        bool canLink = !OperatingSystem.IsWindows();
        using var together = new Barrier(Threads);
        var wrong = new ConcurrentQueue<string>();
        long[] results = new long[Threads];
        Thread[] threads = [.. Enumerable.Range(0, Threads).Select(i => Start(() =>
        {
            for (int round = 0; round < Rounds; round++)
            {
                IsOnes("mkdir", Exists, () => Call(MakeDirectory, Here, name, 0x1ed));
                IsOnes("rmdir", NoEntry, () => Call(Unlink, Here, name, RemoveDirectory));
                IsOnes("open", Exists, () => MakeFile(name));
                IsOnes("unlink", NoEntry, () => Call(Unlink, Here, name));
                if (canLink)
                {
                    IsOnes("symlink", Exists, () => Call(MakeLink, target, Here, name));
                    IsOnes("unlink of a link", NoEntry, () => Call(Unlink, Here, name));
                }

                bool isMine = IsOnes("rename", Exists, () => Call(RenameAt, Here, own[i], Here, name, DoNotReplace));
                if (isMine && Call(RenameAt, Here, name, Here, own[i]) is not 0 and var error)
                {
                    wrong.Enqueue($"back: {error}");
                }
            }

            bool IsOnes(string what, long others, Func<long> call)
            {
                together.SignalAndWait();
                long result = results[i] = call();
                together.SignalAndWait();
                if (i == 0 && (results.Count(static each => each == 0) != 1 || results.Count(each => each == others) != Threads - 1))
                {
                    wrong.Enqueue($"{what}: {string.Join(' ', results)}");
                }

                together.SignalAndWait();
                return result == 0;
            }
        }))];
        Array.ForEach(threads, static thread => thread.Join());
        Assert.Empty(wrong);
    }

    private static long MakeFile(long name, long flags = Exclusive)
    {
        long file = Call(OpenAt, Here, name, flags, 0x180);
        return file < 0 ? file : Call(Close, file);
    }

    /// <summary>Has two threads do one thing each at the same time, again and again, and then one of them what puts all back.</summary>
    /// <returns>What came of the two but what may, and how often.</returns>
    private string[] Together(int rounds, Func<long> one, Func<long> other, Func<(long, long), bool> isRight, Action<(long, long)> back)
    {
        using var together = new Barrier(2);
        var wrong = new List<string>();
        long first = 0, second = 0;
        Thread[] threads =
        [
            Start(() =>
            {
                for (int round = 0; round < rounds; round++)
                {
                    together.SignalAndWait();
                    first = one();
                    together.SignalAndWait();
                    if (!isRight((first, second)))
                    {
                        wrong.Add($"{first} and {second}");
                    }

                    back((first, second));
                    together.SignalAndWait();
                }
            }),
            Start(() =>
            {
                for (int round = 0; round < rounds; round++)
                {
                    together.SignalAndWait();
                    second = other();
                    together.SignalAndWait();
                    together.SignalAndWait();
                }
            }),
        ];
        Array.ForEach(threads, static thread => thread.Join());
        return [.. wrong.CountBy(static each => each).Select(static each => $"{each.Value} times {each.Key}")];
    }

    [Fact]
    public void ANameThatAnotherThreadMakesIsNotReplaced()
    {
        long own = Text("/own"), name = Text("/name");
        File.WriteAllText(Path.Join(_directory, "own"), "");
        Assert.Empty(Together(
            1000, () => Call(RenameAt, Here, own, Here, name, DoNotReplace), () => MakeFile(name), static results => results is (0, Exists) or (Exists, 0),
            results => Assert.Equal(0, results.Item1 == 0 ? Call(RenameAt, Here, name, Here, own) : Call(Unlink, Here, name))));
    }

    [Fact]
    public void ADirectoryIsWhatIsThereForWhoMakesAFile()
    {
        long name = Text("/name");
        Assert.Empty(Together(
            1000, () => Call(MakeDirectory, Here, name, 0x1ed), () => MakeFile(name), static results => results is (0, Exists) or (Exists, 0),
            results => Assert.Equal(0, Call(Unlink, Here, name, results.Item1 == 0 ? RemoveDirectory : 0))));
    }

    [Fact]
    public void AFileIsMadeWhereAnotherThreadDeletesIt()
    {
        long name = Text("/name");
        Start(() => MakeFile(name)).Join();
        Assert.Empty(Together(
            3000, () => MakeFile(name, OrMade), () => Call(Unlink, Here, name), static results => results is (0, 0), results => MakeFile(name, OrMade)));
    }

    [Fact]
    public unsafe void ALinkThatIsReplacedIsThereAllTheTime()
    {
        try
        {
            File.CreateSymbolicLink(Path.Join(_directory, "name"), "first");
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            Assert.Skip("This user may not make symbolic links.");
        }

        long name = Text("/name"), next = Text("/next"), target = Text("other");
        long buffer = Text(new string(' ', 100));
        bool isOver = false;
        long worst = 0;
        var reads = Start(() =>
        {
            while (!Volatile.Read(ref isOver) && worst == 0)
            {
                worst = Math.Min(Call(ReadLink, Here, name, buffer, 100), 0);
            }
        });
        long result = 0;
        Start(() =>
        {
            for (int i = 0; i < 500 && result == 0; i++)
            {
                result = Call(MakeLink, target, Here, next) is not 0 and var error ? error : Call(RenameAt, Here, next, Here, name);
            }
        }).Join();
        Volatile.Write(ref isOver, true);
        reads.Join();
        Assert.Equal((0, 0), (result, worst));
    }

    /// <summary>
    /// A name that something else takes over is there all the time, also for who goes through it, and what is not there is
    /// not found by that either. (Windows itself puts no directory in the place of another, so there it is two steps.)
    /// </summary>
    /// <param name="threads">How many replace it. They take what they make from each other, so some find nothing to rename.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ADirectoryThatIsReplacedIsThereAllTheTime(int threads)
    {
        Directory.CreateDirectory(Path.Join(_directory, "name"));
        long name = Text("/name"), next = Text("/next"), through = Text("/name/."), nothing = Text("/nothing"), buffer = Text(new string(' ', 200));
        bool isOver = false;
        var wrong = new ConcurrentQueue<string>();
        Thread[] looks =
        [
            Looks("access", 0, () => Call(Access, Here, name)),
            Looks("stat", 0, () => Call(StatAt, Here, through, buffer)),
            Looks("open", 0, () => Call(OpenAt, Here, name) is >= 0 and var descriptor ? Call(Close, descriptor) : NoEntry),
            Looks("access to nothing", NoEntry, () => Call(Access, Here, nothing)),
        ];
        Thread[] renames = [.. Enumerable.Range(0, threads).Select(_ => Start(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                long made = Call(MakeDirectory, Here, next, 0x1ed), renamed = Call(RenameAt, Here, next, Here, name);
                if ((made, renamed) is not (0, 0) && (threads == 1 || made is not (0 or Exists) || renamed is not (0 or NoEntry)))
                {
                    wrong.Enqueue($"mkdir: {made}, rename: {renamed}");
                }
            }
        }))];
        Array.ForEach(renames, static thread => thread.Join());
        Volatile.Write(ref isOver, true);
        Array.ForEach(looks, static thread => thread.Join());
        Assert.Empty(wrong);

        Thread Looks(string what, long expected, Func<long> call) => Start(() =>
        {
            for (int i = 0; !Volatile.Read(ref isOver); i++)
            {
                if (call() is var found && found != expected)
                {
                    wrong.Enqueue($"{what}: {found}, the {i + 1}th time");
                    return;
                }
            }
        });
    }

    /// <summary>
    /// What a thread makes while another says the program's mask for the first time has the mode that either the process's own mask
    /// or the program's leaves, and not the one that it asked for.
    /// </summary>
    [Fact]
    public void AMaskThatIsSaidMeanwhileLeavesNoModeWhole()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no modes.");
            return;
        }

        const int Rounds = 1000;
        const UnixFileMode Own = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var usual = File.GetUnixFileMode(Directory.CreateDirectory(Path.Join(_directory, "usual")).FullName);
        using var together = new Barrier(2);
        var hosts = new LinuxSyscallHost[Rounds];
        for (int i = 0; i < Rounds; i++)
        {
            hosts[i] = new() { RootDirectory = _directory };
        }

        long[] names = [.. Enumerable.Range(0, Rounds).Select(i => Text($"/{i}"))];
        Thread[] threads = [new(() => Run(i => Call(MakeDirectory, Here, names[i], 0x1ff))), new(() => Run(static i =>
        {
            Thread.SpinWait(i % 100 * 10);
            Call(SetMask, 0x3f);
        }))];
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());
        Array.ForEach(hosts, static host => host.Dispose());
        string[] made = Directory.GetDirectories(_directory);
        Assert.Equal(Rounds + 1, made.Length);
        foreach (string directory in made)
        {
            var mode = File.GetUnixFileMode(directory);
            Assert.True(mode == usual || mode == Own, $"{mode}");
        }

        void Run(Action<int> action)
        {
            for (int i = 0; i < Rounds; i++)
            {
                using var scope = hosts[i].Enter();
                together.SignalAndWait();
                action(i);
            }
        }
    }

    /// <summary>Threads that read a directory by one descriptor have each of its entries once, whoever gets it.</summary>
    [Fact]
    public unsafe void ThreadsReadADirectoryTogether()
    {
        const int Files = 300, Threads = 4, DirectoryAlone = 0x4000;
        string[] names = [.. Enumerable.Range(0, Files).Select(static i => $"file-{i:000}")];
        Array.ForEach(names, name => File.WriteAllText(Path.Join(_directory, name), ""));
        long root = Text("/"), descriptor = 0;
        Start(() => descriptor = Call(OpenAt, Here, root, DirectoryAlone)).Join();
        Assert.True(descriptor >= 0);

        var read = new ConcurrentQueue<string>();
        long[] ends = new long[Threads];
        Thread[] threads = [.. Enumerable.Range(0, Threads).Select(i => Start(() =>
        {
            byte* buffer = stackalloc byte[128];
            while ((ends[i] = Call(ReadDirectory, descriptor, (long)buffer, 128)) > 0)
            {
                for (var left = new ReadOnlySpan<byte>(buffer, (int)ends[i]); left.Length > 0; left = left[BinaryPrimitives.ReadUInt16LittleEndian(left[16..])..])
                {
                    var name = left[19..];
                    read.Enqueue(Encoding.UTF8.GetString(name[..name.IndexOf((byte)0)]));
                }
            }
        }))];
        Array.ForEach(threads, static thread => thread.Join());
        Assert.All(ends, static end => Assert.Equal(0, end));
        Assert.Equal([".", "..", .. names], read.Order(StringComparer.Ordinal));
    }

#pragma warning disable IDE1006 // The name is the C library's
    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(SafeHandle file, int command, int argument);
#pragma warning restore IDE1006
}
