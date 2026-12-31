using System.Net;
using System.Net.Sockets;
using System.Text;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The files that programs for Linux open as a matter of course, by which they and the C library learn what the operating system knows: the host has
/// them where the system has none.
/// </summary>
public sealed class SuppliedFileTests
{
    private const string Heading =
        """
        #define _GNU_SOURCE
        #include <dirent.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <grp.h>
        #include <netdb.h>
        #include <pwd.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <time.h>
        #include <unistd.h>

        static void list(const char *path)
        {
            DIR *directory = opendir(path);
            printf("%s:", path);
            for (struct dirent *entry; directory && (entry = readdir(directory));)
            {
                if (entry->d_name[0] != '.') printf(" %s", entry->d_name);
            }
            puts(directory ? "" : strerror(errno));
            if (directory) closedir(directory);
        }
        static void lead(const char *path)
        {
            char to[1000] = "";
            if (readlink(path, to, sizeof to - 1) < 0) strcpy(to, strerror(errno));
            puts(to);
        }
        static int answer(int result) { return result < 0 ? -errno : 0; }

        """;

    private static LinuxProgram Build(string source, AddressModel model = AddressModel.Host)
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "Linux has all of these files itself.");
        var program = LinuxProgram.BuildWithLibc(Heading + source, model);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        return program;
    }

    private static string Run(LinuxProgram program)
    {
        int code = program.Run();
        Assert.Equal((0, ""), (code, program.Error));
        return program.Output.ReplaceLineEndings("\n");
    }

    /// <summary>The path of a program's for one of the system's.</summary>
    private static string PathOf(string path) => OperatingSystem.IsWindows() ? "/" + path.Replace('\\', '/') : path;

    // ---- The time zone ----

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void TheLocalTimeIsThatOfTheSystem(AddressModel model)
    {
        using var program = Build(
            """
            int main(void)
            {
                for (time_t time = 1700000000; time < 1740000000; time += 30 * 86400)
                {
                    char text[100];
                    strftime(text, sizeof text, "%Y-%m-%d %H:%M:%S ", localtime(&time));
                    fputs(text, stdout);
                }
                return 0;
            }
            """,
            model);
        var times = Enumerable.Range(0, 100).Select(static i => 1700000000L + (i * 30L * 86400)).TakeWhile(static time => time < 1740000000);
        Assert.Equal(string.Concat(times.Select(static time => $"{DateTimeOffset.FromUnixTimeSeconds(time).ToLocalTime():yyyy-MM-dd HH:mm:ss} ")), Run(program));
    }

    /// <summary>Programs learn the zone's name from where the link leads.</summary>
    [Fact]
    public void TheZoneOfTheLocalTimeHasAName()
    {
        using var program = Build("int main(void) { lead(\"/etc/localtime\"); printf(\"%d\\n\", access(\"/etc/localtime\", R_OK)); return 0; }");
        string[] lines = Run(program).Split('\n');
        Assert.Contains("/zoneinfo/", lines[0], StringComparison.Ordinal);
        Assert.Equal("0", lines[1]);
        if (!TimeZoneInfo.Local.HasIanaId && TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out string? name))
        {
            Assert.EndsWith("/" + name, lines[0], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ZonesAreFoundByTheirNames()
    {
        using var program = Build(
            """
            int main(void)
            {
                const char *zones[] = { "Asia/Tokyo", ":America/New_York", "Europe/London", "Asia/Kolkata", "America/Sao_Paulo", "UTC", "Asia/Nowhere", "Asia" };
                for (int i = 0; i < 8; i++)
                {
                    setenv("TZ", zones[i], 1);
                    for (time_t time = 1767225600; time < 1790000000; time += 180 * 86400)
                    {
                        char text[100];
                        strftime(text, sizeof text, "%m-%d %H:%M %Z ", localtime(&time));
                        fputs(text, stdout);
                    }
                    puts("");
                }
                return 0;
            }
            """);
        Assert.SkipWhen(OperatingSystem.IsWindows() && !WindowsTimeZones.Names.Contains("Asia/Tokyo"), "This Windows does not know the names.");
        Assert.Equal(
            """
            01-01 09:00 JST 06-30 09:00 JST 
            12-31 19:00 EST 06-29 20:00 EDT 
            01-01 00:00 GMT 06-30 01:00 BST 
            01-01 05:30 IST 06-30 05:30 IST 
            12-31 21:00 -03 06-29 21:00 -03 
            01-01 00:00 UTC 06-30 00:00 UTC 
            01-01 00:00 UTC 06-30 00:00 UTC 
            01-01 00:00 UTC 06-30 00:00 UTC 

            """.ReplaceLineEndings("\n"),
            Run(program));
    }

    // ---- The user ----

    [Fact]
    public void TheUserAndTheGroupHaveNames()
    {
        using var program = Build(
            """
            int main(void)
            {
                struct passwd *user = getpwuid(getuid());
                struct stat own, named;
                printf("%s %d\n", user ? user->pw_name : "nobody", user && !stat(getenv("HOME"), &own) && !stat(user->pw_dir, &named) && own.st_ino == named.st_ino);
                char name[1000];
                strcpy(name, user->pw_name);
                user = getpwnam(name);
                printf("%d %d %s\n", user && user->pw_uid == getuid(), user && user->pw_gid == getgid(), getpwnam("root") ? getpwnam("root")->pw_name : "none");
                printf("%d %d\n", getgrgid(getgid()) != NULL, getpwnam("nobody at all") != NULL);
                return 0;
            }
            """);
        program.Host.TakeSurroundings();
        Assert.Equal($"{Environment.UserName} 1\n1 1 root\n1 0\n", Run(program));
    }

    [Fact]
    public void TheUserIsAmongTheVariables()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Other systems have the variables themselves.");
        var variables = ProgramOptions.VariablesOfProcess();
        string? Find(string name) => Environment.GetEnvironmentVariable(name);
        Assert.Equal(
            (Find("HOME") ?? Find("USERPROFILE"), Find("USER") ?? Find("USERNAME"), Find("LOGNAME") ?? Find("USERNAME")),
            (variables.GetValueOrDefault("HOME"), variables.GetValueOrDefault("USER"), variables.GetValueOrDefault("LOGNAME")));
    }

    // ---- The network ----

    [Fact]
    public void ServicesHaveNumbers()
    {
        using var program = Build(
            """
            int main(void)
            {
                struct servent *service = getservbyname("https", "tcp");
                struct addrinfo hints = { .ai_socktype = SOCK_STREAM, .ai_flags = AI_NUMERICHOST }, *found;
                printf("%d %d %s", service ? ntohs(service->s_port) : -1, getaddrinfo("127.0.0.1", "http", &hints, &found), getservbyport(htons(25), "tcp")->s_name);
                return 0;
            }
            """);
        Assert.Equal("443 0 smtp", Run(program));
    }

    /// <summary>Programs that ask the servers themselves find these, and the C library goes on to ask the system.</summary>
    [Fact]
    public void ServersOfNamesAreForThoseWhoAskThemselves()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "macOS has a file of its own.");
        using var program = Build(
            """
            int main(void)
            {
                char line[1000], address[100];
                FILE *file = fopen("/etc/resolv.conf", "r");
                int servers = 0, others = 0;
                while (file && fgets(line, sizeof line, file)) sscanf(line, "nameserver %99s", address) == 1 ? servers++ : others++;
                struct addrinfo hints = { .ai_socktype = SOCK_STREAM }, *found;
                printf("%d %d %d", !file || (servers > 0 && servers <= 3), others <= 1, getaddrinfo("a.machine.example", "80", &hints, &found));
                return 0;
            }
            """);
        program.Host.HasNetwork = true;
        program.Host.SystemNames = new OneMachine();
        Assert.Equal("1 1 0", Run(program));
    }

    private sealed class OneMachine : SystemNames
    {
        public override IPAddress[] FindAddresses(string name, AddressFamily family) =>
            name == "a.machine.example" ? [IPAddress.Parse("192.0.2.1")] : throw new SocketException((int)SocketError.HostNotFound);
    }

    // ---- The program ----

    [Fact]
    public void TheProgramFindsItself()
    {
        using var program = Build(
            """
            int main(void)
            {
                char path[100], own[1000] = "", other[1000] = "";
                sprintf(path, "/proc/%d/exe", getpid());
                readlink("/proc/self/exe", own, sizeof own - 1);
                readlink(path, other, sizeof other - 1);
                struct stat link, file, target;
                printf("%s\n%d %d %d ", own, strcmp(own, other), lstat("/proc/self/exe", &link) || !S_ISLNK(link.st_mode), stat("/proc/self/exe", &file) || stat(own, &target) || file.st_ino != target.st_ino);
                FILE *opened = fopen("/proc/self/exe", "rb");
                printf("%d %s\n", opened ? getc(opened) == EOF : -1, strcmp(realpath("/proc/self/exe", NULL), realpath(own, NULL)) ? "another" : "the same");
                return 0;
            }
            """);
        program.Host.TakeSurroundings();
        Assert.Equal($"{PathOf(Environment.ProcessPath!)}\n0 0 0 0 the same\n", Run(program));
    }

    // ---- What is where ----

    [Fact]
    public void NobodyChangesThem()
    {
        using var program = Build(
            """
            int main(void)
            {
                struct stat s;
                printf("%d %d ", answer(stat("/proc", &s)), S_ISDIR(s.st_mode));
                printf("%d ", answer(open("/proc/self/new", O_WRONLY | O_CREAT, 0644)));
                printf("%d ", answer(open("/proc/self/nothing", O_RDONLY)));
                printf("%d ", answer(mkdir("/proc/new", 0755)));
                printf("%d ", answer(unlink("/proc/self/exe")));
                printf("%d ", answer(rmdir("/proc/self")));
                printf("%d ", answer(rmdir("/proc")));
                printf("%d ", answer(rename("/proc/self/exe", "/tmp/exe")));
                printf("%d ", answer(rename("/proc/self/exe", "/proc/self/other")));
                printf("%d ", answer(link("/proc/self/exe", "/tmp/exe")));
                printf("%d ", answer(symlink("x", "/proc/self/link")));
                printf("%d ", answer(chmod("/proc/self", 0700)));
                printf("%d ", answer(open("/proc/self/exe/x", O_RDONLY)));
                printf("%d ", answer(access("/proc/self", W_OK)));
                printf("%d", answer(open("/proc/self/exe", O_RDONLY | O_NOFOLLOW)));
                return 0;
            }
            """);
        Assert.Equal("0 1 -30 -2 -30 -30 -30 -16 -18 -30 -18 -30 -30 -20 -30 -40", Run(program));
    }

    [Fact]
    public void DirectoriesAreGoneThrough()
    {
        using var program = Build(
            """
            int main(void)
            {
                char path[1000];
                struct stat one, other;
                list("/proc");
                printf("%d %s ", answer(chdir("/proc/self")), getcwd(path, sizeof path));
                printf("%d ", answer(lstat("exe", &one)) || answer(lstat("/proc/self/../self/./exe", &other)) || one.st_ino != other.st_ino);
                int directory = open("..", O_RDONLY | O_DIRECTORY);
                printf("%d ", answer(fstatat(directory, "self/exe", &other, AT_SYMLINK_NOFOLLOW)) || one.st_ino != other.st_ino);
                printf("%d %s", answer(chdir("../../tmp")), getcwd(path, sizeof path));
                return 0;
            }
            """);
        Assert.Equal($"/proc: {Environment.ProcessId} self\n0 /proc/self 0 0 0 /tmp", Run(program));
    }

    [Fact]
    public void WindowsHasTheUsualDirectories()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Other systems have directories of their own.");
        using var program = Build(
            """
            int main(void)
            {
                list("/");
                list("/etc");
                list("/usr");
                list("/usr/share");
                list("/var");
                char path[] = "/var/tmp/rilica-XXXXXX";
                printf("%d ", answer(close(mkstemp(path))));
                printf("%d ", answer(access(path + 4, F_OK)));
                printf("%d ", answer(unlink(path)));
                printf("%d", answer(access(path + 4, F_OK)));
                return 0;
            }
            """);
        string[] lines = Run(program).Split('\n');
        Assert.Equal(["UNC", "dev", "etc", "home", "proc", "tmp", "usr", "var"], lines[0].Split(' ').Where(static name => !name.EndsWith(':')));
        Assert.Matches("^/etc: group hosts localtime passwd protocols (resolv.conf )?services$", lines[1]);
        Assert.Equal(["/usr: share", "/usr/share: zoneinfo", "/var: tmp", "0 0 0 -2"], lines[2..]);
    }

    /// <summary>What an application mounts is there beside them, and in place of a directory of theirs it is alone.</summary>
    [Fact]
    public async Task MountsAreInTheirPlace()
    {
        const string Source =
            """
            int main(void)
            {
                char text[100] = "";
                FILE *file = fopen("/proc/own", "r");
                if (file) fgets(text, sizeof text, file);
                printf("%s %d ", text, access("/data/file", R_OK));
                fflush(stdout);
                printf("%d %d ", access("/proc/self/exe", R_OK), access("/etc/localtime", R_OK));

                // (which the host has itself)
                sprintf(text, "/proc/%d/auxv", getpid());
                printf("%d", open(text, O_RDONLY) >= 0);
                return 0;
            }
            """;
        Assert.SkipWhen(OperatingSystem.IsLinux(), "Linux has all of these files itself.");
        using var compiled = LinuxProgram.BuildHosted(Heading + Source);
        var hosted = LinuxProgram.HostedIn(compiled);
        var files = new MemoryFileSystem();
        files.WriteAllBytes("/file", "x"u8);
        files.WriteAllBytes("/own", "own"u8);
        Assert.Equal(" 0 0 0 1", await RunWith(new() { ["/data"] = files }));
        Assert.Equal("own 0 -1 0 0", await RunWith(new() { ["/data"] = files, ["/proc"] = files }));
        Assert.Equal(" -1 -1 -1 0", await RunWith(new() { ["/"] = files }));

        async Task<string> RunWith(Dictionary<string, ProgramFileSystem> mounts)
        {
            var output = new MemoryStream();
            var options = new ProgramOptions { StandardOutput = output };
            foreach (var (path, each) in mounts)
            {
                options.Mounts[path] = each;
            }

            Assert.Equal(0, await hosted.RunAsync(options, TestContext.Current.CancellationToken));
            return Encoding.UTF8.GetString(output.ToArray());
        }
    }

    /// <summary>Windows knows this name by itself, and has no line for it: who looks into the file is to find it.</summary>
    [Fact]
    public void TheMachineItselfHasAName()
    {
        using var program = Build(
            """
            int main(void)
            {
                int families[] = { AF_INET, AF_INET6 };
                for (int i = 0; i < 2; i++)
                {
                    struct addrinfo asked = { .ai_family = families[i], .ai_socktype = SOCK_STREAM }, *found;
                    char text[100] = "";
                    int error = getaddrinfo("localhost", NULL, &asked, &found);
                    if (!error) getnameinfo(found->ai_addr, found->ai_addrlen, text, sizeof text, NULL, 0, NI_NUMERICHOST);
                    printf("%d %s ", error, text);
                }
                char first[4] = "";
                FILE *file = fopen("/etc/hosts", "r");
                printf("%d", fread(first, 1, 3, file) == 3 && memcmp(first, "\xef\xbb\xbf", 3) != 0);
                return 0;
            }
            """);
        Assert.SkipUnless(OperatingSystem.IsWindows(), "macOS has this file itself.");
        Assert.Equal("0 127.0.0.1 0 ::1 1", Run(program));
    }

    /// <summary>An application mounts something at the place that it names, whatever the host supplies there: no link of the host's leads it elsewhere.</summary>
    [Fact]
    public async Task ALinkOfTheHostsMovesNoMount()
    {
        const string Source =
            """
            int main(int count, char **paths)
            {
                for (int i = 1; i < count; i++)
                {
                    char text[100] = "-";
                    FILE *file = fopen(paths[i], "r");
                    if (file) fgets(text, sizeof text, file);
                    printf("%s ", text);
                }
                return 0;
            }
            """;
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux and macOS have these directories themselves.");
        using var compiled = LinuxProgram.BuildHosted(Heading + Source);
        var hosted = LinuxProgram.HostedIn(compiled);
        string home = "/home/" + Environment.UserName;
        Assert.Equal("1 2 ", await RunWith(["/tmp", "/var/tmp"], "/tmp/file", "/var/tmp/file"));
        Assert.Equal("- 1 ", await RunWith(["/var/tmp"], "/tmp/file", "/var/tmp/file"));
        Assert.Equal("1 1 ", await RunWith(["/tmp"], "/tmp/file", "/var/tmp/file"));
        Assert.Equal("1 - ", await RunWith([home], home + "/file", PathOf(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) + "/file"));
        Assert.Equal("1 ", await RunWith([home + "/some/where"], home + "/some/where/file"));
        Assert.Equal("1 1 - ", await RunWith(["/ETC"], "/ETC/file", "/etc/file", "/etc/passwd"));
        Assert.Equal("1 2 3 ", await RunWith(["/etc/ssl", "/etc/passwd", "/usr/share/zoneinfo/UTC"], "/etc/ssl/file", "/etc/passwd/file", "/usr/share/zoneinfo/UTC/file"));

        // (each place has a file with its number)
        async Task<string> RunWith(string[] places, params string[] paths)
        {
            var output = new MemoryStream();
            var options = new ProgramOptions { StandardOutput = output, Arguments = paths };
            for (int i = 0; i < places.Length; i++)
            {
                var files = new MemoryFileSystem();
                files.WriteAllBytes("/file", Encoding.UTF8.GetBytes($"{i + 1}"));
                options.Mounts[places[i]] = files;
            }

            Assert.Equal(0, await hosted.RunAsync(options, TestContext.Current.CancellationToken));
            return Encoding.UTF8.GetString(output.ToArray());
        }
    }

    /// <summary>A program starts itself again by the link, of which the system does not know. (It is .NET's own here, or the tests'.)</summary>
    [Fact]
    public void AProgramStartsItselfByTheLink()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Linux has the link itself, and on Windows no program is started.");
        using var program = Build(
            """
            #include <spawn.h>
            #include <sys/wait.h>
            int main(void)
            {
                char *arguments[] = { "self", "--help", NULL }, *none[] = { NULL };
                posix_spawn_file_actions_t actions;
                posix_spawn_file_actions_init(&actions);
                posix_spawn_file_actions_addopen(&actions, 1, "/dev/null", O_WRONLY, 0);
                posix_spawn_file_actions_addopen(&actions, 2, "/dev/null", O_WRONLY, 0);
                pid_t number = 0;
                int status = 0, error = posix_spawn(&number, "/proc/self/exe", &actions, NULL, arguments, none);
                printf("%d %d ", error, error || waitpid(number, &status, 0) == number);
                printf("%d", posix_spawn(&number, "/proc/self/none", &actions, NULL, arguments, none) == ENOENT);
                return 0;
            }
            """);
        program.Host.StartsProcesses = true;
        Assert.Equal("0 1 1", Run(program));
    }

    /// <summary>Each of the programs in a process has a number of its own.</summary>
    [Fact]
    public async Task AProgramInsideIsFoundByItsNumber()
    {
        const string Source =
            """
            int main(void)
            {
                char path[100], text[1000] = "", own[1000] = "";
                sprintf(path, "/proc/%d/exe", getpid());
                printf("%d ", readlink(path, text, sizeof text - 1) > 0 && readlink("/proc/self/exe", own, sizeof own - 1) > 0 && !strcmp(text, own));
                sprintf(path, "/proc/%d", getpid());
                struct stat file;
                printf("%d", stat(path, &file) || !S_ISDIR(file.st_mode));
                return 0;
            }
            """;
        Assert.SkipWhen(OperatingSystem.IsLinux(), "Linux has all of these files itself.");
        using var compiled = LinuxProgram.BuildHosted(Heading + Source);
        var output = new MemoryStream();
        Assert.Equal(0, await LinuxProgram.HostedIn(compiled).RunAsync(new ProgramOptions { StandardOutput = output }, TestContext.Current.CancellationToken));
        Assert.Equal("1 0", Encoding.UTF8.GetString(output.ToArray()));
    }

    /// <summary>A program that has only the files under a directory has none of these, as on every system.</summary>
    [Fact]
    public void ADirectoryForARootHasNone()
    {
        using var directory = new TemporaryDirectory();
        using var program = Build("""int main(void) { printf("%d %d %d", access("/proc/self/exe", F_OK), access("/etc/passwd", F_OK), errno); return 0; }""");
        program.Host.RootDirectory = directory.FullName;
        Assert.Equal("-1 -1 2", Run(program));
    }
}
