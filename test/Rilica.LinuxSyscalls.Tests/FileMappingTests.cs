using Rilica.Linker;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Files mapped into the memory of a program (<c>mmap</c>): the pages are the file's, which another process that maps it
/// shares.
/// </summary>
public abstract class FileMappingTests : IDisposable
{
    private const string Source =
        """
        static char *at;
        static char path[100];
        char *path_to_open(void) { return path; }
        long open_file(long flags) { return open_at(path, flags); }
        long close_file(long fd) { return close_it(fd); }
        long map_file(long fd, long length, long protection, long flags, long offset)
        {
            long result = __rilica_syscall(222, 0, length, protection, flags, fd, offset);
            if (result > 0) { at = (char *)result; return 0; }
            return result;
        }
        long give_back(long from, long length) { return unmap(at + from, length); }
        long put(long place, long value) { return at[place] = (char)value; }
        long get(long place) { return at[place]; }
        char *where(void) { return at; }
        long synchronize(long from, long length, long flags) { return CALL(227, at + from, length, flags, 0, 0); }
        long protect(long from, long length, long protection) { return CALL(226, at + from, length, protection, 0, 0); }
        long drop(long from, long length) { return CALL(233, at + from, length, 4, 0, 0); }
        long resize(long fd, long length) { return CALL(46, fd, length, 0, 0, 0); }
        long write_at(long fd, long place, long value) { char c = (char)value; return CALL(68, fd, &c, 1, place, 0); }
        long read_into_it(long fd, long place) { return CALL(67, fd, at + place, 1, 0, 0); }
        long write_from_it(long fd, long place) { return CALL(68, fd, at + place, 1, place, 0); }

        // System calls that write to its pages, or read from them
        long read_much(long fd, long place, long length) { return CALL(67, fd, at + place, length, 0, 0); }
        long write_much(long fd, long place, long length) { return CALL(68, fd, at + place, length, 0, 0); }
        long read_parts(long fd, long first, long second, long length)
        {
            long parts[4] = { (long)(at + first), length, (long)(at + second), length };
            return CALL(69, fd, parts, 2, 0, 0);
        }
        long fill_by(long call, long fd, long place)
        {
            char *to = at + place;
            switch (call)
            {
                case 0: return CALL(80, fd, to, 0, 0, 0);         // fstat
                case 1: return CALL(17, to, 100, 0, 0, 0);        // getcwd
                case 2: return CALL(160, to, 0, 0, 0, 0);         // uname
                case 3: return CALL(278, to, 100, 0, 0, 0);       // getrandom
                case 4: return CALL(113, 0, to, 0, 0, 0);         // clock_gettime
                case 5: return CALL(79, -100, path, to, 0, 0);    // newfstatat
                case 6: return CALL(59, to, 0, 0, 0, 0);          // pipe2
                case 7: return CALL(67, fd, to, 100, 0, 0);       // pread64
                case 8: return CALL(261, 0, 7, 0, to, 0);         // prlimit64
                case 9: return CALL(135, 0, 0, to, 8, 0);         // rt_sigprocmask
            }

            return -38;
        }
        long open_by_it(long place) { return CALL(56, -100, at + place, 0, 0, 0); }
        long sleep_by_it(long place) { return CALL(101, at + place, 0, 0, 0, 0); }

        // Pages of a file, of which each has its own number in all of its bytes, among pages without one, given out and taken
        // back as they come
        long mixed(long fd)
        {
            enum { N = 24, PAGE = 4096, PAGES = 40 };
            char *place[N] = { 0 };
            long length[N] = { 0 }, first[N] = { 0 };
            unsigned random = 1;
            for (int turn = 0; turn < 3000; turn++)
            {
                random = random * 1103515245 + 12345;
                int i = (random >> 16) % N;
                if (place[i])
                {
                    for (long at = 0; at < length[i]; at++)
                    {
                        if (place[i][at] != (char)(at % PAGE == i ? 99 : first[i] < 0 ? 0 : first[i] + at / PAGE)) return 1;
                    }

                    if (unmap(place[i], length[i])) return 2;
                    place[i] = 0;
                    continue;
                }

                // (a file's are private, and none of what is written to them is there the next time)
                int is_file = (random >> 30) & 1;
                length[i] = ((random >> 21) % 9 + 1) * PAGE;
                first[i] = is_file ? (long)((random >> 25) % 32 % (PAGES - 9)) : -1;
                place[i] = (char *)__rilica_syscall(222, 0, length[i], 3, is_file ? 2 : 0x22, is_file ? fd : -1, is_file ? first[i] * PAGE : 0);
                if ((long)place[i] <= 0) return 3;
                for (long at = i; at < length[i]; at += PAGE) place[i][at] = 99;
            }

            return 0;
        }
        """;

