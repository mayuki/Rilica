using System.Net;
using System.Net.Sockets;
using System.Text;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Sockets, pipes, counters and what waits for them (<c>poll</c>, <c>select</c>, <c>epoll</c>), as C programs with musl
/// use them. The programs look for themselves whether all is as Linux has it, which a test asks Linux as well.
/// </summary>
public abstract class DescriptorTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-descriptors-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public static TheoryData<string> Names => [.. DescriptorPrograms.Sources.Keys];

    private LinuxProgram Build(string source)
    {
        Assert.SkipUnless(HasDescriptors, "The host has sockets and what waits for them on Linux.");
        var program = LinuxProgram.BuildWithLibc(source, model);
        program.Host.RootDirectory = _directory;
        program.Host.HasNetwork = true;
        return program;
    }

    private static bool HasDescriptors => OperatingSystem.IsLinux();

    [Theory]
    [MemberData(nameof(Names))]
    public void AreAsLinuxHasThem(string name)
    {
        using var program = Build(DescriptorPrograms.SourceOf(name));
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
        var token = TestContext.Current.CancellationToken;
        using var port = new PortStream();
        program.Host.StandardOutput = port;
        var run = Task.Run(program.Run, token);
        var talk = Talk();
        // A program that ends early would leave the clients waiting
        await await Task.WhenAny(run, talk);
        await talk;

        Assert.Equal(0, await run);

        async Task Talk()
        {
            using TcpClient one = new(), two = new();
            var address = new IPEndPoint(IPAddress.Loopback, await port.Port.WaitAsync(token));
            await one.ConnectAsync(address, token);
            await two.ConnectAsync(address, token);
            byte[] sent = new byte[3000], back = new byte[3000];
            Random.Shared.NextBytes(sent);
            for (int i = 0; i < 20; i++)
            {
                var stream = (i % 2 == 0 ? one : two).GetStream();
                await stream.WriteAsync(sent, token);
                await stream.ReadExactlyAsync(back, token);
                Assert.Equal(sent, back);
            }
        }
    }

    /// <summary>Takes the line in which a program says the port it listens at.</summary>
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
    }

    [Fact]
    public void HaveTheNetworkOnlyWhereTheProgramIsGivenIt()
    {
        using var program = Build(
            """
            #define _GNU_SOURCE
            #include <arpa/inet.h>
            #include <errno.h>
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
                return 0;
            }
            """);
        program.Host.HasNetwork = false;

        Assert.Equal(0, program.Run());
        Assert.Contains("HasNetwork", Assert.Single(program.Logged));
    }

    [Fact]
    public async Task HaveTheirPathsUnderTheProgramsRoot()
    {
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
        var run = Task.Run(program.Run, TestContext.Current.CancellationToken);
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

public sealed class HostAddressDescriptorTests() : DescriptorTests(AddressModel.Host)
{
    /// <summary>A library that several threads call: one that waits has none of the others wait.</summary>
    [Fact]
    public async Task KeepNoOtherThreadWaiting()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The host has sockets and what waits for them on Linux.");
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
        library.Initialize();
        Assert.Equal(0, library.Call<int>("start"));
        string[] waits = ["wait_for_event", "wait_by_poll", "wait_for_byte"];
        var waiting = waits.Select(name => Task.Factory.StartNew(
            () => library.Call<int>(name), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(waiting, static task => task.IsCompleted);

        Assert.Equal(0, library.Call<int>("send_byte", 42));
        Assert.Equal(42, await waiting[2]);
        Assert.Equal(0, library.Call<int>("wake"));
        Assert.Equal(1, await waiting[0]);
        Assert.Equal(1, await waiting[1]);
    }
}
