using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.Linker;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Sockets, pipes, counters and what waits for them (<c>poll</c>, <c>select</c>, <c>epoll</c>), as C programs with musl
/// use them. The programs look for themselves whether all is as Linux has it, which a test asks Linux as well.
/// </summary>
public abstract class DescriptorTests(AddressModel model) : IDisposable
{
    /// <summary>What makes the descriptors, where it is not what the host has for the system.</summary>
    private protected virtual HostDescriptors? Descriptors => null;

    private bool IsEmulated => Descriptors is not null || !OperatingSystem.IsLinux();

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-descriptors-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public static TheoryData<string> Names => [.. DescriptorPrograms.Sources.Keys];

    private LinuxProgram Build(string source)
    {
        Assert.SkipUnless(HasDescriptors, "The host knows no sockets here.");
        var program = LinuxProgram.BuildWithLibc(source, model);
        program.Host.RootDirectory = _directory;
        program.Host.HasNetwork = true;
        program.Host.SystemDescriptors = Descriptors ?? program.Host.SystemDescriptors;
        return program;
    }

    private protected bool HasDescriptors => OperatingSystem.IsLinux() || (Descriptors is null && SystemSockets.OfThisSystem is not null);

    [Theory]
    [MemberData(nameof(Names))]
    public void AreAsLinuxHasThem(string name)
    {
        using var program = Build(DescriptorPrograms.SourceOf(name, IsEmulated));
        Assert.SkipUnless(name != DescriptorPrograms.FileWatcher || program.Host.SystemDescriptors.HasFileWatchers, "Only Linux tells what is done with files.");
        Directory.CreateDirectory(Path.Combine(_directory, "etc"));
        File.WriteAllText(Path.Combine(_directory, "etc", "hosts"), "127.0.0.1 localhost\n");
        int code = program.Run();

        Assert.Equal("", program.Output + program.Error);
        Assert.Equal(0, code);
        Assert.Empty(program.Logged);
        Assert.DoesNotContain(program.Warnings, static warning => warning.Contains(" calls "));
    }

    [Fact]
    public async Task ServesAProgramOfDotNet()
    {
        using var program = Build(
            """
            #include <arpa/inet.h>
            #include <stdio.h>
            #include <sys/epoll.h>
            #include <sys/socket.h>
            #include <unistd.h>
            int main(void)
            {
                /* What each sends goes back to it, until two have come and gone */
                struct sockaddr_in at = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
                socklen_t length = sizeof at;
                struct epoll_event event = { .events = EPOLLIN }, got[8];
                static char buffer[4096];
                int s = socket(AF_INET, SOCK_STREAM, 0), e = epoll_create1(0), left = 2;
                event.data.fd = s;
                if (bind(s, (struct sockaddr *)&at, sizeof at) || listen(s, 8) || getsockname(s, (struct sockaddr *)&at, &length) || epoll_ctl(e, EPOLL_CTL_ADD, s, &event)) return 1;
                printf("%d\n", ntohs(at.sin_port));
                fflush(stdout);
                while (left)
                {
                    int n = epoll_wait(e, got, 8, 20000);
                    if (n <= 0) return 2;
                    for (int i = 0; i < n; i++)
                    {
                        int fd = got[i].data.fd;
                        if (fd == s)
                        {
                            event.data.fd = accept4(s, NULL, NULL, SOCK_NONBLOCK);
                            if (event.data.fd < 0 || epoll_ctl(e, EPOLL_CTL_ADD, event.data.fd, &event)) return 3;
                            continue;
                        }

                        ssize_t count = read(fd, buffer, sizeof buffer);
                        if (count > 0 && write(fd, buffer, count) != count) return 4;
                        if (count == 0) close(fd), left--;
                    }
                }
                return 0;
            }
            """);
        using var port = new PortStream();
        program.Host.StandardOutput = port;
        var run = OwnThread.Run(program.Run);
        var talk = OwnThread.Run(Talk);

        // A program that ends early, whatever it ends with, leaves the clients waiting for its port or for an answer: they get
        // none before its sockets are closed, which is at the end of this test
        if (await Task.WhenAny(run, talk) == run)
        {
            Assert.Equal(0, await run);
        }

        await talk.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(0, await run);

        void Talk()
        {
            using TcpClient one = new(), two = new();
            var address = new IPEndPoint(IPAddress.Loopback, port.Port.GetAwaiter().GetResult());
            one.Connect(address);
            two.Connect(address);
            byte[] sent = new byte[3000], back = new byte[3000];
            Random.Shared.NextBytes(sent);
            for (int i = 0; i < 20; i++)
            {
                var stream = (i % 2 == 0 ? one : two).GetStream();
                stream.Write(sent);
                stream.ReadExactly(back);
                Assert.Equal(sent, back);
            }
        }
    }

