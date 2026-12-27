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
        long synchronize(long from, long length, long flags) { return CALL(227, at + from, length, flags, 0, 0); }
        long protect(long from, long length, long protection) { return CALL(226, at + from, length, protection, 0, 0); }
        long drop(long from, long length) { return CALL(233, at + from, length, 4, 0, 0); }
        long resize(long fd, long length) { return CALL(46, fd, length, 0, 0, 0); }
        long write_at(long fd, long place, long value) { char c = (char)value; return CALL(68, fd, &c, 1, place, 0); }
        long read_into_it(long fd, long place) { return CALL(67, fd, at + place, 1, 0, 0); }
        long write_from_it(long fd, long place) { return CALL(68, fd, at + place, 1, place, 0); }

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

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-mapping-").FullName;
    private readonly LinuxProgram _program;

    protected FileMappingTests(AddressModel model)
    {
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        Assert.SkipWhen(model == AddressModel.Isolated && OperatingSystem.IsWindows(), "Windows puts no pages of a file in place of others.");
        File.WriteAllText(FilePath, new string('a', (int)Page) + "bcd");
        _program = LinuxProgram.BuildFreestanding(Source, model);
        _program.Host.RootDirectory = _directory;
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
        // (as large as the pages of any system. A page that may not be written to is told by the system, which does not read into it)
        const long Large = 4 * Page;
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
        Assert.Empty(_program.Logged);
    }

    [Fact]
    public void AreBesideOtherPages()
    {
        File.WriteAllBytes(FilePath, [.. Enumerable.Range(0, 40).SelectMany(static page => Enumerable.Repeat((byte)page, (int)Page))]);
        Assert.Equal(0, Call("mixed", Open("data", 0)));
    }
}

/// <summary>For a program with a memory of its own, which has the file's pages in it.</summary>
public sealed class IsolatedFileMappingTests() : FileMappingTests(AddressModel.Isolated)
{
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

/// <summary>For a program whose pointers are addresses of the host.</summary>
public sealed class HostAddressFileMappingTests() : FileMappingTests(AddressModel.Host);
