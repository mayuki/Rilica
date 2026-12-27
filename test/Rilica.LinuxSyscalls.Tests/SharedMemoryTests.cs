using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Memory that a program has in common with the processes that it makes (<c>mmap</c> with <c>MAP_SHARED</c> and no file)
/// or with any other (<c>shmget</c>).
/// </summary>
public abstract class SharedMemoryTests(AddressModel model)
{
    private const string Source =
        """
        static char *at;
        static long keep(long result) { if (result > 0) { at = (char *)result; return 0; } return result; }
        static int all(const char *p, long n, char value) { while (n--) if (*p++ != value) return 0; return 1; }
        static void fill(char *p, long n, char value) { while (n--) *p++ = value; }

        long map_as(long length, long flags) { return keep(CALL(222, 0, length, 3, flags, -1)); }
        long give_back(long from, long length) { return unmap(at + from, length); }
        long give_back_at(long address, long length) { return unmap((char *)address, length); }
        long protect(long from, long length, long protection) { return CALL(226, at + from, length, protection, 0, 0); }
        long drop(long from, long length) { return CALL(233, at + from, length, 4, 0, 0); }
        long synchronize(long from, long length) { return CALL(227, at + from, length, 4, 0, 0); }
        long put(long place, long value) { return at[place] = (char)value; }
        long get(long place) { return at[place]; }
        long get_at(long address) { return *(char *)address; }
        long where(void) { return (long)at; }

        long segment_of(long key, long size, long flags) { return CALL(194, key, size, flags, 0, 0); }
        long attach(long id, long flags) { return keep(CALL(196, id, 0, flags, 0, 0)); }
        long attach_at(long id, long place) { return CALL(196, id, place, 0, 0, 0); }
        long detach(long address) { return CALL(197, address, 0, 0, 0, 0); }
        long remove_segment(long id) { return CALL(195, id, 0, 0, 0, 0); }
        static struct { int key; unsigned uid, gid, cuid, cgid, mode; long unused[3]; long size, attached, detached, changed; int creator, last; long count, more[2]; } status;
        long tell(long id) { return CALL(195, id, 2, &status, 0, 0); }
        long tell_nowhere(long id) { return CALL(195, id, 2, -8, 0, 0); }
        long told_key(void) { return status.key; }
        long told_mode(void) { return status.mode; }
        long told_size(void) { return status.size; }
        long told_count(void) { return status.count; }
        long told_creator(void) { return status.creator; }
        long told_owner(void) { return status.uid; }
        long told_change(void) { return status.changed; }
        long set_mode(long id, long mode) { status.mode = mode; return CALL(195, id, 1, &status, 0, 0); }

        // Pages of both kinds, given out and taken back as they come
        long mixed(void)
        {
            enum { N = 24, PAGE = 4096 };
            char *place[N] = { 0 };
            long length[N] = { 0 };
            unsigned random = 1;
            for (int turn = 0; turn < 3000; turn++)
            {
                random = random * 1103515245 + 12345;
                int i = (random >> 16) % N;
                if (place[i])
                {
                    if (!all(place[i], length[i], (char)(i + 1))) return 1;
                    if (unmap(place[i], length[i])) return 2;
                    place[i] = 0;
                    continue;
                }

                length[i] = ((random >> 21) % 9 + 1) * PAGE;
                place[i] = (char *)CALL(222, 0, length[i], 3, (random >> 30) & 1 ? 0x21 : 0x22, -1);
                if ((long)place[i] <= 0) return 3;
                if (!all(place[i], length[i], 0)) return 4;
                fill(place[i], length[i], (char)(i + 1));
            }

            for (int i = 0; i < N; i++) if (place[i] && !all(place[i], length[i], (char)(i + 1))) return 5;
            return 0;
        }
        """;

    private const long Page = 4096, Private = 0x22, Shared = 0x21, HugePages = 0x40000;
    private const long Create = 0x200, Exclusive = 0x400, ReadOnly = 0x1000;

    /// <summary>As large as the pages of any system, of which one that has several of the program's is one.</summary>
    private const long Large = 16 * Page;

    private LinuxProgram Build() => LinuxProgram.BuildFreestanding(Source, model);

