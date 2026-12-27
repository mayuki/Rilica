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
    private const long Here = -100, DoNotReplace = 1, RemoveDirectory = 0x200, Exclusive = 0xc1;
    private const long MakeDirectory = 34, Unlink = 35, MakeLink = 36, Truncate = 45, Access = 48, OpenAt = 56, Close = 57, ReadDirectory = 61, ParentProcess = 173,
        RenameAt = 276;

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
        const long NoEntry = -2, Exists = -17;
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

        static long MakeFile(long name)
        {
            long file = Call(OpenAt, Here, name, Exclusive, 0x180);
            return file < 0 ? file : Call(Close, file);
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
