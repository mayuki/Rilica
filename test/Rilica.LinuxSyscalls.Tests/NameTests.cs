using System.Net;
using System.Net.Sockets;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The names of machines (<c>getaddrinfo</c>, <c>gethostbyname</c>, <c>getnameinfo</c>): by the program's files where it has
/// some that say whom to ask, and else by the system that it runs on.
/// </summary>
public abstract class NameTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-names-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>What the programs have in common: they print what they are told.</summary>
    private const string Heading =
        """
        #define _GNU_SOURCE
        #include <arpa/inet.h>
        #include <errno.h>
        #include <netdb.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/socket.h>

        static void find(const char *name, int family, int flags)
        {
            struct addrinfo hints = { .ai_family = family, .ai_socktype = SOCK_STREAM, .ai_flags = flags }, *found;
            errno = 0;
            int error = getaddrinfo(name, "80", &hints, &found);
            printf("%s:", name);
            if (error)
            {
                printf(" error %d", error);
                if (error == EAI_SYSTEM) printf(" errno %d", errno);
                puts("");
                return;
            }

            if (flags & AI_CANONNAME) printf(" (%s)", found->ai_canonname);
            for (struct addrinfo *one = found; one; one = one->ai_next)
            {
                char text[64], port[8];
                getnameinfo(one->ai_addr, one->ai_addrlen, text, sizeof text, port, sizeof port, NI_NUMERICHOST | NI_NUMERICSCOPE | NI_NUMERICSERV);
                printf(" %s%s", text, strcmp(port, "80") ? " with another port" : "");
            }
            puts("");
            freeaddrinfo(found);
        }

        static void name(int family, const char *address, int scope, int flags)
        {
            union { struct sockaddr any; struct sockaddr_in four; struct sockaddr_in6 six; } at = { 0 };
            char found[256] = "";
            at.any.sa_family = family;
            if (family == AF_INET6) at.six.sin6_scope_id = scope;
            inet_pton(family, address, family == AF_INET6 ? (void *)&at.six.sin6_addr : &at.four.sin_addr);
            int error = getnameinfo(&at.any, family == AF_INET6 ? sizeof at.six : sizeof at.four, found, sizeof found, NULL, 0, flags);
            if (error) printf("%s: error %d\n", address, error);
            else printf("%s: %s\n", address, found);
        }

        """;

    private LinuxProgram Build(string source, out ListedNames names)
    {
        Assert.SkipWhen(SystemSockets.OfThisSystem is null && !OperatingSystem.IsLinux(), "The host knows no sockets here.");
        var program = LinuxProgram.BuildWithLibc(Heading + source, model);
        program.Host.RootDirectory = _directory;
        program.Host.HasNetwork = true;
        program.Host.SystemNames = names = new ListedNames();
        return program;
    }

    private void WriteFile(string name, string text)
    {
        Directory.CreateDirectory(Path.Combine(_directory, "etc"));
        File.WriteAllText(Path.Combine(_directory, "etc", name), text);
    }

    private static string[] Run(LinuxProgram program)
    {
        Assert.Equal(0, program.Run());
        Assert.Equal("", program.Error);
        return program.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public void AreTheSystemsWhereTheProgramHasNoFilesOfItsOwn()
    {
        using var program = Build(
            """
            int main(void)
            {
                find("both.example", AF_UNSPEC, 0);
                find("both.example", AF_INET, 0);
                find("both.example", AF_INET6, 0);
                find("near.example", AF_INET6, 0);
                find("alias.example", AF_UNSPEC, AI_CANONNAME);
                find("both.example", AF_UNSPEC, AI_CANONNAME);
                return 0;
            }
            """, out var names);

        // (in the system's order: musl would sort them by what it can reach)
        Assert.Equal(
            [
                "both.example: 2001:db8::7 192.0.2.7 2001:db8::8",
                "both.example: 192.0.2.7",
                "both.example: 2001:db8::7 2001:db8::8",
                "near.example: fe80::1%7",
                "alias.example: (machine.example) 192.0.2.9",
                "both.example: (both.example) 2001:db8::7 192.0.2.7 2001:db8::8",
            ],
            Run(program));
        Assert.Equal(6, names.Asked.Count);
        Assert.Empty(program.Logged);
    }

    [Fact]
    public void AreErrorsWhereTheSystemFindsNone()
    {
        using var program = Build(
            """
            int main(void)
            {
                find("unknown.example", AF_UNSPEC, 0);
                find("near.example", AF_INET, 0);
                find("empty.example", AF_UNSPEC, 0);
                find("later.example", AF_UNSPEC, 0);
                find("broken.example", AF_UNSPEC, 0);
                find("unknown.example", AF_UNSPEC, AI_CANONNAME);
                find("odd.example", AF_UNSPEC, 0);
                return 0;
            }
            """, out _);

        const int Again = -3, Failed = -4, NoName = -2, NoData = -5;
        Assert.Equal(
            [
                $"unknown.example: error {NoName}",
                $"near.example: error {NoData}",
                $"empty.example: error {NoData}",
                $"later.example: error {Again}",
                $"broken.example: error {Failed}",
                $"unknown.example: error {NoName}",
                $"odd.example: error {NoName}",
            ],
            Run(program));
    }

    [Fact]
    public void AreOfTheKindThatWasAskedForAlsoWhereTheSystemTellsOthers()
    {
        // (.NET 10 does so with the machine's own name)
        using var program = Build(
            """
            int main(void)
            {
                find("careless.example", AF_INET, 0);
                find("careless.example", AF_INET6, 0);
                find("careless.example", AF_INET, AI_CANONNAME);
                find("careless.example", AF_UNSPEC, 0);
                return 0;
            }
            """, out _);
        Assert.Equal(
            [
                "careless.example: 192.0.2.7",
                "careless.example: 2001:db8::7 2001:db8::8",
                "careless.example: (careless.example) 192.0.2.7",
                "careless.example: 2001:db8::7 192.0.2.7 2001:db8::8",
            ],
            Run(program));
    }

    private const string FindsItself =
        """
        #include <unistd.h>
        int main(void)
        {
            char own[70];
            printf("%d ", gethostname(own, sizeof own));
            find(own, AF_UNSPEC, 0);
            find(own, AF_INET6, 0);
            return 0;
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HaveTheProgramsOwnAmongThem(bool hasNetwork)
    {
        // (as the /etc/hosts of most machines has: a server that starts looks for itself)
        using var program = Build(FindsItself, out var names);
        program.Host.HasNetwork = hasNetwork;
        WriteFile("resolv.conf", "nameserver 192.0.2.1");
        Assert.Equal(["0 rilica: 127.0.0.1", "rilica: ::1"], Run(program));
        Assert.Empty(names.Asked);
    }

    [Theory]
    [InlineData("both.example", "both.example: 2001:db8::7 192.0.2.7 2001:db8::8", "both.example: 2001:db8::7 2001:db8::8")]
    [InlineData("rilica", "rilica: error -2", "rilica: error -2")]
    public void AreTheProcessesWhereTheProgramHasItsSurroundings(string machine, params string[] found)
    {
        using var program = Build(FindsItself, out var names);
        program.Host.TakeSurroundings();
        program.Host.RootDirectory = _directory;
        names.MachineIs = machine;
        Assert.Equal(["0 " + found[0], found[1]], Run(program));
        Assert.Equal([machine, machine], names.Asked);
    }

    [Fact]
    public void AreCutWhereAProgramHasNoRoomForThem()
    {
        using var program = Build(
            """
            #include <sys/utsname.h>
            int main(void)
            {
                struct utsname system;
                int error = uname(&system);
                printf("%d %zu %s\n", error, strlen(system.nodename), system.release);
                return 0;
            }
            """, out var names);
        program.Host.TakeSurroundings();
        names.MachineIs = new string('n', 100);
        Assert.Equal(["0 64 6.6.0"], Run(program));
    }

    [Fact]
    public void AreNotAskedForWhereTheTextSaysTheAddress()
    {
        using var program = Build(
            """
            int main(void)
            {
                find("192.0.2.1", AF_UNSPEC, 0);
                find("2001:db8::1", AF_UNSPEC, 0);
                find("both.example", AF_UNSPEC, AI_NUMERICHOST);
                name(AF_INET, "192.0.2.9", 0, NI_NUMERICHOST);
                return 0;
            }
            """, out var names);

        Assert.Equal(["192.0.2.1: 192.0.2.1", "2001:db8::1: 2001:db8::1", "both.example: error -2", "192.0.2.9: 192.0.2.9"], Run(program));
        Assert.Empty(names.Asked);
    }

    [Fact]
    public void AreAddressesOfTheOtherKindWhereTheProgramTakesThose()
    {
        using var program = Build(
            """
            int main(void)
            {
                find("alias.example", AF_INET6, AI_V4MAPPED);
                find("both.example", AF_INET6, AI_V4MAPPED);
                find("both.example", AF_INET6, AI_V4MAPPED | AI_ALL);
                return 0;
            }
            """, out _);

        Assert.Equal(
            [
                "alias.example: ::ffff:192.0.2.9",
                "both.example: 2001:db8::7 2001:db8::8",
                "both.example: 2001:db8::7 ::ffff:192.0.2.7 2001:db8::8",
            ],
            Run(program));
    }

    [Fact]
    public void AreAsManyAsTheLibraryHasRoomFor()
    {
        using var program = Build(
            """
            int main(void)
            {
                struct addrinfo hints = { .ai_family = AF_INET, .ai_socktype = SOCK_STREAM }, *found;
                if (getaddrinfo("many.example", NULL, &hints, &found)) return 1;
                int count = 0, last = 0;
                for (struct addrinfo *one = found; one; one = one->ai_next, count++)
                    last = ntohl(((struct sockaddr_in *)one->ai_addr)->sin_addr.s_addr) & 0xff;
                printf("%d %d\n", count, last);
                return 0;
            }
            """, out _);

        Assert.Equal(["48 47"], Run(program));
    }

    [Fact]
    public void AreFoundByTheOlderFunctionsToo()
    {
        using var program = Build(
            """
            int main(void)
            {
                char text[64];
                struct hostent *found = gethostbyname("alias.example");
                if (!found || found->h_length != 4 || found->h_addr_list[1]) return 1;
                printf("%s %s %s\n", found->h_name, found->h_aliases[1], inet_ntop(AF_INET, found->h_addr_list[0], text, sizeof text));

                if (gethostbyname("unknown.example") || h_errno != HOST_NOT_FOUND) return 2;
                if (gethostbyname("later.example") || h_errno != TRY_AGAIN) return 3;

                unsigned char address[] = { 192, 0, 2, 9 };
                found = gethostbyaddr(address, sizeof address, AF_INET);
                if (!found) return 4;
                printf("%s\n", found->h_name);
                return 0;
            }
            """, out _);

        Assert.Equal(["machine.example alias.example 192.0.2.9", "machine.example"], Run(program));
    }

    [Fact]
    public void AreFoundForAnAddress()
    {
        using var program = Build(
            """
            int main(void)
            {
                name(AF_INET, "192.0.2.9", 0, 0);
                name(AF_INET6, "::ffff:192.0.2.9", 0, 0);
                name(AF_INET6, "fe80::1", 7, 0);
                name(AF_INET6, "fe80::1", 8, NI_NUMERICSCOPE);
                name(AF_INET, "192.0.2.10", 0, 0);
                name(AF_INET, "192.0.2.10", 0, NI_NAMEREQD);
                name(AF_INET, "192.0.2.11", 0, 0);
                return 0;
            }
            """, out _);

        // (one that is longer than any name may be is none)
        Assert.Equal(
            [
                "192.0.2.9: machine.example",
                "::ffff:192.0.2.9: machine.example",
                "fe80::1: near.example",
                "fe80::1: fe80::1%8",
                "192.0.2.10: 192.0.2.10",
                "192.0.2.10: error -2",
                "192.0.2.11: 192.0.2.11",
            ],
            Run(program));
    }

    [Fact]
    public void AreThoseOfTheProgramsOwnListFirst()
    {
        WriteFile("hosts", "10.0.0.1 both.example\n10.0.0.2 own.example\n10.0.0.9 192.0.2.9\n");
        using var program = Build(
            """
            int main(void)
            {
                find("both.example", AF_UNSPEC, 0);
                find("own.example", AF_UNSPEC, 0);
                find("alias.example", AF_UNSPEC, 0);
                name(AF_INET, "10.0.0.2", 0, 0);
                name(AF_INET, "192.0.2.9", 0, 0);
                return 0;
            }
            """, out var names);

        Assert.Equal(
            ["both.example: 10.0.0.1", "own.example: 10.0.0.2", "alias.example: 192.0.2.9", "10.0.0.2: own.example", "192.0.2.9: machine.example"],
            Run(program));
        Assert.Equal(["alias.example", "192.0.2.9"], names.Asked);
    }

    [Fact]
    public void AreAskedOfTheServersThatTheProgramsOwnFileNames()
    {
        // (nothing answers there)
        WriteFile("resolv.conf", "nameserver 127.0.0.1\noptions timeout:1 attempts:1\n");
        using var program = Build(
            """
            int main(void)
            {
                find("both.example", AF_INET, 0);
                name(AF_INET, "192.0.2.9", 0, 0);
                return 0;
            }
            """, out var names);

        string[] found = Run(program);
        Assert.StartsWith("both.example: error", found[0]);
        Assert.Equal("192.0.2.9: 192.0.2.9", found[1]);
        Assert.Empty(names.Asked);
    }

    [Fact]
    public void AreRefusedWithoutTheNetwork()
    {
        WriteFile("hosts", "10.0.0.2 own.example\n");
        using var program = Build(
            """
            int main(void)
            {
                find("both.example", AF_UNSPEC, 0);
                find("own.example", AF_UNSPEC, 0);
                name(AF_INET, "192.0.2.9", 0, 0);
                return 0;
            }
            """, out var names);
        program.Host.HasNetwork = false;

        const int System = -11, Access = (int)LinuxErrno.Access;
        Assert.Equal([$"both.example: error {System} errno {Access}", "own.example: 10.0.0.2", "192.0.2.9: 192.0.2.9"], Run(program));
        Assert.Empty(names.Asked);
        Assert.Contains("HasNetwork", Assert.Single(program.Logged));
    }

    [Fact]
    public void AreWhatAnyProgramOfTheSystemIsTold()
    {
        using var program = Build(
            """
            int main(void)
            {
                find("localhost", AF_INET, 0);
                return 0;
            }
            """, out _);
        program.Host.SystemNames = new SystemNames();

        Assert.Equal(["localhost: 127.0.0.1"], Run(program));
    }

    [Fact]
    public void AreLeftToTheLibraryOnlyWhereTheFilesOfTheSystemAreLinuxs()
    {
        using var program = Build(
            """
            int main(void)
            {
                find("both.example", AF_INET, 0);
                return 0;
            }
            """, out var names);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        bool isLeft = OperatingSystem.IsLinux() && File.Exists("/etc/resolv.conf");
        Assert.SkipWhen(isLeft, "The program asks the servers of this machine.");

        Assert.Equal(["both.example: 192.0.2.7"], Run(program));
        Assert.Equal(["both.example"], names.Asked);
    }

    /// <summary>Names that are found without a network, and what was asked for.</summary>
    private sealed class ListedNames : SystemNames
    {
        public List<string> Asked { get; } = [];

        public string MachineIs { get; set; } = "machine.example";

        public override string MachineName => MachineIs;

        public override IPAddress[] FindAddresses(string name, AddressFamily family)
        {
            Asked.Add(name);
            IPAddress[] all = name switch
            {
                "both.example" or "careless.example" => [IPAddress.Parse("2001:db8::7"), IPAddress.Parse("192.0.2.7"), IPAddress.Parse("2001:db8::8")],
                "near.example" => [IPAddress.Parse("fe80::1%7")],
                "alias.example" => [IPAddress.Parse("192.0.2.9")],
                "many.example" => [.. Enumerable.Range(0, 100).Select(static i => new IPAddress([192, 0, 2, (byte)i]))],
                "empty.example" => [],
                "later.example" => throw new SocketException((int)SocketError.TryAgain),
                "broken.example" => throw new SocketException((int)SocketError.NoRecovery),
                "odd.example" => throw new ArgumentException("This is no name."),
                _ => throw new SocketException((int)SocketError.HostNotFound),
            };
            return [.. all.Where(address => name == "careless.example" || family == AddressFamily.Unspecified || address.AddressFamily == family)];
        }

        public override IPAddress[] FindAddresses(string name, AddressFamily family, out string canonicalName)
        {
            canonicalName = name == "alias.example" ? "machine.example" : name;
            return FindAddresses(name, family);
        }

        public override string FindName(IPAddress address)
        {
            Asked.Add(address.ToString());
            return address.ToString() switch
            {
                "192.0.2.9" => "machine.example",
                "fe80::1%7" => "near.example",
                "192.0.2.11" => new string('n', 256),
                _ => throw new SocketException((int)SocketError.HostNotFound),
            };
        }
    }
}

public sealed class IsolatedNameTests() : NameTests(AddressModel.Isolated);

public sealed class HostAddressNameTests() : NameTests(AddressModel.Host)
{
    [Fact]
    public async Task DoNotKeepOtherThreadsWaiting()
    {
        using var library = LinuxProgram.BuildLibrary(
            """
            #include <netdb.h>
            #include <unistd.h>
            int look_up(void) { struct addrinfo *found; return getaddrinfo("slow.example", 0, 0, &found); }
            int look_around(void) { char at[64]; return getcwd(at, sizeof at) != 0; }
            """, AddressModel.Host, "look_up", "look_around");
        var names = new SlowNames();
        library.Host.HasNetwork = true;
        library.Host.SystemNames = names;
        library.Initialize();
        var token = TestContext.Current.CancellationToken;
        var found = Task.Factory.StartNew(() => library.Call<int>("look_up"), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await names.IsAsked.WaitAsync(token);
        try
        {
            var other = Task.Factory.StartNew(() => library.Call<int>("look_around"), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.Equal(1, await other.WaitAsync(TimeSpan.FromSeconds(30), token));
        }
        finally
        {
            names.IsToAnswer.Set();
        }

        Assert.Equal(0, await found);
    }

    private sealed class SlowNames : SystemNames
    {
        public SemaphoreSlim IsAsked { get; } = new(0);
        public ManualResetEventSlim IsToAnswer { get; } = new();

        public override IPAddress[] FindAddresses(string name, AddressFamily family)
        {
            IsAsked.Release();
            IsToAnswer.Wait();
            return [IPAddress.Loopback];
        }
    }
}
