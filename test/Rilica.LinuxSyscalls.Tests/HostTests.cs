using System.Diagnostics;
using System.Text;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What the host answers to system calls, asked by programs without a C library, whichever memory they have.</summary>
public abstract class HostTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-linux-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void LeavesArgumentsEnvironmentAndAuxiliaryVectorWhereTheStartFindsThem()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            void _start_c(long *p)
            {
                long count = *p++;
                write_to(1, count == 2 ? "two:" : "not two:");
                for (; *p; p++) { write_to(1, (char *)*p); write_to(1, ";"); }
                for (p++; *p; p++) { write_to(1, (char *)*p); write_to(1, ";"); }
                int page = 0, random = 0, threads = 0, vectors = 0, others = 0;
                for (p++; *p; p += 2)
                {
                    if (p[0] == 6) page = p[1] == 4096;
                    else if (p[0] == 25) random = ((char *)p[1])[0] == 7 && ((char *)p[1])[15] == 7;
                    else if (p[0] == 0x10000) threads = p[1] == 1;
                    else if (p[0] == 16) vectors = p[1] >> 1 & 1;
                    else if ((p[0] < 11 || p[0] > 14) && p[0] != 26) others++;
                }
                write_to(1, page && random && vectors && !others ? "ok" : "wrong");
                if (threads) write_to(1, ", of several threads");
                CALL(94, 0x105, 0, 0, 0, 0);
                write_to(1, "not here");
            }
            """, model);
        program.Host.Arguments.Add("à");
        program.Host.EnvironmentVariables["HOME"] = "/home";
        program.Host.Random = static buffer => buffer.Fill(7);

        // (a code has 8 bits)
        Assert.Equal(5, program.Run());
        Assert.Equal("two:program;à;HOME=/home;ok" + (model == AddressModel.Host ? ", of several threads" : ""), program.Output);
    }

    [Fact]
    public void ReadsAndWritesFiles()
    {
        File.WriteAllText(Path.Combine(_directory, "there.txt"), "0123456789");
        using var program = LinuxProgram.BuildFreestanding(
            """
            static char buffer[64];
            static int same(const char *text) { long i = 0; for (; text[i]; i++) if (buffer[i] != text[i]) return 0; return 1; }

            long files(long wrong)
            {
                if (open_at("/none.txt", 0) != -2) return 1;
                long fd = open_at("there.txt", 2);
                if (fd != 3 || read_from(fd, buffer, 4) != 4 || !same("0123")) return 2;

                // (a place of the call's own does not move the descriptor's)
                if (CALL(67, fd, buffer, 3, 7, 0) != 3 || !same("789")) return 3;
                if (CALL(68, fd, "AB", 2, 8, 0) != 2) return 4;
                if (CALL(62, fd, 0, 1, 0, 0) != 4 || CALL(62, fd, -2, 2, 0, 0) != 8) return 5;
                if (read_from(fd, buffer, 64) != 2 || !same("AB") || read_from(fd, buffer, 64) != 0) return 6;
                if (CALL(62, fd, -1, 0, 0, 0) != -22 || CALL(62, 1, 0, 1, 0, 0) != -29) return 7;
                for (int advice = 0; advice < 8; advice++) if (CALL(223, fd, 0, 0, advice, 0) != (advice < 6 ? 0 : -22)) return 70 + advice;
                if (CALL(223, fd, 0, -1, 0, 0) != -22 || CALL(223, 77, 0, 0, 0, 0) != -9 || CALL(223, 1, 0, 0, 0, 0) != -29) return 78;
                if (CALL(46, fd, 5, 0, 0, 0) || CALL(62, fd, 0, 2, 0, 0) != 5) return 8;
                if (close_it(fd) || close_it(fd) != -9) return 9;

                // Made, only made, emptied, added to
                fd = open_at("/new.txt", 0x41);
                if (fd != 3 || write_to(fd, "one") != 3 || read_from(fd, buffer, 1) != -9 || close_it(fd)) return 10;
                if (open_at("/new.txt", 0xC1) != -17) return 11;
                fd = open_at("new.txt", 0x401);
                if (write_to(fd, "two") != 3 || CALL(25, fd, 3, 0, 0, 0) != 0x401 || close_it(fd)) return 12;
                fd = open_at("empty.txt", 0x241);
                struct { const void *p; long n; } v[3] = { { "ab", 2 }, { "", 0 }, { "cde", 3 } };
                if (CALL(66, fd, v, 3, 0, 0) != 5 || close_it(fd)) return 13;
                fd = open_at("empty.txt", 0);
                if (write_to(fd, "x") != -9) return 14;
                struct { void *p; long n; } r[2] = { { buffer + 10, 2 }, { buffer, 20 } };
                if (CALL(65, fd, r, 2, 0, 0) != 5 || !same("cde") || close_it(fd)) return 15;
                if (open_at("new.txt/x", 0) != -20 || open_at("new.txt", 0x4000) != -20 || open_at("/", 1) != -21) return 16;

                // A pointer that points at nothing, which only a write of nothing may have
                if (write_to(1, "") != 0 || CALL(64, 1, wrong, 5, 0, 0) != -14 || CALL(56, HERE, wrong, 0, 0, 0) != -14) return 17;
                return 0;
            }
            """, model);
        program.Host.RootDirectory = _directory;

        // (a program without a memory of its own is told only of a pointer near null)
        Assert.Equal(0, program.Call<long>("files", model == AddressModel.Isolated ? 1L << 40 : 16L));
        Assert.Equal("01234", File.ReadAllText(Path.Combine(_directory, "there.txt")));
        Assert.Equal("onetwo", File.ReadAllText(Path.Combine(_directory, "new.txt")));
        Assert.Equal("abcde", File.ReadAllText(Path.Combine(_directory, "empty.txt")));
    }

    [Fact]
    public void KeepsAProgramUnderItsRoot()
    {
        string root = Directory.CreateDirectory(Path.Combine(_directory, "root", "sub")).Parent!.FullName;
        File.WriteAllText(Path.Combine(_directory, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(root, "own.txt"), "own");
        using var program = LinuxProgram.BuildFreestanding(
            """
            long open_path(int which)
            {
                static const char *const paths[] = { "../secret.txt", "/../secret.txt", "sub/../../secret.txt", "/sub/../own.txt", "../own.txt", "" };
                return open_at(paths[which], 0);
            }
            long enter(void) { return CALL(49, "/sub", 0, 0, 0, 0); }
            long leave(void) { return CALL(49, "../..", 0, 0, 0, 0); }
            long out_by_a_directory(void) { long fd = open_at("/sub", 0x4000); return CALL(56, fd, "../../secret.txt", 0, 0, 0); }
            """, model);

        // Without a root there are no files
        Assert.Equal(-(long)LinuxErrno.NoEntry, program.Call<long>("open_path", 3));

        program.Host.RootDirectory = root;
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(-(long)LinuxErrno.Access, program.Call<long>("open_path", i));
        }

        Assert.Equal(3, program.Call<long>("open_path", 3));
        Assert.Equal(-(long)LinuxErrno.Access, program.Call<long>("open_path", 4));
        Assert.Equal(-(long)LinuxErrno.NoEntry, program.Call<long>("open_path", 5));
        Assert.Equal(0, program.Call<long>("enter"));
        Assert.Equal("/sub", program.Host.CurrentDirectory);
        Assert.Equal(4, program.Call<long>("open_path", 4));
        Assert.Equal(-(long)LinuxErrno.Access, program.Call<long>("leave"));
        Assert.Equal(-(long)LinuxErrno.Access, program.Call<long>("out_by_a_directory"));

        // Where the program was is no path of another root's
        program.Host.RootDirectory = Path.Combine(root, "sub");
        Assert.Equal("/", program.Host.CurrentDirectory);
    }

    [Fact]
    public void MakesListsRenamesAndRemovesDirectories()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            static char buffer[256];
            static long make(const char *path) { return CALL(34, HERE, path, 0755, 0, 0); }
            static long rename_to(const char *from, const char *to, long flags) { return CALL(276, HERE, from, HERE, to, flags); }
            static long remove_it(const char *path, long flags) { return CALL(35, HERE, path, flags, 0, 0); }
            struct entry { unsigned long number; long next; unsigned short size; unsigned char type; char name[]; };
            struct stat { unsigned long device, number; unsigned mode, links, user, group; unsigned long rdev, pad; long size; int block, pad2; long blocks; long times[6]; int unused[2]; };

            long directories(void)
            {
                if (make("d") || make("d") != -17 || make("no/d") != -2 || make("d/inner")) return 1;
                if (close_it(open_at("d/file", 0x41)) || make("d/file/x") != -20) return 2;

                // With room for some of the entries, then for the rest; then again from the start
                long fd = open_at("d", 0x4000);
                write_to(1, "list:");
                for (int again = 0; again < 2; again++)
                {
                    for (long n; (n = CALL(61, fd, buffer, 56, 0, 0)) > 0;)
                        for (long at = 0; at < n;)
                        {
                            struct entry *e = (struct entry *)(buffer + at);
                            write_to(1, e->name);
                            write_to(1, e->type == 4 ? "/ " : " ");
                            at += e->size;
                        }
                    if (CALL(62, fd, 0, 0, 0, 0) != 0) return 3;
                }
                if (CALL(61, fd, buffer, 8, 0, 0) != -22 || close_it(fd)) return 4;

                struct stat s;
                if (sizeof s != 128 || CALL(79, HERE, "d", &s, 0, 0) || (s.mode & 0170000) != 0040000) return 5;
                if (rename_to("d/file", "f", 0) || rename_to("d", "d/inner/x", 0) != -22 || rename_to("f", "d", 0) != -21) return 6;
                if (rename_to("f", "d/inner", 1) != -17 || rename_to("d", "f", 0) != -20 || rename_to("none", "x", 0) != -2) return 7;
                if (remove_it("d", 0) != -21 || remove_it("d", 0x200) != -39 || remove_it("f", 0x200) != -20) return 8;
                if (remove_it("d/inner", 0x200) || rename_to("d", "e", 0) || remove_it("e", 0x200) || remove_it("/", 0x200) != -16) return 9;

                // A file that is open and has lost its name is still what it was
                fd = open_at("f", 2);
                write_to(fd, "12345");
                if (remove_it("f", 0) || remove_it("f", 0) != -2) return 10;
                if (CALL(80, fd, &s, 0, 0, 0) || (s.mode & 0170000) != 0100000 || s.size != 5 || s.times[2] <= 0) return 11;
                if (CALL(80, 1, &s, 0, 0, 0) || (s.mode & 0170000) != 0010000) return 12;
                return 0;
            }
            """, model);
        program.Host.RootDirectory = _directory;

        Assert.Equal(0, program.Call<long>("directories"));
        Assert.Equal("list:./ ../ file inner/ ./ ../ file inner/ ", program.Output);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
    }

    [Fact]
    public void TellsWhichFileAPathOrADescriptorIsOf()
    {
        // A database finds by it that two paths are of one file, whose locks it must not lose by closing one of them
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        string file = Path.Combine(_directory, "file");
        File.WriteAllText(file, "text");
        File.WriteAllText(Path.Combine(_directory, "other"), "text");
        File.CreateSymbolicLink(Path.Combine(_directory, "symbolic"), "file");
        string hard = Path.Combine(_directory, "hard");
        using (var ln = OperatingSystem.IsWindows()
            ? System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", ["/c", "mklink", "/h", hard, file]) { RedirectStandardOutput = true })!
            : System.Diagnostics.Process.Start("ln", [file, hard]))
        {
            ln.WaitForExit();
        }

        using var program = LinuxProgram.BuildFreestanding(
            """
            static char buffer[1024];
            struct entry { unsigned long number; long next; unsigned short size; unsigned char type; char name[]; };
            struct stat { unsigned long device, number; unsigned mode, links, user, group; unsigned long rdev, pad; long size; int block, pad2; long blocks; long times[6]; int unused[2]; };
            static struct stat s, by_descriptor;
            static int is(const char *path, long flags) { return !CALL(79, HERE, path, &s, flags, 0) && s.device == by_descriptor.device && s.number == by_descriptor.number; }
            static int same(const char *a, const char *b) { while (*a && *a == *b) a++, b++; return *a == *b; }

            long check(void)
            {
                long fd = open_at("file", 2);
                if (CALL(80, fd, &by_descriptor, 0, 0, 0) || by_descriptor.links != 2 || by_descriptor.size != 4 || (by_descriptor.mode & 0170000) != 0100000) return 1;
                if (!is("file", 0) || !is("hard", 0) || !is("symbolic", 0) || is("other", 0)) return 2;

                // (AT_SYMLINK_NOFOLLOW: what lstat of a C library asks)
                if (is("symbolic", 0x100) || (s.mode & 0170000) != 0120000 || s.size != 4 || !is("hard", 0x100)) return 3;

                long directory = open_at("/", 0), length = CALL(61, directory, buffer, sizeof buffer, 0, 0);
                int entries = 0;
                for (long at = 0; at < length;)
                {
                    struct entry *e = (struct entry *)(buffer + at);
                    if (CALL(79, HERE, same(e->name, "..") ? "/" : e->name, &s, 0x100, 0) || e->number != s.number) return 4;
                    entries++;
                    at += e->size;
                }

                // The descriptor is the file's whatever becomes of its names
                if (entries != 6 || CALL(276, HERE, "file", HERE, "renamed", 0) || !is("renamed", 0)) return 5;
                if (CALL(35, HERE, "renamed", 0, 0, 0) || CALL(35, HERE, "hard", 0, 0, 0) || CALL(80, fd, &s, 0, 0, 0)) return 6;
                return s.number == by_descriptor.number && s.links == 0 ? 0 : 7;
            }
            unsigned long device(void) { return by_descriptor.device; }
            unsigned long number(void) { return by_descriptor.number; }
            """, model);
        program.Host.RootDirectory = _directory;
        using var process = new OtherProcess(file);
        string[] expected = process.Ask("stat").Split(' ');
        Assert.Equal(0, program.Call<long>("check"));
        ulong device = (ulong)program.Call<long>("device");
        Assert.Equal(
            (expected[0], expected[1], expected[2]),
            ($"{((device >> 8) & 0xfff) | ((device >> 32) & ~0xffful)}", $"{(device & 0xff) | ((device >> 12) & ~0xfful)}", $"{program.Call<long>("number")}"));
    }

    [Fact]
    public void TellsTheErrorsOfTheSystemByTheNumbersOfLinux()
    {
        // (ELOOP, of which .NET has no exception of its own)
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        File.CreateSymbolicLink(Path.Combine(_directory, "round"), "round");
        using var program = LinuxProgram.BuildFreestanding(
            """
            static char stat[128];
            long status(void) { return CALL(79, HERE, "round", stat, 0, 0); }
            long make(void) { return open_at("round", 0102); }
            """, model);
        program.Host.RootDirectory = _directory;
        Assert.Equal((-40, -40), (program.Call<long>("status"), program.Call<long>("make")));
    }

    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; set; }

        public override DateTimeOffset GetUtcNow() => new(2026, 12, 23, 1, 2, 3, 500, TimeSpan.Zero);

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public void ReadsTheClocksItsHostGivesAndWaits()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            long now(int clock) { long t[2]; long error = CALL(113, clock, t, 0, 0, 0); return error ? error : t[0] * 1000 + t[1] / 1000000; }
            long nap(long seconds, long nanoseconds) { long t[2] = { seconds, nanoseconds }; return CALL(101, t, 0, 0, 0, 0); }
            long until(long seconds) { long t[2] = { seconds, 0 }; return CALL(115, 1, 1, t, 0, 0); }
            long dice(void) { long value = 0; return CALL(278, &value, 8, 0, 0, 0) == 8 ? value : 0; }
            """, model);
        var clock = new Clock { Ticks = 5000 };
        var slept = new List<TimeSpan>();
        program.Host.TimeProvider = clock;
        program.Host.Sleep = slept.Add;
        program.Host.Random = static buffer => buffer.Fill(0x2A);

        Assert.Equal(clock.GetUtcNow().ToUnixTimeMilliseconds(), program.Call<long>("now", 0));
        Assert.Equal(0, program.Call<long>("now", 1));
        clock.Ticks += 1250;
        Assert.Equal(1250, program.Call<long>("now", 1));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("now", 99));

        Assert.Equal(0, program.Call<long>("nap", 2L, 500_000_000L));
        Assert.Equal(0, program.Call<long>("until", 3L));
        Assert.Equal(0, program.Call<long>("until", 1L));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("nap", 0L, 1_000_000_000L));
        Assert.Equal([TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(1.75)], slept);
        Assert.Equal(0x2A2A2A2A2A2A2A2A, program.Call<long>("dice"));
    }

    [Fact]
    public void ReadsForHowLongProcessorsWorkedForIt()
    {
        const long Millisecond = 1_000_000;
        using var program = LinuxProgram.BuildFreestanding(
            """
            long now(int clock) { long t[2]; long error = CALL(113, clock, t, 0, 0, 0); return error ? error : t[0] * 1000000000 + t[1]; }
            long step(int clock) { long t[2]; long error = CALL(114, clock, t, 0, 0, 0); return error || t[0] ? -1 : t[1]; }
            int thread(void) { return CALL(178, 0, 0, 0, 0, 0); }
            long work(long nanoseconds) { long begin = now(3), end; while ((end = now(3)) - begin < nanoseconds); return end; }
            """, model);

        // CLOCK_PROCESS_CPUTIME_ID: the process's, whose other threads work too while this one asks. (The system may
        // count the time of those late, by a tick of its clock each)
        long before = Environment.CpuUsage.TotalTime.Ticks * 100;
        long told = program.Call<long>("now", 2);
        long after = Environment.CpuUsage.TotalTime.Ticks * 100;
        Assert.InRange(told, before - 100 * Millisecond, after + 100 * Millisecond);

        // CLOCK_THREAD_CPUTIME_ID, which does not go on while the thread sleeps
        long asleep = 0, awake = 0;
        var thread = new Thread(() =>
        {
            awake = program.Call<long>("work", 40 * Millisecond);
            Thread.Sleep(500);
            asleep = program.Call<long>("now", 3) - awake;
        });
        thread.Start();
        thread.Join();
        Assert.InRange(awake, 40 * Millisecond, long.MaxValue);
        Assert.InRange(asleep, 0, 250 * Millisecond);

        Assert.InRange(program.Call<long>("step", 2), 1, 16 * Millisecond);
        Assert.Equal(program.Call<long>("step", 2), program.Call<long>("step", 3));

        // The numbers that clock_getcpuclockid(0) and pthread_getcpuclockid make for the same two, and one for a process
        // and a thread that are not there
        Assert.InRange(program.Call<long>("now", (~0 << 3) | 2), told, long.MaxValue);
        Assert.InRange(program.Call<long>("now", (~program.Call<int>("thread") << 3) | 6), 0, program.Call<long>("now", 3));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("now", (~12345678 << 3) | 2));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("now", (~12345678 << 3) | 6));

        // With a clock of the host's own there is no other time than that clock's
        var clock = new Clock { Ticks = 5000 };
        program.Host.TimeProvider = clock;
        clock.Ticks += 1250;
        Assert.Equal((1250 * Millisecond, 1250 * Millisecond, Millisecond), (program.Call<long>("now", 2), program.Call<long>("now", 3), program.Call<long>("step", 2)));
    }

    [Fact]
    public void SaysWhatTheProcessHasUsed()
    {
        const long Millisecond = 1000, Children = -1, Process = 0, Thread = 1;
        using var program = LinuxProgram.BuildFreestanding(
            """
            static long used[18];
            static long ticks[4];
            long use(long of) { for (int i = 0; i < 18; i++) used[i] = -1; return CALL(165, of, used, 0, 0, 0); }
            long get(int field) { return used[field]; }
            long time_of(void) { return (used[0] + used[2]) * 1000000 + used[1] + used[3]; }
            long wrong(long of) { return CALL(165, of, 1L << 62, 0, 0, 0); }
            long times(void) { return CALL(153, ticks, 0, 0, 0, 0); }
            long times_without(void) { return CALL(153, 0, 0, 0, 0, 0); }
            long tick(int field) { return ticks[field]; }
            long now(int clock) { long t[2]; long error = CALL(113, clock, t, 0, 0, 0); return error ? error : t[0] * 1000000000 + t[1]; }
            void work(long nanoseconds) { long begin = now(3); while (now(3) - begin < nanoseconds); }
            """, model);

        // (the system may count the time of other threads late, by a tick of its clock each)
        long before = Environment.CpuUsage.TotalTime.Ticks / 10;
        Assert.Equal(0, program.Call<long>("use", Process));
        long told = program.Call<long>("time_of");
        Assert.InRange(told, before - 100 * Millisecond, Environment.CpuUsage.TotalTime.Ticks / 10 + 100 * Millisecond);
        Assert.All((int[])[1, 3], field => Assert.InRange(program.Call<long>("get", field), 0, 999_999));

        // The most memory that it had, in KiB, and how often a page was not there
        Assert.InRange(program.Call<long>("get", 4), Environment.WorkingSet / 1024 / 2, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024);
        Assert.InRange(program.Call<long>("get", 8), 1, long.MaxValue);
        Assert.All(Enumerable.Range(0, 18), field => Assert.InRange(program.Call<long>("get", field), 0, long.MaxValue));

        long ofThread = 0;
        var thread = new Thread(() =>
        {
            program.Call<object?>("work", 100 * 1_000_000L);
            ofThread = program.Call<long>("use", Thread) == 0 ? program.Call<long>("time_of") : -1;
        });
        thread.Start();
        thread.Join();
        Assert.Equal(0, program.Call<long>("use", Process));
        Assert.InRange(ofThread, 80 * Millisecond, program.Call<long>("time_of") + 20 * Millisecond);

        Assert.Equal(0, program.Call<long>("use", Children));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("use", 5L));
        if (model == AddressModel.Isolated)
        {
            Assert.Equal(-(long)LinuxErrno.Fault, program.Call<long>("wrong", Process));
        }

        // The same in hundredths of a second, and what a clock says that goes on by itself
        long begin = program.Call<long>("times");
        Assert.InRange(program.Call<long>("tick", 0) + program.Call<long>("tick", 1), told / 10_000 - 2, long.MaxValue);
        Assert.All((int[])[2, 3], field => Assert.InRange(program.Call<long>("tick", field), 0, long.MaxValue));
        System.Threading.Thread.Sleep(50);
        Assert.InRange(program.Call<long>("times_without") - begin, 4, 1000);

        // With a clock of the host's own there is no other time than that clock's, and nothing else that differs from
        // one run to the next
        var clock = new Clock { Ticks = 5000 };
        program.Host.TimeProvider = clock;
        clock.Ticks += 1250;
        Assert.Equal((0, 125), (program.Call<long>("use", Process), program.Call<long>("times")));
        Assert.Equal([1, 250_000, .. new long[16]], Enumerable.Range(0, 18).Select(field => program.Call<long>("get", field)));
        Assert.Equal((125, 0), (program.Call<long>("tick", 0), program.Call<long>("tick", 1)));
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(1_900_000)]
    public void SleepsForNoLessThanTheTime(long nanoseconds)
    {
        // (many times over, since a first call takes long as it is, with all that is compiled for it)
        const int Times = 200;
        using var program = LinuxProgram.BuildFreestanding(
            """
            long nap(int times, long nanoseconds)
            {
                long t[2] = { 0, nanoseconds }, error = 0;
                while (times--) error |= CALL(101, t, 0, 0, 0, 0);
                return error;
            }
            """, model);
        long begin = Stopwatch.GetTimestamp();
        Assert.Equal(0, program.Call<long>("nap", Times, nanoseconds));
        Assert.True(Stopwatch.GetElapsedTime(begin) >= TimeSpan.FromMicroseconds(Times * nanoseconds / 1000));
    }

    [Fact]
    public void AnswersForAProcessOfOneThread()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            static int word = 1;
            long wake(void) { return CALL(98, &word, 0x81, 1, 0, 0); }
            long wait_for(int value) { return CALL(98, &word, 0x80, value, 0, 0); }
            long wait_a_time(void) { long t[2] = { 1, 0 }; return CALL(98, &word, 0x80, 1, t, 0); }
            long same_process(void) { return CALL(172, 0, 0, 0, 0, 0) == CALL(178, 0, 0, 0, 0, 0); }
            long is_terminal(void) { long size; return CALL(29, 1, 0x5413, &size, 0, 0); }
            long machine(void) { char name[390]; CALL(160, name, 0, 0, 0, 0); return name[0] == 'L' && name[260] == 'a' && name[266] == '4'; }
            long limit(void) { long l[2] = { 0, 0 }; return CALL(261, 0, 7, 0, l, 0) ? 0 : l[0]; }
            long unknown(void) { return CALL(41, 0, 0, 0, 0, 0); }
            """, model);
        var slept = new List<TimeSpan>();
        program.Host.Sleep = slept.Add;

        Assert.Equal(0, program.Call<long>("wake"));
        Assert.Equal(-(long)LinuxErrno.Again, program.Call<long>("wait_for", 2));
        Assert.Equal(-(long)LinuxErrno.TimedOut, program.Call<long>("wait_a_time"));
        if (model == AddressModel.Isolated)
        {
            // There is nobody else: it is a sleep, or would be a wait without an end
            Assert.Equal([TimeSpan.FromSeconds(1)], slept);
            var error = Assert.Throws<InvalidOperationException>(() => program.Call<long>("wait_for", 1));
            Assert.Contains("wait forever", error.Message);
            Assert.Equal(1, program.Call<long>("same_process"));
        }

        Assert.Equal(-(long)LinuxErrno.NotTerminal, program.Call<long>("is_terminal"));
        Assert.Equal(1, program.Call<long>("machine"));
        Assert.Equal(-1, program.Call<long>("limit"));

        // A system call that is not here is told once
        Assert.Equal(-(long)LinuxErrno.NotImplemented, program.Call<long>("unknown"));
        Assert.Equal(-(long)LinuxErrno.NotImplemented, program.Call<long>("unknown"));
        Assert.Contains("41", Assert.Single(program.Logged));
    }

    [Fact]
    public void ASignalToItselfEndsTheProgramUnlessItIsIgnored()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            static void handler(int signal) { }
            static void other(int signal) { }

            // A function's address is its number in the program's table, and that of the first is SIG_IGN's: not the handler's
            void (*volatile first)(int) = other;
            static long set(int signal, void (*what)(int), void **before)
            {
                struct { void (*handler)(int); unsigned long flags, mask, unused; } action = { what, 0, 0, 0 }, old;
                long error = CALL(134, signal, &action, &old, 8, 0);
                *before = (void *)old.handler;
                return error;
            }
            static long self(int signal) { return CALL(131, 1, CALL(178, 0, 0, 0, 0, 0), signal, 0, 0); }
            long mask(void)
            {
                long block = 6, old = -1;
                if (CALL(135, 0, &block, &old, 8, 0) || old != 0) return 1;
                block = 2;
                return CALL(135, 1, &block, &old, 8, 0) || old != 6 || CALL(135, 0, 0, &old, 8, 0) || old != 4;
            }
            void _start_c(long *p)
            {
                void *before;
                if (self(0) || self(17) || set(6, (void (*)(int))1, &before) || before || self(6)) CALL(94, 1, 0, 0, 0, 0);

                // (the C library calls handlers, and this program has none)
                if (set(6, handler, &before) != -38 || self(6)) CALL(94, 2, 0, 0, 0, 0);
                if (set(6, 0, &before) || before != (void *)1 || set(9, handler, &before) != -22) CALL(94, 3, 0, 0, 0, 0);
                if (CALL(129, 55, 6, 0, 0, 0) != -3) CALL(94, 4, 0, 0, 0, 0);
                self(6);
                CALL(94, 5, 0, 0, 0, 0);
            }
            """, model);

        Assert.Equal(0, program.Call<long>("mask"));
        Assert.Equal(128 + 6, program.Run());
    }

    [Fact]
    public void ReadsItsStandardInput()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            void _start_c(long *p)
            {
                char text[64];
                for (long n; (n = read_from(0, text, sizeof text)) > 0;)
                {
                    for (long i = 0; i < n; i++) if (text[i] >= 'a' && text[i] <= 'z') text[i] -= 32;
                    CALL(64, 1, text, n, 0, 0);
                }
                CALL(94, 0, 0, 0, 0, 0);
            }
            """, model);
        program.Host.StandardInput = new MemoryStream(Encoding.UTF8.GetBytes("shout this\n"));

        Assert.Equal(0, program.Run());
        Assert.Equal("SHOUT THIS\n", program.Output);
    }

    [Fact]
    public void AProgramOutsideOfAHostIsAnError()
    {
        using var program = LinuxProgram.BuildFreestanding("long who(void) { return CALL(172, 0, 0, 0, 0, 0); }", model);

        Assert.Throws<InvalidOperationException>(() => program.Program.Call<long>("who"));
    }
}