    private const long Page = 4096, ReadOnly = 1, ReadWrite = 3, Shared = 1, Private = 2;

    /// <summary>As large as the system's pages, and larger than the program's.</summary>
    private static readonly long Large = Math.Max(4 * Page, Environment.SystemPageSize);

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-mapping-").FullName;
    private readonly LinuxProgram _program;

    /// <param name="model">Where the program's memory is.</param>
    /// <param name="copies">Whether files are read into such pages by way of a copy, as macOS needs it.</param>
    protected FileMappingTests(AddressModel model, bool copies = false)
    {
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        Assert.SkipWhen(model == AddressModel.Isolated && OperatingSystem.IsWindows(), "Windows puts no pages of a file in place of others.");
        File.WriteAllText(FilePath, new string('a', (int)Page) + "bcd");
        _program = LinuxProgram.BuildFreestanding(Source, model);
        _program.Host.RootDirectory = _directory;
        _program.Host.CopiesPagesOfFiles |= copies;
    }

    private string FilePath => Path.Combine(_directory, "data");

    /// <summary>How many mappings of the file the process has.</summary>
    private int Mappings => OperatingSystem.IsMacOS()
        ? MacOSRegions.Files().Count(path => path.EndsWith(FilePath, StringComparison.Ordinal))
        : OperatingSystem.IsWindows() ? WindowsRegions.Files().Count(path => path.EndsWith(Path.Combine(Path.GetFileName(_directory), "data"), StringComparison.OrdinalIgnoreCase))
        : File.ReadLines("/proc/self/maps").Count(line => line.EndsWith(FilePath, StringComparison.Ordinal));