    /// <summary>With <c>SO_LINGER</c> and a time, for which the close may wait.</summary>
    [Fact]
    public async Task AreClosedWithSomethingToSendYet()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var program = Build(
            $$"""
            #include <arpa/inet.h>
            #include <stdio.h>
            #include <sys/socket.h>
            #include <unistd.h>
            int main(void)
            {
                static char block[65536];
                struct sockaddr_in at = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK), .sin_port = htons({{((IPEndPoint)listener.LocalEndpoint).Port}}) };
                struct linger linger = { 1, 20 };
                int s = socket(AF_INET, SOCK_STREAM, 0), count, sent = 0;
                if (connect(s, (struct sockaddr *)&at, sizeof at) || setsockopt(s, SOL_SOCKET, SO_LINGER, &linger, sizeof linger)) return 1;
                while ((count = send(s, block, sizeof block, MSG_DONTWAIT)) > 0) sent += count;
                printf("%d\n", sent);
                fflush(stdout);
                return close(s) ? 2 : 0;
            }
            """);
        using var sent = new PortStream();
        program.Host.StandardOutput = sent;
        var run = OwnThread.Run(program.Run);
        var read = OwnThread.Run(() =>
        {
            using var client = listener.AcceptTcpClient();
            int count = 0, all = sent.Port.GetAwaiter().GetResult();
            byte[] buffer = new byte[65536];

            // (the program closes it meanwhile, or waits in that)
            Thread.Sleep(500);
            for (var stream = client.GetStream(); stream.Read(buffer) is > 0 and var length;)
            {
                count += length;
            }

            return (count, all);
        });