/// <summary>The same with programs that have a memory of their own, and what they are given of it.</summary>
public sealed class IsolatedHostTests() : HostTests(AddressModel.Isolated)
{
    [Fact]
    public void GivesAndTakesBackPagesOfMemory()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            static int all(const char *p, long n, char value) { while (n--) if (*p++ != value) return 0; return 1; }
            static void fill(char *p, long n) { while (n--) *p++ = 'x'; }

            long pages(void)
            {
                char *a = map(1), *b = map(3 * 4096), *c = map(8192), *d = map(4096);
                if ((long)a <= 0 || (long)a % 4096 || b != a + 4096 || c != b + 3 * 4096 || d != c + 8192) return 1;
                if (!all(a, 4096, 0) || !all(d, 4096, 0)) return 2;
                fill(a, 7 * 4096);

                // What is given back is given out again, zeroed, and what lies together is one
                if (unmap(b, 3 * 4096) || unmap(c, 8192)) return 3;
                char *e = map(5 * 4096);
                if (e != b || !all(e, 5 * 4096, 0)) return 4;
                if (!all(a, 4096, 'x') || !all(d, 4096, 'x')) return 5;

                // The middle of a run, twice, which is no error; then the first run that is long enough
                if (unmap(e + 4096, 4096) || unmap(e + 4096, 4096) || unmap(e + 3 * 4096, 8192)) return 6;
                if (map(8192) != e + 3 * 4096 || map(4096) != e + 4096) return 7;

                // The last pages
                fill(d, 4096);
                if (unmap(d, 4096)) return 8;
                char *f = map(16 * 4096);
                if (f != d || !all(f, 16 * 4096, 0)) return 9;
                return 0;
            }