    /// <summary>The bytes of the file, which the program has open (Windows lets only those read it then who allow for that).</summary>
    private byte[] Content()
    {
        using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] content = new byte[file.Length];
        file.ReadExactly(content);
        return content;
    }

    private long Call(string name, params object[] arguments) =>
        _program.Call<long>(name, [.. arguments.Select(static a => (object)Convert.ToInt64(a))]);

    private long Open(string path, long flags)
    {
        _program.WriteString(_program.CallForPointer("path_to_open"), path);
        return Call("open_file", flags);
    }

    public void Dispose()
    {
        _program?.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void AreTheFileForEveryProcess()
    {
        using var other = new OtherProcess(FilePath);
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 2 * Page, ReadWrite, Shared, 0));
        Assert.Equal(('a', 'b', 0), (Call("get", 0), Call("get", Page), Call("get", Page + 3)));

        // What is written to one is in the other, and in the file, at once
        Assert.Equal("0", other.Ask($"map u 0 {2 * Page}"));
        Call("put", 5, 'X');
        Assert.Equal($"{(int)'X'}", other.Ask("get u 5"));
        Assert.Equal((byte)'X', Content()[5]);
        Assert.Equal("0", other.Ask($"put u {Page + 1} 89"));
        Assert.Equal('Y', Call("get", Page + 1));
        Assert.Equal(1, Call("write_at", file, 7, 'Z'));
        Assert.Equal('Z', Call("get", 7));

        // The descriptor is not needed any more, and a system call reads into the pages as into any memory
        Assert.Equal(0, Call("synchronize", 0, 2 * Page, 4));
        Assert.Equal(0, Call("close_file", file));
        file = Open("data", 0);
        Assert.Equal(1, Call("read_into_it", file, 6));
        Assert.Equal($"{(int)'a'}", other.Ask("get u 6"));

        // The other way too, from the very place that is written to
        file = Open("data", 2);
        Assert.Equal(1, Call("write_from_it", file, 5));
        Assert.Equal($"{(int)'X'}", other.Ask("get u 5"));
    }

    [Fact]
    public void BeginAtAnyPageOfTheFile()
    {
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 3, ReadWrite, Shared, Page));
        Assert.Equal('b', Call("get", 0));
        Call("put", 0, 'B');
        Assert.Equal("Bcd", System.Text.Encoding.UTF8.GetString(Content())[(int)Page..]);
    }

    [Fact]
    public void GrowWithTheFile()
    {
        // (a database maps more than there is, and makes the file as long before it uses that)
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 8 * Page, ReadWrite, Shared, 0));
        Assert.Equal(0, Call("resize", file, 8 * Page));
        Assert.Equal(0, Call("get", 7 * Page));
        Call("put", 8 * Page - 1, 'e');
        Assert.Equal((byte)'e', Content()[^1]);
        Assert.Equal(8 * Page, new FileInfo(FilePath).Length);
    }

    [Fact]
    public void AreAccessedAsAskedOnceTheFileHasGrownToThem()
    {
        // (a page that may not be written to is told by the system, which does not read into it)
        File.WriteAllBytes(FilePath, new byte[Page]);
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 6 * Large, ReadWrite, Shared, 0));
        Assert.Equal(0, Call("protect", Large, Large, 0));
        Assert.Equal(0, Call("protect", 3 * Large, 2 * Large, ReadOnly));
        Assert.Equal(0, Call("protect", 4 * Large, Large, ReadWrite));

        // The file gets there step by step, and each page is for what was asked of that one
        foreach (long size in (long[])[2 * Large, 3 * Large + Page, 6 * Large])
        {
            Assert.Equal(0, Call("resize", file, size));
            for (long page = 0; page * Large < size; page++)
            {
                bool isWritten = page is not (1 or 3);
                if (isWritten || !OperatingSystem.IsMacOS())
                {
                    Assert.Equal((page, isWritten), (page, Call("read_into_it", file, page * Large) == 1));
                }
            }
        }

        // What is asked of a page that the file has by now holds as well
        Assert.Equal(0, Call("get", 3 * Large));
        Assert.Equal(0, Call("protect", 0, 6 * Large, ReadWrite));
        Assert.Equal((1, 1), (Call("read_into_it", file, Large), Call("read_into_it", file, 3 * Large)));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(16)]
    [InlineData(100)]
    public void BeginAfterTheEndOfTheFile(long page)
    {
        // (a program may make the file as long only after it has mapped it. Windows maps from every sixteenth page alone)
        File.WriteAllBytes(FilePath, new byte[Page]);
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 2 * Page, ReadWrite, Shared, page * Page));
        Assert.Equal(1, Mappings);
        Assert.Equal(0, Call("resize", file, (page + 2) * Page));
        Call("put", 0, 'X');
        Call("put", 2 * Page - 1, 'Y');
        byte[] content = Content();
        Assert.Equal(((byte)'X', (byte)'Y', (page + 2) * Page), (content[page * Page], content[^1], content.Length));
        Assert.Equal(0, Call("give_back", 0, 2 * Page));
        Assert.Equal(0, Mappings);

        // Of pages that are not written to the file Windows has none before the file has them
        long expected = OperatingSystem.IsWindows() ? -(long)LinuxErrno.Invalid : 0;
        Assert.Equal(expected, Call("map_file", file, Page, ReadWrite, Private, (page + 2) * Page));
        file = Open("data", 0);
        Assert.Equal(expected, Call("map_file", file, Page, ReadOnly, Shared, (page + 2) * Page));
    }

    [Fact]
    public void KeepWhatIsPrivateFromTheFile()
    {
        long file = Open("data", 0);
        Assert.Equal(0, Call("map_file", file, Page, ReadWrite, Private, 0));
        Call("put", 0, 'X');
        Assert.Equal(('X', 'a'), (Call("get", 0), Call("get", 1)));
        Assert.Equal((byte)'a', Content()[0]);

        // What the program drops is the file's again, and not zero as with memory of its own. (macOS drops nothing that
        // was written, and the program is told so)
        bool drops = !OperatingSystem.IsMacOS();
        Assert.Equal(drops ? 0 : -(long)LinuxErrno.Invalid, Call("drop", 0, Page));
        Assert.Equal(drops ? 'a' : 'X', Call("get", 0));

        // Of a file that is shared nothing is lost by it
        file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, Page, ReadWrite, Shared, 0));
        Call("put", 0, 'Y');
        Assert.Equal(0, Call("drop", 0, Page));
        Assert.Equal('Y', Call("get", 0));
    }

    [Fact]
    public void AreAccessedAsAskedPageByPage()
    {
        // (the pages of the system may be larger: what one page may be written to is no less than the program asked for
        // any of its own in it)
        File.WriteAllBytes(FilePath, new byte[8 * Page]);
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 6 * Page, ReadOnly, Shared, Page));
        Assert.Equal(0, Call("protect", Page, Page, ReadWrite));
        Call("put", Page, 'X');
        Assert.Equal(0, Call("protect", 0, 6 * Page, ReadWrite));
        Assert.Equal(0, Call("protect", 2 * Page, Page, ReadOnly));
        Assert.Equal(0, Call("protect", 4 * Page, Page, 0));
        foreach (long page in (long[])[0, 1, 3, 5])
        {
            Call("put", page * Page, 'Y');
            Assert.Equal((byte)'Y', Content()[(int)((page + 1) * Page)]);
        }

        Assert.Equal(0, Call("get", 2 * Page));
    }

    [Fact]
    public void AreAccessedAsTheProgramAsked()
    {
        long file = Open("data", 0);
        Assert.Equal(-(long)LinuxErrno.Access, Call("map_file", file, Page, ReadWrite, Shared, 0));
        Assert.Equal(0, Call("map_file", file, Page, ReadOnly, Shared, 0));
        Assert.Equal(-(long)LinuxErrno.Access, Call("protect", 0, Page, ReadWrite));
        Assert.Equal('a', Call("get", 0));

        Assert.Equal(0, Call("map_file", file, Page, ReadOnly, Private, 0));
        Assert.Equal(0, Call("protect", 0, Page, ReadWrite));
        Call("put", 0, 'X');
        Assert.Equal('X', Call("get", 0));
    }

    [Fact]
    public void ArePagesForASystemCallAsForTheProgram()
    {
        // (what the host itself did to a page that may not be accessed would end the process)
        const int Calls = 10;
        File.WriteAllBytes(FilePath, new byte[3 * Large]);
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 3 * Large, ReadWrite, Private, 0));
        Assert.All(Enumerable.Range(0, Calls), call => Assert.InRange(Call("fill_by", call, file, Large), 0, 1000));
        Assert.Equal(0, Call("protect", Large, Large, ReadOnly));
        Call("put", 0, 0);
        AssertRefused(Large);
        AssertRefused(2 * Large - 4);
        AssertRefused(Large - 4);
        Assert.Equal(-(long)LinuxErrno.NoEntry, Call("open_by_it", Large + 100));
        Assert.Equal(1, Call("write_from_it", file, Large + 100));

        Assert.Equal(0, Call("protect", Large, Large, 0));
        AssertRefused(Large);
        Assert.Equal(-(long)LinuxErrno.Fault, Call("open_by_it", Large));
        Assert.Equal(-(long)LinuxErrno.Fault, Call("sleep_by_it", Large));
        Assert.Equal(-(long)LinuxErrno.Fault, Call("write_from_it", file, Large));

        // A name counts up to its end, and no page after that
        foreach (var (place, value) in "data".Select(static (value, i) => (i, value)))
        {
            Call("put", Large - 4 + place, value);
        }

        Assert.Equal(-(long)LinuxErrno.Fault, Call("open_by_it", Large - 4));
        Call("put", Large - 1, 0);
        Assert.Equal(-(long)LinuxErrno.NoEntry, Call("open_by_it", Large - 4));

        // What has a place is read and written, and ends the call before what has none
        Assert.Equal(8, Call("read_much", file, Large - 8, 100));
        Assert.Equal(8, Call("write_much", file, Large - 8, 100));
        Assert.Equal(8, Call("read_much", file, Large - 8, 8));
        Assert.Equal(100, Call("read_parts", file, 0, Large, 100));
        Assert.Equal(-(long)LinuxErrno.Fault, Call("read_parts", file, Large, 0, 100));

        // It counts until the program says otherwise, or gives the pages back
        Assert.Equal(0, Call("protect", Large, Large, ReadWrite));
        Assert.All(Enumerable.Range(0, Calls), call => Assert.InRange(Call("fill_by", call, file, Large), 0, 1000));
        Assert.Equal(0, Call("protect", 0, 3 * Large, 0));
        Assert.Equal(0, Call("give_back", 0, 3 * Large));
        Assert.Equal(0, Call("map_file", file, 3 * Large, ReadWrite, Private, 0));
        Assert.All(Enumerable.Range(0, Calls), call => Assert.InRange(Call("fill_by", call, file, Large), 0, 1000));

        void AssertRefused(long place) =>
            Assert.All(Enumerable.Range(0, Calls), call => Assert.Equal((call, Expected(call, place)), (call, Call("fill_by", call, file, place))));

        // (four bytes are enough for the name of the root, and are some of what is read)
        static long Expected(int call, long place) => (call, place < Large) switch
        {
            (1, true) => 2,
            (7, true) => 4,
            _ => -(long)LinuxErrno.Fault,
        };
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4099)]
    [InlineData(1_000_000)]
    public void AreThoseThatTheFileHasAPartOf(int size)
    {
        // The last page is the program's as a whole, with nothing after the file's end
        File.WriteAllBytes(FilePath, [.. Enumerable.Repeat((byte)'x', size)]);
        long end = (size + Page - 1) / Page * Page;
        foreach (var (flags, protection, kind) in ((long, long, long)[])[(0, ReadOnly, Private), (0, ReadWrite, Private), (2, ReadWrite, Private), (0, ReadOnly, Shared), (2, ReadWrite, Shared)])
        {
            long file = Open("data", flags);
            Assert.Equal((flags, protection, kind, 0L), (flags, protection, kind, Call("map_file", file, size, protection, kind, 0)));
            Assert.Equal(('x', 'x', 0, 0), (Call("get", 0), Call("get", size - 1), Call("get", size), Call("get", end - 1)));
            Assert.Equal(0, Call("protect", 0, end, ReadOnly));
            Assert.Equal(0, Call("protect", end - Page, Page, 0));
            Assert.Equal(0, Call("protect", 0, end, protection));
            if (protection == ReadWrite)
            {
                Call("put", size - 1, 'y');
                Call("put", end - 1, 'z');
                Assert.Equal(('y', 'z'), (Call("get", size - 1), Call("get", end - 1)));
            }

            Assert.Equal(0, Call("give_back", 0, end));
            Assert.Equal(0, Mappings);
            byte[] content = Content();
            Assert.Equal((size, (byte)(kind == Shared && protection == ReadWrite ? 'y' : 'x')), (content.Length, content[^1]));
        }
    }

    [Fact]
    public void AreGivenBackToTheSystem()
    {
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 2 * Page, ReadWrite, Shared, 0));
        Assert.Equal(1, Mappings);
        Call("put", 1, 'X');

        // (the system has a mapping back when all of it was given back)
        Assert.Equal(0, Call("give_back", 0, Page));
        Assert.Equal('b', Call("get", Page));
        Assert.Equal(-(long)LinuxErrno.NoMemory, Call("synchronize", 0, 2 * Page, 4));
        Assert.Equal(0, Call("synchronize", Page, Page, 4));
        Assert.Equal(0, Call("give_back", Page, 1));
        Assert.Equal(0, Mappings);
        Assert.Equal((byte)'X', Content()[1]);

        Assert.Equal(0, Call("map_file", file, Page, ReadWrite, Shared, 0));
        Assert.Equal(1, Mappings);
        _program.Host.Dispose();
        Assert.Equal(0, Mappings);
    }

    [Fact]
    public void AreRefusedWhereTheRequestIsWrong()
    {
        long file = Open("data", 2), writeOnly = Open("data", 1), directory = Open("/", 0);
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("map_file", file, Page, ReadWrite, Shared, 100));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("map_file", file, 0, ReadWrite, Shared, 0));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("map_file", file, Page, ReadWrite, 0, 0));
        Assert.Equal(-(long)LinuxErrno.NotSupported, Call("map_file", file, Page, ReadWrite, Shared | 0x10, 0));
        Assert.Equal(-(long)LinuxErrno.NoMemory, Call("map_file", file, 1L << 60, ReadWrite, Shared, 0));
        Assert.Equal(-(long)LinuxErrno.NoMemory, Call("map_file", file, long.MaxValue, ReadWrite, Shared, 0));
        foreach (long offset in (long[])[-Page, -16 * Page, -17 * Page, long.MinValue])
        {
            Assert.Equal(-(long)LinuxErrno.Overflow, Call("map_file", file, Page, ReadWrite, Shared, offset));
            Assert.Equal(-(long)LinuxErrno.Overflow, Call("map_file", file, 20 * Page, ReadOnly, Private, offset));
        }

        Assert.Equal(-(long)LinuxErrno.BadDescriptor, Call("map_file", 77, Page, ReadWrite, Shared, 0));
        Assert.Equal(-(long)LinuxErrno.Access, Call("map_file", writeOnly, Page, ReadWrite, Shared, 0));
        Assert.Equal(-(long)LinuxErrno.NoDevice, Call("map_file", directory, Page, ReadOnly, Shared, 0));
        Assert.Equal(-(long)LinuxErrno.NoDevice, Call("map_file", 1, Page, ReadWrite, Shared, 0));
        Assert.Equal(0, Mappings);

        Assert.Equal(0, Call("map_file", file, Page, ReadWrite, Shared, 0));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("synchronize", 1, Page, 4));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("synchronize", 0, Page, 5));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("protect", 1, Page, ReadOnly));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("protect", 0, Page, 0x100));
        Assert.Equal(-(long)LinuxErrno.Invalid, Call("protect", 0, Page, 0x100 | ReadWrite));
        Assert.Equal(-(long)LinuxErrno.NoMemory, Call("protect", 0, -Page, ReadWrite));
        Assert.Equal(0, Call("protect", 0, 0, ReadOnly));
        Call("put", 0, 'X');

        // What is there of a range with a hole is for what was asked until there
        Assert.Equal(0, Call("resize", file, 4 * Large));
        Assert.Equal(0, Call("map_file", file, 4 * Large, ReadWrite, Private, 0));
        Assert.Equal(0, Call("give_back", 2 * Large, Large));
        Assert.Equal(-(long)LinuxErrno.NoMemory, Call("protect", 0, 4 * Large, ReadOnly));
        Assert.Equal(-(long)LinuxErrno.NoMemory, Call("protect", 2 * Large, Large, ReadWrite));
        Assert.Equal(0, Call("protect", 0, 2 * Large, ReadWrite));
        Call("put", 0, 'X');
        Assert.Empty(_program.Logged);
    }

    [Fact]
    public unsafe void AreToldFromOtherMemory()
    {
        // (where a file is not to be read into such pages, the host has to know all of them)
        long file = Open("data", 2);
        Assert.Equal(0, Call("map_file", file, 2 * Large, ReadWrite, Shared, 0));
        long pages = _program.CallForPointer("where");
        Assert.True(AreOfFile(0, 1));
        Assert.True(AreOfFile(2 * Large - 1, 1));
        Assert.Equal(0, Call("give_back", Large, Large));
        Assert.True(AreOfFile(Large - 1, 1));
        Assert.False(AreOfFile(Large, 1));

        Assert.Equal(0, Call("map_file", -1, Large, ReadWrite, Private | 0x20, 0));
        pages = _program.CallForPointer("where");
        Assert.False(AreOfFile(0, (int)Large));

        bool AreOfFile(long place, int length)
        {
            var memory = _program.Host.Memory;
            return memory.AreOfFile((byte*)memory.PointerTo(pages, 1, writes: false) + place, length);
        }
    }

    [Fact]
    public void AreBesideOtherPages()
    {
        File.WriteAllBytes(FilePath, [.. Enumerable.Range(0, 40).SelectMany(static page => Enumerable.Repeat((byte)page, (int)Page))]);
        Assert.Equal(0, Call("mixed", Open("data", 0)));
    }
}