        // (the program keeps the socket open otherwise as long as its host is there)
        var (count, all) = await read.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Equal(all, count);
        Assert.Equal(0, await run);
    }

    /// <summary>Takes the line in which a program says a number: the port it listens at.</summary>
    private sealed class PortStream : MemoryStream
    {
        private readonly TaskCompletionSource<int> _port = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StringBuilder _line = new();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _line.Append(Encoding.UTF8.GetString(buffer));
            if (buffer.EndsWith("\n"u8))
            {
                _port.SetResult(int.Parse(_line.ToString()));
            }
        }

        public Task<int> Port => _port.Task;

        protected override void Dispose(bool disposing)
        {
            _port.TrySetCanceled();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void HaveTheNetworkOnlyWhereTheProgramIsGivenIt()
    {
        using var program = Build(
            """
            #define _GNU_SOURCE
            #include <arpa/inet.h>
            #include <errno.h>
            #include <net/if.h>
            #include <sys/ioctl.h>
            #include <sys/socket.h>
            #include <sys/un.h>
            #include <unistd.h>
            int main(void)
            {
                /* An end of its own, and a path, which is one of its files */
                int pair[2], u = socket(AF_UNIX, SOCK_STREAM, 0);
                struct sockaddr_un at = { AF_UNIX, "/socket" }, hidden = { AF_UNIX, "\0name" };
                if (socketpair(AF_UNIX, SOCK_DGRAM, 0, pair) || bind(u, (struct sockaddr *)&at, sizeof at) || listen(u, 1)) return 1;

                /* And no more */
                if (socket(AF_INET, SOCK_STREAM, 0) != -1 || errno != EACCES || socket(AF_INET6, SOCK_DGRAM, 0) != -1 || errno != EACCES) return 2;
                if (bind(socket(AF_UNIX, SOCK_STREAM, 0), (struct sockaddr *)&hidden, sizeof hidden) != -1 || errno != EACCES) return 3;

                /* Nor a name that Linux chooses: for one that is bound to none, and for one that is to say who sends */
                int s = socket(AF_UNIX, SOCK_STREAM, 0), on = 1;
                if (bind(s, (struct sockaddr *)&at, sizeof(sa_family_t)) != -1 || errno != EACCES) return 4;
                if (setsockopt(s, SOL_SOCKET, SO_PASSCRED, &on, sizeof on) != -1 || errno != EACCES) return 5;

                /* Nor what the interfaces of the network are */
                int requests[] = { SIOCGIFNAME, SIOCGIFFLAGS, SIOCGIFADDR, SIOCGIFBRDADDR, SIOCGIFNETMASK, SIOCGIFMTU, SIOCGIFHWADDR, SIOCGIFINDEX };
                for (int i = 0; i < sizeof requests / sizeof *requests; i++)
                {
                    struct ifreq interface = { .ifr_name = "lo" };
                    if (ioctl(pair[0], requests[i], &interface) != -1 || errno != EACCES) return 10 + i;
                }
                return 0;
            }
            """);
        program.Host.HasNetwork = false;

        Assert.Equal(0, program.Run());
        Assert.Contains("HasNetwork", Assert.Single(program.Logged));
    }

    [Fact]
    public void AreAskedForNoOptionThatTheHostDoesNotKnow()
    {
        // What such a one points at may have pointers in it, which would be the system's to follow
        using var program = Build(
            """
            #include <errno.h>
            #include <netinet/in.h>
            #include <netinet/tcp.h>
            #include <sys/socket.h>
            int main(void)
            {
                static char value[256];
                static const int options[][2] =
                {
                    { SOL_SOCKET, SO_ATTACH_FILTER }, { SOL_SOCKET, SO_ATTACH_BPF }, { SOL_SOCKET, SO_ATTACH_REUSEPORT_CBPF }, { SOL_SOCKET, SO_PEERNAME },
                    { SOL_SOCKET, 200 }, { IPPROTO_IP, 64 }, { IPPROTO_IPV6, 64 }, { IPPROTO_TCP, TCP_ZEROCOPY_RECEIVE }, { SOL_PACKET, 5 }, { SOL_XDP, 4 }, { -1, 1 },
                };
                int s = socket(AF_INET, SOCK_STREAM, 0);
                for (int i = 0; i < sizeof options / sizeof *options; i++)
                {
                    socklen_t length = sizeof value;
                    if (setsockopt(s, options[i][0], options[i][1], value, 16) != -1 || errno != ENOPROTOOPT) return 1 + i;
                    if (getsockopt(s, options[i][0], options[i][1], value, &length) != -1 || errno != ENOPROTOOPT) return 101 + i;
                }
                return 0;
            }
            """);
        Assert.Equal(0, program.Run());
    }

    [Fact]
    public void RefuseAPathThatNoAddressHasRoomFor()
    {
        using var program = Build(
            """
            #include <errno.h>
            #include <string.h>
            #include <sys/socket.h>
            #include <sys/un.h>
            int main(void)
            {
                /* (that of the root comes before it) */
                struct sockaddr_un at = { AF_UNIX, "/" };
                memset(at.sun_path + 1, 'n', 105);
                int s = socket(AF_UNIX, SOCK_STREAM, 0);
                return bind(s, (struct sockaddr *)&at, sizeof at) != -1 || errno != ENAMETOOLONG;
            }
            """);
        Assert.Equal(0, program.Run());
    }

    [Fact]
    public async Task HaveTheirPathsUnderTheProgramsRoot()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no messages at a path, and no other name for a path that is too long.");

        // (longer than an address has room for, as the path of the root is then with it)
        string root = Directory.CreateDirectory(Path.Combine(_directory, new string('d', 90), "root")).FullName;
        string outside = Path.Combine(_directory, "outside");
        using var program = Build(
            """
            #include <errno.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/socket.h>
            #include <sys/un.h>
            #include <unistd.h>
            int main(int count, char **arguments)
            {
                struct sockaddr_un at = { AF_UNIX, "/sub/socket" }, name, out = { AF_UNIX, "../outside" };
                socklen_t length = sizeof name;
                char buffer[8];
                if (mkdir("/sub", 0755)) return 1;
                int s = socket(AF_UNIX, SOCK_DGRAM, 0), c = socket(AF_UNIX, SOCK_DGRAM, 0);
                if (bind(s, (struct sockaddr *)&at, sizeof at) || connect(c, (struct sockaddr *)&at, sizeof at) || send(c, "x", 1, 0) != 1) return 2;
                if (recv(s, buffer, 8, 0) != 1 || access("/sub/socket", F_OK)) return 3;
                if (connect(c, (struct sockaddr *)&out, sizeof out) != -1 || errno != EACCES) return 4;

                /* Who is not under the root has no name */
                puts("ready");
                fflush(stdout);
                if (recvfrom(s, buffer, 8, 0, (struct sockaddr *)&name, &length) != 7 || length != sizeof(sa_family_t)) return 5;
                return 0;
            }
            """.Insert(0, "#include <sys/stat.h>\n"));
        program.Host.RootDirectory = root;
        using var ready = new SignalStream();
        program.Host.StandardOutput = ready;
        var run = OwnThread.Run(program.Run);
        if (await Task.WhenAny(ready.Written, run) == ready.Written)
        {
            // (by a shorter path to the same place)
            string link = Path.Combine(_directory, "link");
            Directory.CreateSymbolicLink(link, root);
            using var other = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            other.Bind(new UnixDomainSocketEndPoint(outside));
            other.SendTo("message"u8, new UnixDomainSocketEndPoint(Path.Combine(link, "sub", "socket")));
        }

        Assert.Equal(0, await run);
    }

    private sealed class SignalStream : MemoryStream
    {
        private readonly TaskCompletionSource _written = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Written => _written.Task;

        public override void Write(ReadOnlySpan<byte> buffer) => _written.TrySetResult();
    }

    [Fact]
    public void GiveNoDescriptorsToOtherProcesses()
    {
        using var program = Build(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <string.h>
            #include <sys/socket.h>
            #include <unistd.h>
            int main(void)
            {
                int pair[2];
                union { struct cmsghdr header; char room[CMSG_SPACE(sizeof(int))]; } beside = { 0 };
                struct iovec part = { "x", 1 };
                struct msghdr message = { .msg_iov = &part, .msg_iovlen = 1, .msg_control = &beside, .msg_controllen = sizeof beside };
                if (socketpair(AF_UNIX, SOCK_STREAM, 0, pair)) return 1;
                beside.header = (struct cmsghdr){ .cmsg_len = CMSG_LEN(sizeof(int)), .cmsg_level = SOL_SOCKET, .cmsg_type = SCM_RIGHTS };
                memcpy(CMSG_DATA(&beside.header), &pair[0], sizeof(int));
                if (sendmsg(pair[0], &message, 0) != -1 || errno != ENOTSUP) return 2;

                /* Anything else beside a message is as it is */
                message.msg_controllen = 0;
                return sendmsg(pair[0], &message, 0) != 1;
            }
            """);
        Assert.Equal(0, program.Run());
    }

    [Fact]
    public void WaitForTheStandardInputOfTheProcessOnly()
    {
        // A stream that the program was given for one has nothing that the system could wait for, as a file has not
        using var program = Build(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <poll.h>
            #include <sys/epoll.h>
            #include <unistd.h>
            int main(void)
            {
                struct pollfd p = { 0, POLLIN, 0 };
                struct epoll_event event = { .events = EPOLLIN };
                char c;
                if (poll(&p, 1, -1) != 1 || p.revents != POLLIN || read(0, &c, 1) != 1 || c != 'i') return 1;
                if (fcntl(0, F_SETFL, O_NONBLOCK) || fcntl(0, F_GETFL) != O_NONBLOCK || read(0, &c, 1) != 1 || read(0, &c, 1) != 0) return 2;
                return epoll_ctl(epoll_create1(0), EPOLL_CTL_ADD, 0, &event) != -1 || errno != EPERM;
            }
            """);
        program.Host.StandardInput = new MemoryStream("in"u8.ToArray(), writable: false);

        Assert.Equal(0, program.Run());
    }

    [Fact]
    public void TheStandardInputOfTheProcessCanBeReadWithoutWaiting()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <fcntl.h>
            #include <sys/ioctl.h>
            int main(void)
            {
                int on = 1, off = 0;
                if (fcntl(0, F_SETFL, O_NONBLOCK) || !(fcntl(0, F_GETFL) & O_NONBLOCK) || ioctl(0, FIONBIO, &off)) return 1;
                if ((fcntl(0, F_GETFL) & O_NONBLOCK) || ioctl(0, FIONBIO, &on) || !(fcntl(0, F_GETFL) & O_NONBLOCK)) return 2;
                return fcntl(0, F_SETFL, 0) || (fcntl(0, F_GETFL) & O_NONBLOCK) ? 3 : 0;
            }
            """, model);
        using var host = LinuxProgram.MakeHost(program.Program);

        Assert.Equal(0, host.Run(block => program.Program.Call("_start_c", program.Pointer(block))));
    }
}

public sealed class IsolatedDescriptorTests() : DescriptorTests(AddressModel.Isolated)
{
    [Theory]
    [MemberData(nameof(Names))]
    public void LinuxHasThemSo(string name)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The programs say what Linux does.");
        string directory = Directory.CreateTempSubdirectory("rilica-native-").FullName;
        try
        {
            Assert.Equal((0, ""), DescriptorPrograms.RunNatively(name, directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public class HostAddressDescriptorTests() : DescriptorTests(AddressModel.Host)
{
    /// <summary>A library that several threads call: one that waits has none of the others wait.</summary>
    [Fact]
    public async Task KeepNoOtherThreadWaiting()
    {
        Assert.SkipUnless(HasDescriptors, "The host knows no sockets here.");
        using var library = LinuxProgram.BuildLibrary(
            """
            #include <poll.h>
            #include <sys/epoll.h>
            #include <sys/eventfd.h>
            #include <sys/socket.h>
            #include <unistd.h>
            static int e, n, pair[2];
            int start(void)
            {
                struct epoll_event event = { .events = EPOLLIN };
                e = epoll_create1(0), n = eventfd(0, 0);
                return epoll_ctl(e, EPOLL_CTL_ADD, n, &event) || socketpair(AF_UNIX, SOCK_STREAM, 0, pair);
            }
            int wait_for_event(void) { struct epoll_event got; return epoll_wait(e, &got, 1, 20000); }
            int wait_by_poll(void) { struct pollfd p = { n, POLLIN, 0 }; return poll(&p, 1, 20000); }
            int wait_for_byte(void) { char c = 0; return read(pair[0], &c, 1) == 1 ? c : -1; }
            int wake(void) { return eventfd_write(n, 1); }
            int send_byte(int c) { char b = c; return write(pair[1], &b, 1) != 1; }
            """, AddressModel.Host, "start", "wait_for_event", "wait_by_poll", "wait_for_byte", "wake", "send_byte");
        library.Host.SystemDescriptors = Descriptors ?? library.Host.SystemDescriptors;
        library.Initialize();
        Assert.Equal(0, library.Call<int>("start"));
        string[] waits = ["wait_for_event", "wait_by_poll", "wait_for_byte"];
        var waiting = waits.Select(name => OwnThread.Run(() => library.Call<int>(name))).ToArray();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(waiting, static task => task.IsCompleted);

        Assert.Equal(0, library.Call<int>("send_byte", 42));
        Assert.Equal(42, await waiting[2]);
        Assert.Equal(0, library.Call<int>("wake"));
        Assert.Equal(1, await waiting[0]);
        Assert.Equal(1, await waiting[1]);
    }
}

/// <summary>The descriptors that the host makes itself where the system is not Linux, with Linux's sockets.</summary>
public sealed class EmulatedDescriptorTests() : DescriptorTests(AddressModel.Isolated)
{
    private protected override HostDescriptors Descriptors => new EmulatedDescriptors(new LinuxSockets());

    [Fact]
    public void LeaveNothingOpenThatAWaitNeeded()
    {
        Assert.SkipUnless(HasDescriptors, "The sockets are those of Linux.");
        var sockets = new ObservedSockets();
        using (var program = LinuxProgram.BuildWithLibc(
            """
            #include <poll.h>
            #include <sys/socket.h>
            /* (long enough that a busy machine, too, gets to the wait before the time is over) */
            int main(void) { struct pollfd p = { socket(AF_UNIX, SOCK_DGRAM, 0), POLLIN, 0 }; return poll(&p, 1, 200); }
            """, AddressModel.Isolated))
        {
            program.Host.SystemDescriptors = new EmulatedDescriptors(sockets);
            Assert.Equal(0, program.Run());
            Assert.Equal(2, sockets.WakeUps.Count);
        }

        Assert.All(sockets.WakeUps, static socket => Assert.True(socket.IsClosed));
    }

    private sealed class ObservedSockets : LinuxSockets
    {
        public List<SafeHandle> WakeUps { get; } = [];

        public override long OpenWakeUp(out SafeHandle waits, out SafeHandle wakes)
        {
            long result = base.OpenWakeUp(out waits, out wakes);
            WakeUps.AddRange(waits, wakes);
            return result;
        }
    }
}

/// <summary>The same with sockets that are waited for as macOS does it.</summary>
public sealed class MacOSLikeDescriptorTests : HostAddressDescriptorTests
{
    private protected override HostDescriptors Descriptors => new EmulatedDescriptors(new MacOSLikeSockets());
}

/// <summary>The same with sockets that are waited for as Windows does it.</summary>
public sealed class WindowsLikeDescriptorTests() : DescriptorTests(AddressModel.Isolated)
{
    private protected override HostDescriptors Descriptors => new EmulatedDescriptors(new WindowsLikeSockets());

    [Fact]
    public void LookAtTheStandardInputWhereNothingTellsOfIt()
    {
        Assert.SkipUnless(HasDescriptors, "The sockets are those of Linux.");
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <netinet/in.h>
            #include <poll.h>
            #include <sys/epoll.h>
            #include <sys/select.h>
            #include <sys/socket.h>
            #include <sys/uio.h>
            #include <unistd.h>
            static char c;
            static int has(int milliseconds)
            {
                struct pollfd p = { 0, POLLIN, 0 };
                return poll(&p, 1, milliseconds) == 1 && p.revents == POLLIN;
            }
            static int next(void) { return read(0, &c, 1) == 1 ? c : 0; }
            static void ask(void) { write(1, "?", 1); }
            static int beside(int socket, int other)
            {
                /* A wait for it and a socket */
                struct pollfd both[2] = { { socket, POLLIN, 0 }, { 0, POLLIN, 0 } };
                if (poll(both, 2, 20)) return 1;
                ask();
                if (poll(both, 2, 10000) != 1 || both[0].revents || both[1].revents != POLLIN || next() != 'a' || next() != 'b') return 1;
                if (write(other, "x", 1) != 1) return 1;
                return poll(both, 2, -1) != 1 || both[0].revents != POLLIN || both[1].revents;
            }
            int main(void)
            {
                struct timeval none = { 0, 0 };
                struct epoll_event event = { .events = EPOLLIN | EPOLLET, .data.fd = 7 }, got[2];
                struct sockaddr_in at = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
                socklen_t length = sizeof at;
                char many[8];
                struct iovec three[3] = { { many, 0 }, { many, 2 }, { many + 2, 6 } };
                int pair[2], one, other, e = epoll_create1(0);
                fd_set set;
                FD_ZERO(&set);
                FD_SET(0, &set);
                if (has(0) || has(30) || select(1, &set, 0, 0, &none)) return 1;
                if (fcntl(0, F_SETFL, O_NONBLOCK) || read(0, &c, 1) != -1 || errno != EAGAIN || read(0, &c, 0) || fcntl(0, F_SETFL, 0)) return 2;

                /* One wait for it alone, and one beside a socket: of the host's, and of the system's, which is asked for it */
                ask();
                if (!has(-1) || next() != 'a' || !has(0) || next() != 'b' || has(0)) return 3;
                if (socketpair(AF_UNIX, SOCK_STREAM, 0, pair) || beside(pair[0], pair[1])) return 4;
                one = socket(AF_INET, SOCK_DGRAM, 0), other = socket(AF_INET, SOCK_DGRAM, 0);
                if (bind(one, (struct sockaddr *)&at, sizeof at) || getsockname(one, (struct sockaddr *)&at, &length)) return 5;
                if (connect(other, (struct sockaddr *)&at, sizeof at) || beside(one, other)) return 6;

                /* Of what comes one is told once */
                if (epoll_ctl(e, EPOLL_CTL_ADD, 0, &event) || epoll_wait(e, got, 2, 20)) return 7;
                ask();
                if (epoll_wait(e, got, 2, -1) != 1 || got[0].events != EPOLLIN || got[0].data.fd != 7 || epoll_wait(e, got, 2, 20)) return 8;
                if (next() != 'a' || next() != 'b' || epoll_wait(e, got, 2, 20)) return 9;

                /* And of what comes before the next wait */
                ask();
                if (epoll_wait(e, got, 2, -1) != 1 || next() != 'a' || next() != 'b') return 10;
                ask();
                while (!has(-1)) { }
                if (epoll_wait(e, got, 2, 10000) != 1 || got[0].events != EPOLLIN || next() != 'a' || next() != 'b') return 11;

                /* What there is is given at once, whether the program would wait or not, and no more is waited for */
                ask();
                if (readv(0, three, 3) != 2 || many[0] != 'a' || many[1] != 'b') return 12;
                ask();
                if (!has(-1) || fcntl(0, F_SETFL, O_NONBLOCK) || readv(0, three, 3) != 2) return 13;
                if (readv(0, three, 3) != -1 || errno != EAGAIN || fcntl(0, F_SETFL, 0)) return 14;

                /* The end is something else, and select takes it for something to read */
                write(1, ".", 1);
                struct pollfd p = { 0, POLLIN, 0 };
                if (poll(&p, 1, -1) != 1 || p.revents != POLLHUP) return 15;
                FD_SET(0, &set);
                return select(1, &set, 0, 0, &none) != 1 || read(0, &c, 1) != 0;
            }
            """, AddressModel.Isolated);
        var input = new LateInput();
        program.Host.HasNetwork = true;
        program.Host.SystemDescriptors = Descriptors;
        program.Host.SetProcessInput(new WatchedInputStream(input, () => input.State), isTerminal: false);
        program.Host.StandardOutput = new Asked(what => _ = Task.Delay(30, TestContext.Current.CancellationToken).ContinueWith(
            _ => input.Give(what == '?' ? "ab"u8.ToArray() : []), TaskScheduler.Default));

        Assert.Equal(0, program.Run());
    }

    [Fact]
    public async Task DoNotWaitForAnotherThreadThatReadsTheStandardInput()
    {
        Assert.SkipUnless(HasDescriptors, "The sockets are those of Linux.");
        using var library = LinuxProgram.BuildLibrary(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <poll.h>
            #include <unistd.h>
            int start(void) { return 0; }
            int read_byte(void) { char c = 0; return read(0, &c, 1) == 1 ? c : -errno; }
            int has_byte(void) { struct pollfd p = { 0, POLLIN, 0 }; return poll(&p, 1, 0); }
            int do_not_wait(void) { return fcntl(0, F_SETFL, O_NONBLOCK); }
            """, AddressModel.Host, "start", "read_byte", "has_byte", "do_not_wait");
        var input = new LateInput();
        library.Host.SystemDescriptors = Descriptors;
        library.Host.SetProcessInput(new WatchedInputStream(input, () => input.State), isTerminal: false);
        library.Initialize();

        var waiting = OwnThread.Run(() => library.Call<int>("read_byte"));
        await input.IsRead.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, library.Call<int>("do_not_wait"));
        Assert.Equal(0, library.Call<int>("has_byte"));
        Assert.Equal(-(int)LinuxErrno.Again, library.Call<int>("read_byte"));

        input.Give("a"u8.ToArray());
        Assert.Equal('a', await waiting);
    }

    /// <summary>An input that has nothing until it is given something: a read waits, and nothing for it is the end.</summary>
    private sealed class LateInput : MemoryStream
    {
        private readonly BlockingCollection<byte[]> _given = [];
        private ReadOnlyMemory<byte> _left;

        private volatile bool _isOver;

        public InputState State => !_left.IsEmpty || _given.Count > (_isOver ? 1 : 0) ? InputState.Something
            : _isOver ? InputState.End : InputState.Nothing;

        /// <summary>Told of each read that begins.</summary>
        public SemaphoreSlim IsRead { get; } = new(0);

        public void Give(byte[] bytes)
        {
            _given.Add(bytes);
            _isOver = bytes.Length == 0;
        }

        public override int Read(Span<byte> buffer)
        {
            IsRead.Release();
            _left = _left.IsEmpty ? _given.Take() : _left;
            int count = Math.Min(buffer.Length, _left.Length);
            _left.Span[..count].CopyTo(buffer);
            _left = _left[count..];
            return count;
        }
    }

    /// <summary>An output each byte of which asks for something.</summary>
    private sealed class Asked(Action<char> ask) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            foreach (byte what in buffer)
            {
                ask((char)what);
            }
        }
    }
}