            long large(void)
            {
                char *p = map(100 << 20);
                if ((long)p < 0) return (long)p;
                p[0] = p[(100 << 20) - 1] = 1;
                return map(1L << 40) == (char *)-12L ? 0 : 1;
            }

            long dropped(void)
            {
                char *p = map(8192);
                fill(p, 8192);
                if (CALL(233, p, 4096, 4, 0, 0)) return 1;
                return all(p, 4096, 0) && all(p + 4096, 4096, 'x') ? 0 : 2;
            }

            long of_a_file(void) { return CALL(222, 0, 4096, 3, 2, 0); }
            long at_a_place(void) { return CALL(222, 4096, 4096, 3, 0x32, -1); }
            long of_nothing(void) { return (long)map(0); }
            long uneven(void) { return unmap((char *)1, 4096); }

            long the_break(void)
            {
                long start = CALL(214, 0, 0, 0, 0, 0);
                if (start <= 0 || CALL(214, start + 5000, 0, 0, 0, 0) != start + 5000) return 1;
                char *p = (char *)start;
                if (!all(p, 5000, 0)) return 2;
                fill(p, 5000);
                if (CALL(214, start + 10, 0, 0, 0, 0) != start + 10 || CALL(214, start + 5000, 0, 0, 0, 0) != start + 5000) return 3;
                if (!all(p, 10, 'x') || !all(p + 10, 4990, 0)) return 4;

                // It goes no further than its room, and not before its start: it stays where it is
                if (CALL(214, start + (1L << 30), 0, 0, 0, 0) != start + 5000 || CALL(214, start - 1, 0, 0, 0, 0) != start + 5000) return 5;
                return 0;
            }
            """);

        Assert.Equal(0, program.Call<long>("pages"));
        Assert.Equal(0, program.Call<long>("large"));
        Assert.Equal(0, program.Call<long>("dropped"));
        Assert.Equal(-(long)LinuxErrno.NoDevice, program.Call<long>("of_a_file"));
        Assert.Equal(-(long)LinuxErrno.NotSupported, program.Call<long>("at_a_place"));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("of_nothing"));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("uneven"));
        Assert.Equal(0, program.Call<long>("the_break"));
    }
}

/// <summary>The same with programs whose pointers are addresses of the host, and the pages they are given.</summary>
public sealed class HostAddressHostTests() : HostTests(AddressModel.Host)
{
    [Fact]
    public void GivesAndTakesBackPagesOfTheOperatingSystem()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            static int all(const char *p, long n, char value) { while (n--) if (*p++ != value) return 0; return 1; }
            static void fill(char *p, long n) { while (n--) *p++ = 'x'; }
            static long drop(char *p, long length) { return CALL(233, p, length, 4, 0, 0); }

            long pages(void)
            {
                char *a = map(1), *b = map(6 * 4096);
                if ((long)a <= 0 || (long)a % 4096 || (long)b <= 0 || (long)b % 4096 || a == b) return 1;
                if (!all(a, 4096, 0) || !all(b, 6 * 4096, 0)) return 2;
                fill(a, 4096);
                fill(b, 6 * 4096);

                // A part that is given back leaves the rest as it is: the middle, twice, which is no error, and the ends
                if (unmap(b + 2 * 4096, 4096) || unmap(b + 2 * 4096, 4096) || unmap(b, 4096) || unmap(b + 5 * 4096, 4096)) return 3;
                if (!all(b + 4096, 4096, 'x') || !all(b + 3 * 4096, 2 * 4096, 'x')) return 4;

                // What is left of it, which is not in one piece, and then all of the other
                if (unmap(b, 6 * 4096) || unmap(a, 4096) || !all(map(8192), 8192, 0)) return 5;
                return 0;
            }

            // Pages that the host did not give are none that it takes back
            static char own[3 * 4096];
            long not_its_own(void)
            {
                char *page = (char *)(((long)own + 4095) & -4096);
                fill(page, 4096);
                return unmap(page, 4096) || !all(page, 4096, 'x');
            }

            long dropped(void)
            {
                char *p = map(3 * 4096);
                fill(p, 3 * 4096);
                if (drop(p, 4096) || !all(p, 4096, 0) || !all(p + 4096, 8192, 'x')) return 1;

                // (what is mapped of the range is dropped also where not all of it is)
                if (unmap(p + 4096, 4096) || drop(p, 3 * 4096) != -12 || !all(p + 8192, 4096, 0)) return 2;
                return drop(p + 1, 4096) == -22 ? 0 : 3;
            }

            long too_large(void) { return map(1L << 56) == (char *)-12L && map(0x7fffffffffffffff) == (char *)-12L ? 0 : 1; }
            long of_a_file(void) { return CALL(222, 0, 4096, 3, 2, 0); }
            long at_a_place(void) { return CALL(222, 4096, 4096, 3, 0x32, -1); }
            long of_nothing(void) { return (long)map(0); }
            long uneven(void) { return unmap((char *)1, 4096); }
            long the_break(void) { return CALL(214, 0, 0, 0, 0, 0) | CALL(214, 1 << 20, 0, 0, 0, 0); }
            """, AddressModel.Host);

        Assert.Equal(0, program.Call<long>("pages"));
        Assert.Equal(0, program.Call<long>("not_its_own"));
        Assert.Equal(0, program.Call<long>("dropped"));
        Assert.Equal(0, program.Call<long>("too_large"));
        Assert.Equal(-(long)LinuxErrno.NoDevice, program.Call<long>("of_a_file"));
        Assert.Equal(-(long)LinuxErrno.NotSupported, program.Call<long>("at_a_place"));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("of_nothing"));
        Assert.Equal(-(long)LinuxErrno.Invalid, program.Call<long>("uneven"));
        Assert.Equal(0, program.Call<long>("the_break"));
    }

    [Fact]
    public async Task OpensAFileThatAnotherProcessMakesAtTheSameTime()
    {
        // (O_CREAT without O_EXCL: two processes that make a database's log are both to have it)
        using var program = LinuxProgram.BuildFreestanding(
            """
            long create(const char *path)
            {
                long fd = open_at(path, 0102);
                return fd < 0 ? fd : close_it(fd);
            }
            """, AddressModel.Host);
        string directory = Directory.CreateTempSubdirectory("rilica-create-").FullName;
        try
        {
            const int Files = 300;
            using var turn = new Barrier(2);
            var failures = new System.Collections.Concurrent.ConcurrentQueue<long>();
            void Create()
            {
                using var host = new LinuxSyscallHost { RootDirectory = directory };
                using var scope = host.Enter();
                for (int i = 0; i < Files; i++)
                {
                    byte[] path = Encoding.UTF8.GetBytes($"file{i}\0");
                    turn.SignalAndWait();
                    unsafe
                    {
                        fixed (byte* text = path)
                        {
                            if (program.Program.Call<long>("create", (nint)text) is < 0 and var error)
                            {
                                failures.Enqueue(error);
                            }
                        }
                    }
                }
            }

            var second = OwnThread.Run(Create);
            Create();
            await second.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.Empty(failures);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TakesABufferOfItsCaller()
    {
        using var program = LinuxProgram.BuildFreestanding(
            """
            long read_into(const char *path, char *buffer, long length)
            {
                long fd = open_at(path, 0);
                if (fd < 0) return fd;
                long got = read_from(fd, buffer, length);
                close_it(fd);
                return got;
            }
            """, AddressModel.Host);
        string directory = Directory.CreateTempSubdirectory("rilica-caller-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "ä.txt"), "content");
            program.Host.RootDirectory = directory;
            byte[] buffer = new byte[10];
            unsafe
            {
                fixed (byte* path = "/ä.txt\0"u8, into = buffer)
                {
                    Assert.Equal(7, program.Call<long>("read_into", (nint)path, (nint)into, 10L));
                }
            }

            Assert.Equal("content\0\0\0"u8, buffer);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ThreadsWaitForEachOther()
    {
        // (each number of the count is said by one of two threads, which wait for the other's)
        using var program = LinuxProgram.BuildFreestanding(
            """
            static int turn;
            long play(int mine, int last)
            {
                for (int now; (now = __atomic_load_n(&turn, __ATOMIC_ACQUIRE)) < last;)
                {
                    if (now % 2 != mine) { CALL(98, &turn, 0x80, now, 0, 0); continue; }
                    __atomic_store_n(&turn, now + 1, __ATOMIC_RELEASE);
                    CALL(98, &turn, 0x81, 1, 0, 0);
                }
                return turn;
            }
            long nobody(void) { long t[2] = { 0, 1500000 }; return CALL(98, &turn, 0x80, turn, t, 0); }
            long number(void) { return CALL(178, 0, 0, 0, 0, 0); }
            """, AddressModel.Host);

        long[] results = new long[2], numbers = new long[2];
        var threads = Enumerable.Range(0, 2).Select(i => new Thread(() =>
        {
            numbers[i] = program.Call<long>("number");
            results[i] = program.Call<long>("play", i, 20_000);
        })
        { IsBackground = true }).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Assert.All(threads, static thread => Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "A wake was lost."));

        Assert.Equal([20_000, 20_000], results);
        Assert.NotEqual(numbers[0], numbers[1]);
        Assert.Equal(-(long)LinuxErrno.TimedOut, program.Call<long>("nobody"));
    }

    [Fact]
    public void OneHostTakesCallsOfSeveralThreads()
    {
        // A program without a C library and without state of its own: nothing but the host is shared
        using var program = LinuxProgram.BuildFreestanding(
            """
            long turns(long count)
            {
                for (long i = 0; i < count; i++)
                {
                    char *p = map(3 * 4096);
                    if ((long)p <= 0 || p[0] || p[3 * 4096 - 1]) return 1;
                    p[0] = p[4096] = p[3 * 4096 - 1] = 1;
                    if (unmap(p + 4096, 4096) || p[0] != 1 || p[3 * 4096 - 1] != 1 || unmap(p, 3 * 4096)) return 2;
                }
                return 0;
            }
            """, AddressModel.Host);
        var turns = program.Program.Assembly.GetType(program.Program.Assembly.GetName().Name + ".F0")!.GetMethods().Single(static m => m.Name == "turns").CreateDelegate<Func<long, long>>();

        long[] results = new long[4];
        Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = results.Length }, i =>
        {
            using var scope = program.Host.Enter();
            results[i] = turns(2000);
        });

        Assert.Equal([0, 0, 0, 0], results);
    }
}