/// <summary>For a program with a memory of its own, which has the file's pages in it.</summary>
public sealed class IsolatedFileMappingTests() : FileMappingTests(AddressModel.Isolated);

/// <summary>For a program whose pointers are addresses of the host.</summary>
public sealed class HostAddressFileMappingTests() : FileMappingTests(AddressModel.Host);

/// <summary>As on macOS, which is given no such page to read a file into, or to write one from.</summary>
public sealed class IsolatedCopiedFileMappingTests() : FileMappingTests(AddressModel.Isolated, copies: true);

/// <inheritdoc cref="IsolatedCopiedFileMappingTests"/>
public sealed class HostAddressCopiedFileMappingTests() : FileMappingTests(AddressModel.Host, copies: true);

/// <summary>The pages of files in a memory of a program's own, without the program.</summary>
public sealed class FilePagesTests
{
    [Fact]
    public void AreNoMemoryBeforeTheyAreAccessed()
    {
        // What takes their place when they are given back is no more
        Assert.SkipUnless(OperatingSystem.IsLinux(), "It is Linux that tells what of a range has a place in memory.");
        const long Size = 1 << 28;
        string path = Path.GetTempFileName();
        try
        {
            using var memory = LinearMemory.Allocate(1 << 20);
            memory.Maximum = memory.Capacity;
            using var pages = new LinearProgramMemory(memory, 4096);
            using var file = File.OpenHandle(path, access: FileAccess.ReadWrite);
            RandomAccess.SetLength(file, Size);
            for (int i = 0; i < 2; i++)
            {
                long at = pages.MapFile(file, Size, 1, shared: true, 0);
                Assert.InRange(at, 1, long.MaxValue);
                pages.Unmap(at, at + Size);
                Assert.InRange(Resident(memory.Pointer + at, memory.Pointer + at + Size), 0, 1 << 20);

                // (what the program wrote to beside them is zero when it is given out again)
                long own = pages.Map(4096)!.Value;
                pages.GetWritableSpan(own, 4096).Fill(1);
                at = pages.MapFile(file, Size, 1, shared: true, 0);
                pages.Unmap(own, own + 4096);
                pages.Unmap(at, at + Size);
                Assert.Equal(own, pages.Map(4 * 4096));
                Assert.Equal(-1, pages.GetSpan(own, 4 * 4096).IndexOfAnyExcept((byte)0));
                pages.Unmap(own, own + 4 * 4096);
            }
        }
        finally
        {
            File.Delete(path);
        }

        // How many bytes of the process's addresses between two have a place in memory
        static long Resident(long start, long end)
        {
            long found = 0;
            bool isWithin = false;
            foreach (string line in File.ReadLines("/proc/self/smaps"))
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts[0].Split('-') is [var from, var to] && long.TryParse(from, System.Globalization.NumberStyles.HexNumber, null, out long first))
                {
                    isWithin = first < end && Convert.ToInt64(to, 16) > start;
                }
                else if (isWithin && parts[0] == "Rss:")
                {
                    found += long.Parse(parts[1]) * 1024;
                }
            }