    /// <summary>
    /// What Linux says of the page at an address of the program's: what may be done with it and whether it is shared
    /// (<c>rw-s</c>, or <c>rw-p</c> if not), and which file it is of, by its device and number. Shared pages without a file
    /// are of one that Linux makes for each <c>mmap</c>.
    /// </summary>
    private (string Kind, string File) PageAt(LinuxProgram program, long address)
    {
        long place = address + (model == AddressModel.Host ? 0 : program.Program.Memory.Pointer);
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            string[] parts = line.Split(' ', 3), range = parts[0].Split('-');
            if (Convert.ToInt64(range[0], 16) <= place && place < Convert.ToInt64(range[1], 16))
            {
                return (parts[1], FileOf(line));
            }
        }

        return ("", "");
    }

    /// <param name="line">One of <c>/proc/self/maps</c>: from-to kind offset device number name.</param>
    private static string FileOf(string line) => string.Join(' ', line.Split(' ', 6)[3..5]);

    [Fact]
    public void PagesAreGivenZeroedAndTakenBack()
    {
        using var program = Build();
        Assert.Equal(0, program.Call<long>("map_as", 3 * Page, Shared));
        Assert.Equal((0, 0), (program.Call<long>("get", 0L), program.Call<long>("get", 3 * Page - 1)));
        program.Call<long>("put", 0L, 1L);
        program.Call<long>("put", 2 * Page, 3L);

        // The part that is given back leaves the rest as it is
        Assert.Equal(0, program.Call<long>("give_back", Page, Page));
        Assert.Equal((1, 3), (program.Call<long>("get", 0L), program.Call<long>("get", 2 * Page)));
        Assert.Equal(0, program.Call<long>("give_back", 0L, 3 * Page));
        Assert.Equal(0, program.Call<long>("mixed"));
    }

    [Fact]
    public void PagesKeepWhatIsInThemWhenTheyAreNotNeeded()
    {
        // (what another process may read yet is not dropped, as it is of a page that is the program's alone)
        using var program = Build();
        Assert.Equal(0, program.Call<long>("map_as", 2 * Large, Shared));
        program.Call<long>("put", 0L, 1L);
        Assert.Equal(0, program.Call<long>("drop", 0L, 2 * Large));
        Assert.Equal(1, program.Call<long>("get", 0L));
        Assert.Equal(0, program.Call<long>("synchronize", 0L, 2 * Large));

        Assert.Equal(0, program.Call<long>("protect", 0L, Large, 0L));
        Assert.Equal(0, program.Call<long>("protect", 0L, Large, 3L));
        Assert.Equal(1, program.Call<long>("get", 0L));
    }

    [Fact]
    public void PagesAreInCommonForTheSystem()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux alone tells of each page whether it is shared.");
        using var program = Build();
        Assert.Equal(0, program.Call<long>("map_as", 2 * Page, Shared));
        long shared = program.Call<long>("where");
        Assert.Equal(("rw-s", "rw-s"), (PageAt(program, shared).Kind, PageAt(program, shared + Page).Kind));
        Assert.True(program.Host.Memory.IsShared(shared + Page + 5));

        Assert.Equal(0, program.Call<long>("map_as", Page, Private));
        long own = program.Call<long>("where");
        Assert.Equal("rw-p", PageAt(program, own).Kind);
        Assert.False(program.Host.Memory.IsShared(own));

        // What is given back is there no more: a memory of the program's own has a page of its own there again. With
        // addresses of the host another thread may have a page there at once, as .NET has shared ones for its code.
        Assert.Equal(0, program.Call<long>("map_as", 2 * Large, Shared));
        long other = program.Call<long>("where");
        Assert.Equal(0, program.Call<long>("protect", 0L, Large, 1L));
        var (kind, file) = PageAt(program, other);
        Assert.Equal(("r--s", "rw-s"), (kind, PageAt(program, other + Large).Kind));
        Assert.Equal(0, program.Call<long>("give_back", 0L, 2 * Large));
        Assert.DoesNotContain(File.ReadLines("/proc/self/maps"), line => FileOf(line) == file);
        Assert.False(program.Host.Memory.IsShared(other));
        if (model == AddressModel.Isolated)
        {
            Assert.Equal("rw-p", PageAt(program, other).Kind);
        }
    }

    [Fact]
    public void PagesOfNoKindOrThatAreToBeHugeAreRefused()
    {
        using var program = Build();
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("map_as", Page, 0x20L));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("map_as", Page, 0x23L));
        Assert.Equal(-(long)LinuxErrno.NoMemory, program.Call<long>("map_as", 2L << 20, Shared | HugePages));
        Assert.Equal(-(long)LinuxErrno.NoMemory, program.Call<long>("map_as", 2L << 20, Private | HugePages));
        Assert.Equal(-(long)LinuxErrno.NoMemory, program.Call<long>("map_as", 1L << 56, Shared));
        Assert.Equal(-(long)LinuxErrno.NoMemory, program.Call<long>("map_as", 0x7fffffffffffe000, Shared));
    }

    /// <summary>
    /// A program, and whether its segments are the system's, as those of one are that starts by itself, or known to its host
    /// alone.
    /// </summary>
    private LinuxProgram BuildFor(bool ofTheSystem)
    {
        Assert.SkipUnless(!ofTheSystem || HostKernel.HasSegments, "The system's segments are used on Linux.");
        var program = Build();
        if (ofTheSystem)
        {
            program.Host.TakeSurroundings();
        }

        return program;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentIsFoundByItsKeyAndLastsUntilNobodyHasIt(bool ofTheSystem)
    {
        using var program = BuildFor(ofTheSystem);
        long key = Random.Shared.Next(1, int.MaxValue);
        Assert.Equal(-(long)LinuxErrno.NoEntry, program.Call<long>("segment_of", key, 100L, 0L));
        long id = program.Call<long>("segment_of", key, Page + 100, Create | Exclusive | 0x180);
        Assert.True(id >= 0, $"{id}");
        try
        {
            Assert.Equal(-(long)LinuxErrno.Exists, program.Call<long>("segment_of", key, 100L, Create | Exclusive | 0x180));
            Assert.Equal(id, program.Call<long>("segment_of", key, 100L, Create | 0x180));
            Assert.Equal(id, program.Call<long>("segment_of", key, 0L, 0L));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("segment_of", key, 3 * Page, 0L));

            // What is written by one address is there by the other, which may be the same one
            Assert.Equal(0, program.Call<long>("attach", id, 0L));
            long first = program.Call<long>("where");
            Assert.Equal((0, 0), (program.Call<long>("get", 0L), program.Call<long>("get", Page + 99)));
            program.Call<long>("put", 7L, 70L);
            Assert.Equal(0, program.Call<long>("attach", id, 0L));
            long second = program.Call<long>("where");
            Assert.Equal(70, program.Call<long>("get", 7L));
            Assert.True(program.Host.Memory.IsShared(second));

            Assert.Equal(0, program.Call<long>("tell", id));
            Assert.Equal((key, 0x180, Page + 100, 2), (program.Call<long>("told_key"), program.Call<long>("told_mode"), program.Call<long>("told_size"), program.Call<long>("told_count")));
            Assert.Equal(ofTheSystem ? Environment.ProcessId : 1, program.Call<long>("told_creator"));
            Assert.InRange(program.Call<long>("told_change"), DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Assert.Equal(0, program.Call<long>("set_mode", id, 0x100L | 0x80));
            Assert.Equal(0, program.Call<long>("detach", first));
            Assert.Equal(0, program.Call<long>("tell", id));
            Assert.Equal((0x180, 1), (program.Call<long>("told_mode"), program.Call<long>("told_count")));

            // One that is removed has no key any more, and is there for who has it
            Assert.Equal(0, program.Call<long>("remove_segment", id));
            Assert.Equal(-(long)LinuxErrno.NoEntry, program.Call<long>("segment_of", key, 100L, 0L));
            Assert.Equal(70, program.Call<long>("get", 7L));
            Assert.Equal(0, program.Call<long>("tell", id));
            Assert.Equal((0, 0x380), (program.Call<long>("told_key"), program.Call<long>("told_mode")));
            Assert.Equal(0, program.Call<long>("detach", second));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("detach", second));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("attach", id, 0L));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("tell", id));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("remove_segment", id));
            Assert.False(program.Host.Memory.IsShared(second));
        }
        finally
        {
            program.Call<long>("remove_segment", id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentWithoutAKeyIsNewEachTime(bool ofTheSystem)
    {
        using var program = BuildFor(ofTheSystem);
        long one = program.Call<long>("segment_of", 0L, 10L, 0x180L), other = program.Call<long>("segment_of", 0L, 10L, 0x180L);
        try
        {
            Assert.True(one >= 0 && other >= 0 && one != other, $"{one} {other}");
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("segment_of", 0L, 0L, 0x180L));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("attach_at", one, 1L << 30));
            Assert.Equal(-(long)LinuxErrno.Fault, program.Call<long>("tell_nowhere", one));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("detach", 1L << 30));

            // A segment that nobody has is there with what is in it, until it is removed
            Assert.Equal(0, program.Call<long>("attach", one, 0L));
            program.Call<long>("put", 1L, 11L);
            Assert.Equal(0, program.Call<long>("detach", program.Call<long>("where")));
            Assert.Equal(0, program.Call<long>("attach", other, 0L));
            Assert.Equal(0, program.Call<long>("get", 1L));
            Assert.Equal(0, program.Call<long>("attach", one, 0L));
            Assert.Equal(11, program.Call<long>("get", 1L));

            // (pages for other things are found beside those of one that can only be read)
            Assert.Equal(0, program.Call<long>("attach", one, ReadOnly));
            Assert.Equal(11, program.Call<long>("get", 1L));
            Assert.Equal(0, program.Call<long>("map_as", 8L << 20, Private));
            Assert.Equal(0, program.Call<long>("mixed"));
        }
        finally
        {
            program.Call<long>("remove_segment", one);
            program.Call<long>("remove_segment", other);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentStaysWhenItIsUnmappedAsPagesAre(bool ofTheSystem)
    {
        // (munmap in place of shmdt: whoever maps pages after that has others than those of the segment)
        using var program = BuildFor(ofTheSystem);
        long id = program.Call<long>("segment_of", 0L, 2 * Large, 0x180L);
        try
        {
            Assert.Equal(0, program.Call<long>("attach", id, 0L));
            long segment = program.Call<long>("where");
            program.Call<long>("put", 7L, 70L);
            program.Call<long>("put", Large + 7, 71L);
            Assert.Equal(0, program.Call<long>("give_back", 0L, Large));
            Assert.Equal(71, program.Call<long>("get", Large + 7));
            Assert.Equal(0, program.Call<long>("give_back", Large, Large));
            Assert.Equal(0, program.Call<long>("tell", id));
            Assert.Equal(0, program.Call<long>("told_count"));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("detach", segment));

            Assert.Equal(0, program.Call<long>("map_as", 2 * Large, Private));
            long own = program.Call<long>("where");
            Assert.Equal(0, program.Call<long>("get", 7L));
            program.Call<long>("put", 7L, 1L);
            Assert.Equal(0, program.Call<long>("attach", id, 0L));
            segment = program.Call<long>("where");
            Assert.NotEqual(own, segment);
            Assert.Equal((70, 71), (program.Call<long>("get", 7L), program.Call<long>("get", Large + 7)));

            // The end of the segment is none of the other pages
            Assert.Equal(0, program.Call<long>("remove_segment", id));
            Assert.Equal(0, program.Call<long>("detach", segment));
            Assert.Equal(1, program.Call<long>("get_at", own + 7));
            Assert.Equal(0, program.Call<long>("mixed"));
            Assert.Equal(1, program.Call<long>("get_at", own + 7));
        }
        finally
        {
            program.Call<long>("remove_segment", id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentIsUnmappedAsOftenAsItWasAttached(bool ofTheSystem)
    {
        using var program = BuildFor(ofTheSystem);
        long id = program.Call<long>("segment_of", 0L, Large, 0x180L);
        Assert.Equal(0, program.Call<long>("attach", id, 0L));
        long first = program.Call<long>("where");
        program.Call<long>("put", 7L, 70L);
        Assert.Equal(0, program.Call<long>("attach", id, 0L));
        Assert.Equal(0, program.Call<long>("remove_segment", id));
        Assert.Equal(0, program.Call<long>("give_back", 0L, Large));
        Assert.Equal(70, program.Call<long>("get_at", first + 7));
        Assert.Equal(0, program.Call<long>("tell", id));
        Assert.Equal(1, program.Call<long>("told_count"));
        Assert.Equal(0, program.Call<long>("detach", first));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("tell", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentIsUnmappedPartByPart(bool ofTheSystem)
    {
        using var program = BuildFor(ofTheSystem);
        long id = program.Call<long>("segment_of", 0L, 2 * Large, 0x180L);
        Assert.Equal(0, program.Call<long>("attach", id, 0L));
        long first = program.Call<long>("where");
        Assert.Equal(0, program.Call<long>("give_back", 0L, Large));
        Assert.Equal(0, program.Call<long>("attach", id, 0L));
        long second = program.Call<long>("where");
        Assert.Equal(0, program.Call<long>("remove_segment", id));

        // The rest of the first time, and then the second one as a whole
        Assert.Equal(0, program.Call<long>("give_back_at", first + Large, Large));
        Assert.Equal(0, program.Call<long>("tell", id));
        Assert.Equal(1, program.Call<long>("told_count"));
        program.Call<long>("put", 7L, 70L);
        Assert.Equal(0, program.Call<long>("detach", second));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("tell", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentIsAsItWasAskedForEachTime(bool ofTheSystem)
    {
        // What the program said of its pages is over once it has given them back, in whichever way
        using var program = BuildFor(ofTheSystem);
        long id = program.Call<long>("segment_of", 0L, 2 * Large, 0x180L);
        foreach (bool detaches in (bool[])[true, false])
        {
            Assert.Equal(0, program.Call<long>("attach", id, 0L));
            Assert.Equal(0, program.Call<long>("protect", 0L, Large, 1L));
            Assert.Equal(0, program.Call<long>("protect", Large, Large, 0L));
            Assert.Equal(0, detaches ? program.Call<long>("detach", program.Call<long>("where")) : program.Call<long>("give_back", 0L, 2 * Large));
            Assert.Equal(0, program.Call<long>("attach", id, 0L));
            program.Call<long>("put", 7L, 70L);
            program.Call<long>("put", Large + 7, 71L);
            Assert.Equal((70, 71), (program.Call<long>("get", 7L), program.Call<long>("get", Large + 7)));
            Assert.Equal(0, program.Call<long>("detach", program.Call<long>("where")));
        }

        Assert.Equal(0, program.Call<long>("remove_segment", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentIsAskedForAsLinuxHasIt(bool ofTheSystem)
    {
        const long Remap = 0x4000;
        using var program = BuildFor(ofTheSystem);
        long key = Random.Shared.Next(1, int.MaxValue);
        long id = program.Call<long>("segment_of", key, 10L, Create | Exclusive | 0x180);
        try
        {
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("segment_of", key, -1L, 0L));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("segment_of", 0L, -1L, 0x180L));
            Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("attach", id, Remap));
        }
        finally
        {
            program.Call<long>("remove_segment", id);
        }
    }

    [Fact]
    public void ASegmentIsForWhomItsModeSays()
    {
        // (the host's own, whose program is a user without rights over others)
        using var program = Build();
        long key = Random.Shared.Next(1, int.MaxValue);
        long id = program.Call<long>("segment_of", key, 10L, Create | Exclusive | 0x100);
        Assert.Equal(-(long)LinuxErrno.Access, program.Call<long>("attach", id, 0L));
        Assert.Equal(-(long)LinuxErrno.Access, program.Call<long>("segment_of", key, 10L, 0x180L));
        Assert.Equal(id, program.Call<long>("segment_of", key, 10L, 0x100L));
        Assert.Equal(0, program.Call<long>("attach", id, ReadOnly));
        Assert.Equal(0, program.Call<long>("tell", id));

        // Its owner says anew who may do what, also where that is nobody now
        Assert.Equal(0, program.Call<long>("set_mode", id, 0L));
        Assert.Equal(-(long)LinuxErrno.Access, program.Call<long>("tell", id));
        Assert.Equal(-(long)LinuxErrno.Access, program.Call<long>("attach", id, ReadOnly));
        Assert.Equal(0, program.Call<long>("set_mode", id, 0x180L));
        Assert.Equal(0, program.Call<long>("attach", id, 0L));
    }

    [Fact]
    public void ASegmentIsGivenBackWithItsHost()
    {
        using var program = BuildFor(ofTheSystem: true);
        long id = program.Call<long>("segment_of", 0L, Page, 0x180L);
        using var other = Build();
        other.Host.TakeSurroundings();
        try
        {
            Assert.Equal(0, program.Call<long>("attach", id, 0L));
            Assert.Equal(0, other.Call<long>("tell", id));
            Assert.Equal(1, other.Call<long>("told_count"));
            program.Host.Dispose();
            Assert.Equal(0, other.Call<long>("tell", id));
            Assert.Equal(0, other.Call<long>("told_count"));
        }
        finally
        {
            other.Call<long>("remove_segment", id);
        }
    }

    [Fact]
    public void ASegmentOfTheSystemIsThereForOtherProcesses()
    {
        using var program = BuildFor(ofTheSystem: true);
        string file = Path.GetTempFileName();
        using var other = new OtherProcess(file);
        File.Delete(file);
        long id = program.Call<long>("segment_of", 0L, 2 * Page, 0x180L);
        try
        {
            Assert.Equal(0, program.Call<long>("attach", id, 0L));
            program.Call<long>("put", Page, 5L);
            Assert.Equal("0", other.Ask($"attach u {id}"));
            Assert.Equal("5", other.Ask($"get u {Page}"));
            Assert.Equal("0", other.Ask($"put u {Page + 1} 6"));
            Assert.Equal(6, program.Call<long>("get", Page + 1));
            Assert.Equal(0, program.Call<long>("tell", id));
            Assert.Equal(2, program.Call<long>("told_count"));
        }
        finally
        {
            program.Call<long>("remove_segment", id);
        }
    }

    [Fact]
    public void ASegmentIsNoOtherHostsUnlessItIsTheSystems()
    {
        using var program = Build();
        using var other = Build();
        long key = Random.Shared.Next(1, int.MaxValue);
        Assert.True(program.Call<long>("segment_of", key, 10L, Create | Exclusive | 0x180) >= 0);
        Assert.Equal(-(long)LinuxErrno.NoEntry, other.Call<long>("segment_of", key, 10L, 0L));
    }

    [Fact]
    public void AProgramHasThemByTheFunctionsOfTheLibrary()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/mman.h>
            #include <sys/shm.h>
            int main(void)
            {
                char *pages = mmap(NULL, 1 << 20, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
                if (pages == MAP_FAILED) return perror("mmap"), 1;
                strcpy(pages + 5000, "shared");
                int id = shmget(IPC_PRIVATE, 5000, IPC_CREAT | 0600);
                char *segment = shmat(id, NULL, 0);
                if (id < 0 || segment == (void *)-1) return perror("shmget"), 2;
                strcpy(segment, pages + 5000);
                struct shmid_ds status;
                if (shmctl(id, IPC_STAT, &status)) return perror("shmctl"), 3;
                printf("%s %zu %lu %o\n", segment, status.shm_segsz, status.shm_nattch, status.shm_perm.mode);
                if (shmctl(id, IPC_RMID, NULL) || shmdt(segment)) return perror("shmdt"), 4;
                if (shmat(id, NULL, 0) != (void *)-1 || errno != EINVAL) return 5;
                return munmap(pages, 1 << 20);
            }
            """, model);

        Assert.Empty(program.Warnings);
        Assert.Equal(0, program.Run());
        Assert.Equal("shared 5000 1 600\n", program.Output);
        Assert.Equal("", program.Error);
    }
}

/// <summary>For a program with a memory of its own, which has the shared pages in it.</summary>
public sealed class IsolatedSharedMemoryTests() : SharedMemoryTests(AddressModel.Isolated);

/// <summary>For a program whose pointers are addresses of the host.</summary>
public sealed class HostAddressSharedMemoryTests() : SharedMemoryTests(AddressModel.Host);