            return found;
        }
    }

    [Fact]
    public unsafe void AreTheFilesAgainWithoutThoseBesideThem()
    {
        // As where a page of the system's is four of the program's: what is beside a range in one keeps what was written to it
        Assert.SkipUnless(OperatingSystem.IsLinux() && Environment.SystemPageSize == 4096, "Only Linux has them be the file's again.");
        const int Page = 4096, Large = 4 * Page, Size = 3 * Large - Page, ReadWrite = 3;
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [.. Enumerable.Repeat((byte)'a', 3 * Large)]);
            using var file = File.OpenHandle(path);
            long length = Size;
            long start = HostKernel.Map(file, ref length, ReadWrite, shared: false, 0, out _);
            Assert.InRange(start, 1, long.MaxValue);

            // (from a place that a larger page would begin at: the numbers are what the pages are asked by)
            long at = (start + Large - 1) / Large * Large, end = start + Size;
            var pages = new SystemPages(at, end, ReadWrite, shared: false, isFile: true, Large);
            new Span<byte>((void*)at, (int)(end - at)).Fill((byte)'b');
            Assert.Equal(-(long)LinuxErrno.Invalid, pages.Drop(at, at + Page));
            Assert.Equal(-(long)LinuxErrno.Invalid, pages.Drop(at + Page, at + Large));
            Assert.Equal(-1, new Span<byte>((void*)at, (int)(end - at)).IndexOfAnyExcept((byte)'b'));
            Assert.Equal(0, pages.Drop(at, at + Large));
            Assert.Equal(Large, new Span<byte>((void*)at, (int)(end - at)).IndexOf((byte)'b'));
            HostKernel.Unmap(start, Size);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AreNotInAMemoryThatTakesNoPages(bool isGuarded)
    {
        // (one that is not guarded is a block of an allocator's, and Windows puts no pages in place of others)
        Assert.SkipWhen(isGuarded && !OperatingSystem.IsWindows(), "The memory takes them.");
        string path = Path.GetTempFileName();
        try
        {
            using var memory = isGuarded ? LinearMemory.Allocate(1 << 20) : LinearMemory.AllocateUnguarded(1 << 20);
            using var pages = new LinearProgramMemory(memory, 4096);
            using var file = File.OpenHandle(path);
            Assert.Equal(-(long)LinuxErrno.NoDevice, pages.MapFile(file, 4096, 1, shared: true, 0));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
