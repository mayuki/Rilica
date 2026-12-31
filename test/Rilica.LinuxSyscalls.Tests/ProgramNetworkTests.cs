using System.IO.Pipelines;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>Programs that have a network inside of the application (<see cref="ProgramNetwork"/>).</summary>
public sealed class ProgramNetworkTests(ProgramNetworkTests.SocketsProgram sockets) : IClassFixture<ProgramNetworkTests.SocketsProgram>
{
    /// <summary>One program that does what its first argument says.</summary>
    public sealed class SocketsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = LinuxProgram.BuildHosted(
            """
            #include <arpa/inet.h>
            #include <errno.h>
            #include <fcntl.h>
            #include <netdb.h>
            #include <netinet/in.h>
            #include <netinet/tcp.h>
            #include <poll.h>
            #include <pthread.h>
            #include <signal.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/epoll.h>
            #include <sys/ioctl.h>
            #include <sys/sendfile.h>
            #include <sys/socket.h>
            #include <sys/uio.h>
            #include <unistd.h>

            #define CHECK(condition) do { if (!(condition)) { fprintf(stderr, "line %d: %s (%m)\n", __LINE__, #condition); exit(99); } } while (0)
            #define FAILS(call, error) do { errno = 0; CHECK((call) == -1 && errno == (error)); } while (0)

            static struct sockaddr_in at(const char *address, int port)
            {
                struct sockaddr_in result = { AF_INET, htons(port) };
                CHECK(inet_pton(AF_INET, address, &result.sin_addr) == 1);
                return result;
            }

            static int opened(void) { int s = socket(AF_INET, SOCK_STREAM, 0); CHECK(s >= 0); return s; }
            static int connects(int s, struct sockaddr_in to) { return connect(s, (void *)&to, sizeof to); }
            static int binds(int s, struct sockaddr_in to) { return bind(s, (void *)&to, sizeof to); }
            static struct sockaddr_in name(int s) { struct sockaddr_in a; socklen_t n = sizeof a; CHECK(getsockname(s, (void *)&a, &n) == 0 && n == sizeof a); return a; }
            static struct sockaddr_in peer(int s) { struct sockaddr_in a; socklen_t n = sizeof a; CHECK(getpeername(s, (void *)&a, &n) == 0 && n == sizeof a); return a; }
            static int same(struct sockaddr_in a, struct sockaddr_in b) { return a.sin_family == b.sin_family && a.sin_port == b.sin_port && a.sin_addr.s_addr == b.sin_addr.s_addr; }
            static int number(int s, int level, int option) { int v = -1; socklen_t n = sizeof v; CHECK(getsockopt(s, level, option, &v, &n) == 0 && n == sizeof v); return v; }
            static void set(int s, int level, int option, int value) { CHECK(setsockopt(s, level, option, &value, sizeof value) == 0); }
            static void waits(int s, int flag) { CHECK(fcntl(s, F_SETFL, flag ? 0 : O_NONBLOCK) == 0); }

            /* What poll says of everything that there is */
            static int state(int s)
            {
                struct pollfd p = { s, POLLIN | POLLOUT | POLLRDHUP };
                CHECK(poll(&p, 1, 0) >= 0);
                return p.revents;
            }

            /* Waits until a socket has that and no more: over the system's network it takes a moment */
            static int comes(int s, int expected)
            {
                for (int i = 0; i < 500 && state(s) != expected; i++) usleep(10000);
                if (state(s) != expected) fprintf(stderr, "%x in place of %x\n", state(s), expected);
                return state(s) == expected;
            }

            static int listens(struct sockaddr_in *address)
            {
                int l = opened();
                CHECK(binds(l, *address) == 0 && listen(l, 5) == 0);
                *address = name(l);
                return l;
            }

            /* Two ends of a connection over a listener */
            static void pair(int ends[2])
            {
                struct sockaddr_in a = at("127.0.0.1", 0);
                int l = listens(&a);
                ends[0] = opened();
                CHECK(connects(ends[0], a) == 0);
                ends[1] = accept(l, 0, 0);
                CHECK(ends[1] >= 0 && close(l) == 0);
            }

            static void addresses(void)
            {
                struct sockaddr_in a = at("127.0.0.1", 0), b, from;
                socklen_t n = sizeof from;
                int s = opened(), t = opened();
                CHECK(state(s) == (POLLOUT | POLLHUP));
                CHECK(name(s).sin_port == 0 && name(s).sin_family == AF_INET);
                FAILS(getpeername(s, (void *)&b, &n), ENOTCONN);
                FAILS(bind(s, (void *)&a, 8), EINVAL);
                CHECK(binds(s, a) == 0);
                a = name(s);
                CHECK(ntohs(a.sin_port) >= 1024 && a.sin_addr.s_addr == htonl(INADDR_LOOPBACK));
                FAILS(binds(s, a), EINVAL);
                FAILS(binds(t, a), EADDRINUSE);
                FAILS(binds(t, at("0.0.0.0", ntohs(a.sin_port))), EADDRINUSE);
                FAILS(accept(s, 0, 0), EINVAL);
                FAILS(connects(t, a), ECONNREFUSED);
                CHECK(number(s, SOL_SOCKET, SO_ACCEPTCONN) == 0 && listen(s, 1) == 0 && number(s, SOL_SOCKET, SO_ACCEPTCONN) == 1);
                CHECK(listen(s, 5) == 0 && state(s) == 0);

                /* the one that was refused can try again */
                CHECK(connects(t, a) == 0);
                CHECK(comes(s, POLLIN));
                FAILS(connects(t, a), EISCONN);
                FAILS(connects(s, a), EISCONN);
                n = sizeof from;
                int u = accept4(s, (void *)&from, &n, SOCK_NONBLOCK);
                CHECK(u >= 0 && n == sizeof from && same(from, name(t)) && same(from, peer(u)) && same(a, name(u)) && same(a, peer(t)));
                CHECK((fcntl(u, F_GETFL) & O_NONBLOCK) && !(fcntl(s, F_GETFL) & O_NONBLOCK) && fcntl(u, F_GETFD) == 0);
                CHECK(state(s) == 0 && state(t) == POLLOUT);
                waits(s, 0);
                FAILS(accept(s, 0, 0), EAGAIN);
                FAILS(listen(t, 1), EINVAL);
                CHECK(close(t) == 0 && close(u) == 0);

                /* a listener that is closed gives the port back, and who was not accepted finds that nobody is there */
                char c;
                t = opened();
                CHECK(connects(t, a) == 0 && close(s) == 0);
                FAILS(read(t, &c, 1), ECONNRESET);
                CHECK(close(t) == 0);
                s = opened(), t = opened();
                set(s, SOL_SOCKET, SO_REUSEADDR, 1);
                set(t, SOL_SOCKET, SO_REUSEADDR, 1);
                CHECK(binds(s, a) == 0 && binds(t, a) == 0 && listen(s, 1) == 0);
                FAILS(listen(t, 1), EADDRINUSE);

                /* any address of this machine finds one that listens at all */
                b = at("0.0.0.0", 0);
                int l = listens(&b);
                CHECK(b.sin_addr.s_addr == 0);
                u = opened();
                CHECK(connects(u, at("127.0.0.1", ntohs(b.sin_port))) == 0 && close(u) == 0);
                u = opened();
                CHECK(connects(u, b) == 0 && peer(u).sin_addr.s_addr == htonl(INADDR_LOOPBACK) && close(u) == 0);
                CHECK(shutdown(l, SHUT_RD) == 0);
                FAILS(accept(l, 0, 0), EINVAL);
                CHECK(close(l) == 0);

                /* one that has left off listening keeps the port that it has named, and can listen there again */
                l = opened();
                set(l, SOL_SOCKET, SO_REUSEADDR, 1);
                CHECK(binds(l, b) == 0 && listen(l, 1) == 0 && shutdown(l, SHUT_RD) == 0);
                u = opened();
                FAILS(connects(u, b), ECONNREFUSED);
                CHECK(name(l).sin_port == b.sin_port && listen(l, 1) == 0);
                CHECK(close(u) == 0 && (u = opened()) >= 0 && connects(u, b) == 0 && close(u) == 0);
                CHECK(close(l) == 0 && close(s) == 0 && close(t) == 0);

                /* one that chooses its port, and one that shares it */
                s = opened();
                CHECK(listen(s, 1) == 0 && name(s).sin_port != 0 && close(s) == 0);
                s = opened(), t = opened();
                set(s, SOL_SOCKET, SO_REUSEPORT, 1);
                set(t, SOL_SOCKET, SO_REUSEPORT, 1);
                a = at("127.0.0.1", 0);
                CHECK(binds(s, a) == 0 && binds(t, name(s)) == 0 && listen(s, 1) == 0 && listen(t, 1) == 0);
                u = opened();
                CHECK(connects(u, name(s)) == 0 && close(u) == 0 && close(s) == 0 && close(t) == 0);

                /* one that is bound keeps its address when it connects */
                a = at("127.0.0.1", 0);
                l = listens(&a);
                s = opened();
                CHECK(binds(s, at("0.0.0.0", 0)) == 0);
                b = name(s);
                CHECK(connects(s, a) == 0 && name(s).sin_port == b.sin_port && name(s).sin_addr.s_addr == htonl(INADDR_LOOPBACK));
                FAILS(listen(s, 1), EINVAL);
                CHECK(close(s) == 0 && close(l) == 0);
            }

            static void transfers(void)
            {
                int p[2], n;
                char buffer[64];
                pair(p);
                CHECK(send(p[0], "hello", 5, 0) == 5 && write(p[0], " world", 6) == 6);
                CHECK(comes(p[1], POLLIN | POLLOUT));
                do CHECK(ioctl(p[1], FIONREAD, &n) == 0); while (n < 11);
                CHECK(recv(p[1], buffer, 4, MSG_PEEK) == 4 && !memcmp(buffer, "hell", 4));
                struct iovec v[2] = { { buffer, 3 }, { buffer + 10, 20 } };
                CHECK(readv(p[1], v, 2) == 11 && !memcmp(buffer, "hel", 3) && !memcmp(buffer + 10, "lo world", 8));
                FAILS(recv(p[1], buffer, 1, MSG_DONTWAIT), EAGAIN);
                struct timeval time = { 0, 20000 };
                CHECK(setsockopt(p[1], SOL_SOCKET, SO_RCVTIMEO, &time, sizeof time) == 0);
                FAILS(recv(p[1], buffer, 1, 0), EAGAIN);
                time.tv_usec = 0;
                CHECK(setsockopt(p[1], SOL_SOCKET, SO_RCVTIMEO, &time, sizeof time) == 0);
                CHECK(recv(p[1], buffer, 0, MSG_DONTWAIT) <= 0);
                CHECK(sendto(p[1], "x", 1, 0, (void *)&(struct sockaddr_in){ AF_INET }, sizeof(struct sockaddr_in)) == 1);
                struct sockaddr_in from;
                socklen_t size = sizeof from;
                CHECK(recvfrom(p[0], buffer, 9, 0, (void *)&from, &size) == 1 && size == 0 && buffer[0] == 'x');

                /* as much as there is room for, and there is again when it was read */
                static char block[1 << 16];
                long sent = 0, got = 0;
                for (int i = 0; i < sizeof block; i++) block[i] = i * 7;
                waits(p[0], 0);
                while ((n = write(p[0], block, sizeof block)) > 0) sent += n;
                CHECK(errno == EAGAIN && sent > sizeof block && !(state(p[0]) & POLLOUT));
                CHECK(send(p[1], "y", 1, 0) == 1);
                CHECK(comes(p[0], POLLIN) && read(p[0], buffer, 9) == 1);
                static char read_[1 << 16];
                while (got < sent) CHECK((n = recv(p[1], read_, sizeof read_, 0)) > 0 && (got += n));
                CHECK(got == sent && comes(p[0], POLLOUT));

                FILE *file = tmpfile();
                CHECK(file && fwrite(block, 1, 5000, file) == 5000 && fflush(file) == 0);
                off_t offset = 1000;
                CHECK(sendfile(p[0], fileno(file), &offset, 4000) == 4000 && offset == 5000 && fclose(file) == 0);
                CHECK(recv(p[1], read_, 4000, MSG_WAITALL) == 4000 && !memcmp(read_, block + 1000, 4000));

                /* a second descriptor is of the same socket */
                int d = dup(p[0]);
                CHECK(close(p[0]) == 0 && write(d, "z", 1) == 1 && read(p[1], buffer, 9) == 1 && buffer[0] == 'z');
                CHECK(close(d) == 0 && read(p[1], buffer, 9) == 0 && close(p[1]) == 0);
            }

            static void ends(void)
            {
                int p[2], s = opened();
                char c, buffer[8];
                FAILS(recv(s, &c, 1, 0), ENOTCONN);
                FAILS(send(s, &c, 1, MSG_NOSIGNAL), EPIPE);
                FAILS(shutdown(s, SHUT_WR), ENOTCONN);
                CHECK(close(s) == 0);

                /* each side ends by itself */
                pair(p);
                CHECK(write(p[0], "ab", 2) == 2 && shutdown(p[0], SHUT_WR) == 0);
                FAILS(send(p[0], "c", 1, MSG_NOSIGNAL), EPIPE);
                CHECK(comes(p[1], POLLIN | POLLOUT | POLLRDHUP));
                CHECK(read(p[1], buffer, 8) == 2 && read(p[1], buffer, 8) == 0);
                CHECK(write(p[1], "cd", 2) == 2 && close(p[1]) == 0);
                CHECK(comes(p[0], POLLIN | POLLOUT | POLLRDHUP | POLLHUP));
                CHECK(read(p[0], buffer, 8) == 2 && read(p[0], buffer, 8) == 0 && close(p[0]) == 0);

                /* the end of the other side is no end of this one */
                pair(p);
                CHECK(close(p[0]) == 0 && comes(p[1], POLLIN | POLLOUT | POLLRDHUP));
                CHECK(read(p[1], buffer, 8) == 0 && close(p[1]) == 0);

                /* what was not read breaks the connection, and so does a program that wants it */
                for (int i = 0; i < 2; i++)
                {
                    pair(p);
                    struct linger none = { 1, 0 };
                    CHECK(i ? setsockopt(p[1], SOL_SOCKET, SO_LINGER, &none, sizeof none) == 0 : write(p[0], "ab", 2) == 2);
                    CHECK(i || comes(p[1], POLLIN | POLLOUT));
                    CHECK(close(p[1]) == 0 && comes(p[0], POLLIN | POLLOUT | POLLRDHUP | POLLHUP | POLLERR));
                    if (i) CHECK(number(p[0], SOL_SOCKET, SO_ERROR) == ECONNRESET);
                    else FAILS(read(p[0], &c, 1), ECONNRESET);
                    CHECK(number(p[0], SOL_SOCKET, SO_ERROR) == 0 && read(p[0], &c, 1) == 0);
                    FAILS(send(p[0], "c", 1, MSG_NOSIGNAL), EPIPE);
                    CHECK(close(p[0]) == 0);
                }
            }

            static void watches(void)
            {
                struct epoll_event got[4], event = { EPOLLIN | EPOLLOUT | EPOLLRDHUP | EPOLLET, { .fd = 1 } };
                struct sockaddr_in a = at("127.0.0.1", 0);
                char c;
                int e = epoll_create1(0), l = listens(&a), s = opened();
                waits(l, 0), waits(s, 0);
                CHECK(epoll_ctl(e, EPOLL_CTL_ADD, l, &event) == 0 && epoll_wait(e, got, 4, 0) == 0);

                /* one is watched before it connects, as many a server has it */
                event.data.fd = 2;
                CHECK(epoll_ctl(e, EPOLL_CTL_ADD, s, &event) == 0);
                CHECK(epoll_wait(e, got, 4, 0) == 1 && got[0].data.fd == 2 && got[0].events == (EPOLLOUT | EPOLLHUP));
                CHECK(connects(s, a) == 0 || errno == EINPROGRESS);
                int seen = 0;
                while (seen != 3)
                {
                    int n = epoll_wait(e, got, 4, 5000);
                    CHECK(n > 0);
                    for (int i = 0; i < n; i++)
                    {
                        CHECK(got[i].events == (got[i].data.fd == 1 ? EPOLLIN : EPOLLOUT));
                        seen |= got[i].data.fd;
                    }
                }

                CHECK(number(s, SOL_SOCKET, SO_ERROR) == 0 && epoll_wait(e, got, 4, 0) == 0);
                int t = accept4(l, 0, 0, SOCK_NONBLOCK);
                event.data.fd = 3;
                CHECK(t >= 0 && epoll_ctl(e, EPOLL_CTL_ADD, t, &event) == 0);
                CHECK(epoll_wait(e, got, 4, 0) == 1 && got[0].data.fd == 3 && got[0].events == EPOLLOUT);
                CHECK(write(s, "ab", 2) == 2);
                CHECK(epoll_wait(e, got, 4, 5000) == 1 && got[0].data.fd == 3 && got[0].events == (EPOLLIN | EPOLLOUT));
                CHECK(read(t, &c, 1) == 1 && epoll_wait(e, got, 4, 0) == 0);
                CHECK(write(s, "c", 1) == 1 && epoll_wait(e, got, 4, 5000) == 1 && got[0].data.fd == 3);
                CHECK(close(s) == 0 && epoll_wait(e, got, 4, 5000) == 1 && got[0].data.fd == 3 && got[0].events == (EPOLLIN | EPOLLOUT | EPOLLRDHUP));
                CHECK(close(t) == 0 && close(l) == 0 && epoll_wait(e, got, 4, 0) == 0 && close(e) == 0);
            }

            static void options(void)
            {
                struct sockaddr_in a = at("127.0.0.1", 0);
                int l = opened(), s = opened(), v;
                CHECK(number(l, SOL_SOCKET, SO_TYPE) == SOCK_STREAM && number(l, SOL_SOCKET, SO_DOMAIN) == AF_INET && number(l, SOL_SOCKET, SO_PROTOCOL) == IPPROTO_TCP);
                CHECK(number(l, IPPROTO_TCP, TCP_NODELAY) == 0 && number(l, SOL_SOCKET, SO_KEEPALIVE) == 0 && number(l, SOL_SOCKET, SO_SNDBUF) > 4096);
                set(l, IPPROTO_TCP, TCP_NODELAY, 1);
                set(l, SOL_SOCKET, SO_KEEPALIVE, 1);
                set(l, IPPROTO_TCP, TCP_KEEPIDLE, 77);
                CHECK(binds(l, a) == 0 && listen(l, 1) == 0 && connects(s, name(l)) == 0);
                int t = accept(l, 0, 0);
                CHECK(number(t, IPPROTO_TCP, TCP_NODELAY) == 1 && number(t, SOL_SOCKET, SO_KEEPALIVE) == 1 && number(t, IPPROTO_TCP, TCP_KEEPIDLE) == 77);
                CHECK(number(s, IPPROTO_TCP, TCP_NODELAY) == 0);
                set(s, IPPROTO_TCP, TCP_NODELAY, 1);
                CHECK(number(s, IPPROTO_TCP, TCP_NODELAY) == 1);
                struct linger linger = { 7, 7 };
                socklen_t n = sizeof linger;
                CHECK(getsockopt(s, SOL_SOCKET, SO_LINGER, &linger, &n) == 0 && n == sizeof linger && !linger.l_onoff && !linger.l_linger);
                CHECK(ioctl(s, SIOCATMARK, &v) == 0 && v == 0);
                CHECK(close(l) == 0 && close(s) == 0 && close(t) == 0);
            }

            /* What only a network inside of the application has to be asked: the machine may have no IPv6 */
            static void inside(void)
            {
                struct sockaddr_in6 six = { AF_INET6, htons(80) }, from;
                struct sockaddr_in four = at("127.0.0.1", 80);
                socklen_t n = sizeof from;
                char text[INET6_ADDRSTRLEN], c;
                int l = socket(AF_INET6, SOCK_STREAM, 0), s = opened(), t;
                CHECK(l >= 0 && bind(l, (void *)&six, sizeof six) == 0 && listen(l, 1) == 0);
                FAILS(binds(s, four), EADDRINUSE);
                CHECK(connects(s, four) == 0 && (t = accept(l, (void *)&from, &n)) >= 0 && n == sizeof from);
                CHECK(!strcmp(inet_ntop(AF_INET6, &from.sin6_addr, text, sizeof text), "::ffff:127.0.0.1") && from.sin6_port == name(s).sin_port);
                CHECK(close(s) == 0 && close(t) == 0);
                s = socket(AF_INET6, SOCK_STREAM, 0);
                six.sin6_addr = in6addr_loopback;
                CHECK(connect(s, (void *)&six, sizeof six) == 0 && getsockname(s, (void *)&from, &n) == 0 && IN6_IS_ADDR_LOOPBACK(&from.sin6_addr));
                CHECK(close(s) == 0 && close(l) == 0);

                /* one for IPv6 alone leaves IPv4 to others */
                l = socket(AF_INET6, SOCK_STREAM, 0);
                set(l, IPPROTO_IPV6, IPV6_V6ONLY, 1);
                six.sin6_addr = in6addr_any;
                CHECK(bind(l, (void *)&six, sizeof six) == 0 && listen(l, 1) == 0);
                s = opened();
                FAILS(connects(s, four), ECONNREFUSED);
                CHECK(binds(s, at("0.0.0.0", 80)) == 0 && listen(s, 1) == 0 && close(s) == 0 && close(l) == 0);

                /* one for IPv6 alone does not go to an address of IPv4 either, and does not have one */
                l = socket(AF_INET6, SOCK_STREAM, 0);
                set(l, IPPROTO_IPV6, IPV6_V6ONLY, 1);
                CHECK(inet_pton(AF_INET6, "::ffff:127.0.0.1", &six.sin6_addr) == 1);
                FAILS(connect(l, (void *)&six, sizeof six), ENETUNREACH);
                FAILS(bind(l, (void *)&six, sizeof six), EINVAL);
                CHECK(close(l) == 0);

                /* any number may wait to be accepted, and the first bytes may come with the connection */
                l = opened();
                CHECK(binds(l, four) == 0 && listen(l, 1) == 0);
                int many[100];
                for (int i = 0; i < 100; i++) CHECK((many[i] = opened()) >= 0 && connects(many[i], four) == 0);
                for (int i = 0; i < 100; i++) CHECK((t = accept(l, 0, 0)) >= 0 && close(t) == 0 && close(many[i]) == 0);
                s = opened();
                CHECK(sendto(s, "x", 1, MSG_FASTOPEN, (void *)&four, sizeof four) == 1 && (t = accept(l, 0, 0)) >= 0 && read(t, &c, 1) == 1 && c == 'x');

                /* nothing is promised that is not so */
                FAILS(setsockopt(s, IPPROTO_TCP, TCP_ULP, "tls", 4), ENOPROTOOPT);
                int one = 1;
                FAILS(setsockopt(s, SOL_SOCKET, SO_ZEROCOPY, &one, sizeof one), ENOPROTOOPT);
                CHECK(close(s) == 0 && close(t) == 0 && close(l) == 0);
            }

            /* Sends back what comes, for as many as there are at a time, until it is told to end */
            static volatile sig_atomic_t stopped;
            static void stop(int signal) { stopped = 1; }
            static int echo(int port)
            {
                static char block[1 << 16];
                struct sigaction action = { .sa_handler = stop };
                struct epoll_event got[16], event = { EPOLLIN };
                int e = epoll_create1(0), l = opened();
                CHECK(sigaction(SIGTERM, &action, 0) == 0);
                set(l, SOL_SOCKET, SO_REUSEADDR, 1);
                if (binds(l, at("0.0.0.0", port)) < 0) return errno;
                event.data.fd = l;
                CHECK(listen(l, 511) == 0 && epoll_ctl(e, EPOLL_CTL_ADD, l, &event) == 0);
                while (!stopped)
                {
                    int count = epoll_wait(e, got, 16, -1);
                    for (int i = 0; i < count; i++)
                    {
                        int s = got[i].data.fd;
                        if (s == l)
                        {
                            CHECK((event.data.fd = accept(l, 0, 0)) >= 0 && epoll_ctl(e, EPOLL_CTL_ADD, event.data.fd, &event) == 0);
                            continue;
                        }

                        ssize_t n = read(s, block, sizeof block);
                        for (ssize_t sent = 0, m; n > 0 && sent < n; sent += m)
                        {
                            m = send(s, block + sent, n - sent, MSG_NOSIGNAL);
                            if (m < 0) n = -1;
                        }

                        if (n <= 0) CHECK(close(s) == 0);
                    }
                }

                return 0;
            }

            /* Connects, sends its standard input to the end, and writes what comes back */
            static int get(const char *address, int port)
            {
                static char block[1 << 16];
                int s = opened(), ended = 0;
                ssize_t n;
                if (connects(s, at(address, port)) < 0) return errno;
                struct pollfd p[2] = { { 0, POLLIN }, { s, POLLIN } };
                for (;;)
                {
                    CHECK(poll(p, 2, -1) > 0);
                    if (!ended && p[0].revents)
                    {
                        n = read(0, block, 4096);
                        CHECK(n > 0 ? send(s, block, n, MSG_NOSIGNAL) == n : shutdown(s, SHUT_WR) == 0);
                        if (n <= 0) ended = 1, p[0].fd = -1;
                    }

                    if (p[1].revents)
                    {
                        n = read(s, block, sizeof block);
                        if (n <= 0) return n < 0 ? errno : 0;
                        CHECK(write(1, block, n) == n);
                    }
                }
            }

            /* Connects to the system by a socket that was used as any other until then, and reads to the end */
            static int uses(int port, int closed, int hidden, int again, int leaves)
            {
                struct epoll_event got, event = { EPOLLIN };
                struct sockaddr_in to = at("127.0.0.1", port);
                char c;
                int e = epoll_create1(0), s = opened();
                set(s, IPPROTO_TCP, TCP_NODELAY, 1);
                waits(s, 0);
                CHECK(epoll_ctl(e, EPOLL_CTL_ADD, s, &event) == 0 && binds(s, at("127.0.0.1", 0)) == 0 && name(s).sin_port != 0);
                FAILS(connect(s, (void *)&to, 8), EINVAL);
                CHECK(connects(s, to) == 0 || errno == EINPROGRESS);
                CHECK(epoll_wait(e, &got, 1, 10000) == 1);
                CHECK(number(s, SOL_SOCKET, SO_ERROR) == 0 && number(s, IPPROTO_TCP, TCP_NODELAY) == 1 && same(peer(s), to) && name(s).sin_port != 0);
                CHECK(read(s, &c, 1) == 1 && c == 'x');
                waits(s, 1);
                CHECK(read(s, &c, 1) == 0);

                /* (one that did not wait may ask once how it went) */
                connects(s, to);
                FAILS(connects(s, to), EISCONN);

                /* one that has tried the system does not reach by it what else listens there */
                s = opened();
                FAILS(connects(s, at("127.0.0.1", closed)), ECONNREFUSED);
                FAILS(connects(s, at("127.0.0.1", hidden)), ECONNREFUSED);
                if (again) CHECK(connects(s, to) == 0);
                else FAILS(connects(s, to), EISCONN);

                /* one that listens there leaves the port when it is to take nobody any more, and can listen there again */
                if (leaves)
                {
                    int l = opened(), t = opened();
                    CHECK(binds(l, at("127.0.0.1", closed)) == 0 && listen(l, 1) == 0 && shutdown(l, SHUT_RD) == 0);
                    FAILS(connects(t, at("127.0.0.1", closed)), ECONNREFUSED);
                    CHECK(listen(l, 1) == 0 && connects(t, at("127.0.0.1", closed)) == 0 && accept(l, 0, 0) >= 0);
                }

                return 0;
            }

            /* Closes a connection of the system's that has something to send yet, and waits for that as long as it takes */
            static int lingers(int port)
            {
                static char block[1 << 16];
                struct linger patience = { 1, 20 };
                int s = opened();
                CHECK(connects(s, at("127.0.0.1", port)) == 0 && setsockopt(s, SOL_SOCKET, SO_LINGER, &patience, sizeof patience) == 0);
                while (send(s, block, sizeof block, MSG_DONTWAIT) > 0)
                {
                }

                CHECK(errno == EAGAIN && write(1, "closes", 6) == 6 && close(s) == 0);
                return 0;
            }

            /* Two that listen at one port, each of which answers whoever connects by its number, until one is to end */
            static int shares(int port)
            {
                struct pollfd p[2];
                for (int i = 0; i < 2; i++)
                {
                    int l = opened();
                    set(l, SOL_SOCKET, SO_REUSEPORT, 1);
                    CHECK(binds(l, at("127.0.0.1", port)) == 0 && listen(l, 5) == 0);
                    p[i] = (struct pollfd){ l, POLLIN };
                }

                CHECK(write(1, "ready", 5) == 5);
                for (;;)
                {
                    CHECK(poll(p, 2, -1) > 0);
                    for (char i = 0; i < 2; i++)
                    {
                        if (p[i].revents)
                        {
                            int s = accept(p[i].fd, 0, 0);
                            CHECK(s >= 0 && write(s, &i, 1) == 1 && close(s) == 0);
                        }
                    }
                }
            }

            /* One thread connects, or has the socket have a port, and the other one does something else with it meanwhile */
            struct race { int s, does, port, error; pthread_barrier_t *starts; };

            static void *races_on(void *argument)
            {
                struct race *r = argument;
                pthread_barrier_wait(r->starts);
                int result = r->does == 0 ? connects(r->s, at("127.0.0.1", r->port)) : r->does == 1 ? listen(r->s, 5)
                    : r->does == 2 ? setsockopt(r->s, SOL_SOCKET, SO_KEEPALIVE, &(int){ 1 }, sizeof(int)) : binds(r->s, at("127.0.0.1", r->port));
                r->error = result < 0 ? errno : 0;
                return 0;
            }

            static int race(int s, int one, int port, int other, int other_port, int *other_error)
            {
                pthread_t t[2];
                pthread_barrier_t starts;
                struct race r[] = { { s, one, port, 0, &starts }, { s, other, other_port, 0, &starts } };
                CHECK(pthread_barrier_init(&starts, 0, 2) == 0);
                for (int i = 0; i < 2; i++) CHECK(pthread_create(&t[i], 0, races_on, &r[i]) == 0);
                for (int i = 0; i < 2; i++) CHECK(pthread_join(t[i], 0) == 0);
                *other_error = r[1].error;
                return r[0].error;
            }

            static int races(int port, int free)
            {
                enum { CONNECT, LISTEN, SET, BIND };
                struct sockaddr_in a = at("127.0.0.1", port), inside = at("127.0.0.1", 0);
                int l = listens(&a), n = listens(&inside), other;
                for (int i = 0; i < 300; i++)
                {
                    /* it connects or listens, and not both */
                    int s = opened(), error = race(s, CONNECT, port, LISTEN, 0, &other);
                    CHECK(error == 0 ? other == EINVAL : error == EISCONN && other == 0);
                    CHECK(number(s, SOL_SOCKET, SO_ACCEPTCONN) == (error != 0));
                    if (error == 0) CHECK((error = accept(l, 0, 0)) >= 0 && close(error) == 0);
                    else CHECK(connects(error = opened(), name(s)) == 0 && close(error) == 0);
                    CHECK(close(s) == 0);

                    /* it connects to one of two, and who is late may wait for that and be told the same */
                    s = opened(), error = race(s, CONNECT, port, CONNECT, ntohs(inside.sin_port), &other);
                    CHECK(error == 0 || other == 0);
                    error = error ? error : other;
                    CHECK(error == 0 || error == EISCONN || error == EALREADY);
                    CHECK((error = accept(peer(s).sin_port == a.sin_port ? l : n, 0, 0)) >= 0 && close(error) == 0 && close(s) == 0);

                    /* what is set is so, whenever that was */
                    s = opened();
                    CHECK(race(s, CONNECT, port, SET, 0, &other) == 0 && other == 0 && number(s, SOL_SOCKET, SO_KEEPALIVE) == 1);
                    CHECK((error = accept(l, 0, 0)) >= 0 && close(error) == 0 && close(s) == 0);

                    /* who listens is found where it says that it is */
                    s = opened();
                    set(s, SOL_SOCKET, SO_REUSEADDR, 1);
                    error = race(s, BIND, free, LISTEN, 0, &other);
                    CHECK(error == 0 || (error == EINVAL && other == 0));
                    CHECK(other == 0 || other == EINVAL);
                    CHECK(number(s, SOL_SOCKET, SO_ACCEPTCONN) == (other == 0));
                    if (other == 0) CHECK(connects(error = opened(), name(s)) == 0 && close(error) == 0);
                    CHECK(close(s) == 0);
                }

                return 0;
            }

            /* Finds the addresses of a name as a server does for whom it is to ask */
            static int find(const char *name)
            {
                char text[64];
                struct addrinfo hints = { AI_ADDRCONFIG, AF_INET, SOCK_STREAM }, *found;
                int error = getaddrinfo(name, "80", &hints, &found);
                if (error) { puts(gai_strerror(error)); return 1; }
                CHECK(getnameinfo(found->ai_addr, found->ai_addrlen, text, sizeof text, 0, 0, NI_NUMERICHOST) == 0);
                puts(text);
                freeaddrinfo(found);
                return 0;
            }

            /* Binds a socket for messages */
            static int message(int port)
            {
                int s = socket(AF_INET, SOCK_DGRAM, 0);
                return s < 0 || binds(s, at("127.0.0.1", port)) < 0 ? errno : 0;
            }

            int main(int argc, char **argv)
            {
                const char *does = argv[1];
                if (!strcmp(does, "echo")) return echo(atoi(argv[2]));
                if (!strcmp(does, "get")) return get(argv[2], atoi(argv[3]));
                if (!strcmp(does, "uses")) return uses(atoi(argv[2]), atoi(argv[3]), atoi(argv[4]), atoi(argv[5]), atoi(argv[6]));
                if (!strcmp(does, "lingers")) return lingers(atoi(argv[2]));
                if (!strcmp(does, "shares")) return shares(atoi(argv[2]));
                if (!strcmp(does, "races")) return races(atoi(argv[2]), atoi(argv[3]));
                if (!strcmp(does, "find")) return find(argv[2]);
                if (!strcmp(does, "message")) return message(atoi(argv[2]));
                if (!strcmp(does, "inside")) return inside(), 0;
                addresses();
                transfers();
                ends();
                watches();
                options();
                return 0;
            }
            """);

        public HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    private static readonly TimeSpan s_patience = TimeSpan.FromMinutes(1);

    private readonly HostedProgram _program = sockets.Program;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>Whose sockets the program has besides those of its network: the ones of this system, or of one that Linux imitates.</summary>
    public enum Systems
    {
        This,
        MacOS,
        Windows,
    }

    private static SystemSockets? SocketsOf(Systems system)
    {
        Assert.SkipUnless(system == Systems.This || HostKernel.HasDescriptors, "The sockets are those of Linux.");
        return system switch
        {
            Systems.MacOS => new MacOSLikeSockets(),
            Systems.Windows => new WindowsLikeSockets(),
            _ => SystemSockets.OfThisSystem,
        };
    }

    private static string TextOf(MemoryStream stream) => Encoding.UTF8.GetString(stream.ToArray());

    private RunningProgram Start(ProgramNetwork? network, params string[] arguments) => _program.Start(new ProgramOptions { Arguments = arguments, Network = network });

    // ---- What a program sees ----

    /// <summary>The program compares what it sees with what it was written to expect, which is what Linux does: the first case has Linux's own sockets.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(Systems.This)]
    [InlineData(Systems.MacOS)]
    [InlineData(Systems.Windows)]
    public async Task HasTheSocketsOfLinux(Systems? system)
    {
        Assert.SkipUnless(system is not null || HostKernel.HasDescriptors, "The sockets are those of Linux.");
        using var error = new MemoryStream();
        var options = new ProgramOptions
        {
            Arguments = ["checks"],
            StandardError = error,
            Network = system is null ? null : new ProgramNetwork(),
            HasNetwork = system is null,
            SystemSockets = system is { } known ? SocketsOf(known) : null,
        };
        int exitCode = await _program.RunAsync(options, Cancellation).WaitAsync(s_patience, Cancellation);
        Assert.Equal((0, ""), (exitCode, TextOf(error)));
    }

    [Theory]
    [InlineData(Systems.This)]
    [InlineData(Systems.MacOS)]
    [InlineData(Systems.Windows)]
    public async Task HasMoreInsideThanTheMachineMayHave(Systems system)
    {
        using var error = new MemoryStream();
        var options = new ProgramOptions
        {
            Arguments = ["inside"],
            StandardError = error,
            Network = new ProgramNetwork(),
            HasNetwork = false,
            SystemSockets = SocketsOf(system),
        };
        int exitCode = await _program.RunAsync(options, Cancellation).WaitAsync(s_patience, Cancellation);
        Assert.Equal((0, ""), (exitCode, TextOf(error)));
    }

    // ---- What the application does with it ----

    private static int s_lastPort = Random.Shared.Next(10_000, 30_000);

    /// <summary>
    /// A port that nobody has in the operating system, as far as that can be known, and another one each time. It is none that the
    /// system chooses for whoever asks for any, or connects (from 32768 on, or 49152): a test closes it and opens it again, and
    /// another one could have been given it meanwhile.
    /// </summary>
    private static int FindFreePort()
    {
        while (true)
        {
            int port = Interlocked.Increment(ref s_lastPort);
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return port;
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                // Somebody has it, or Windows keeps it for somebody
            }
        }
    }

    private static bool IsOpenInTheSystem(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(address => address.Port == port);

    private static byte[] SomeBytes(int count)
    {
        byte[] bytes = new byte[count];
        new Random(count).NextBytes(bytes);
        return bytes;
    }

    private static async Task CheckEchoAsync(Stream stream, int count)
    {
        byte[] sent = SomeBytes(count), received = new byte[count];
        await Task.WhenAll(stream.WriteAsync(sent, Cancellation).AsTask(), stream.ReadExactlyAsync(received, Cancellation).AsTask()).WaitAsync(s_patience, Cancellation);
        Assert.Equal(sent, received);
    }

    [Fact]
    public async Task IsReachedAtAPortThatTheSystemDoesNotHave()
    {
        int port = FindFreePort();
        await using var program = Start(new ProgramNetwork(), "echo", $"{port}");
        await program.WaitForListenerAsync(port, Cancellation).WaitAsync(s_patience, Cancellation);
        Assert.False(IsOpenInTheSystem(port));

        // (several at once, each of which has more to say than there is room for)
        await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            await using var stream = await program.ConnectAsync(port, Cancellation).AsTask().WaitAsync(s_patience, Cancellation);
            await CheckEchoAsync(stream, 1);
            await CheckEchoAsync(stream, 1_000_000);
        }));
        Assert.Equal(0, await program.StopAsync());
    }

    [Fact]
    public async Task NobodyMissesWhatComes()
    {
        // (many, so that each side looks at every moment of what the other one does)
        const int Connections = 8, Rounds = 500;
        await using var program = Start(new ProgramNetwork(), "echo", "80");
        await Task.WhenAll(Enumerable.Range(0, Connections).Select(async connection =>
        {
            byte[] buffer = new byte[1];
            for (int i = 0; i < Rounds; i += 100)
            {
                await using var stream = await program.ConnectAsync(80, Cancellation);
                for (int j = 0; j < 100; j++)
                {
                    await stream.WriteAsync(new[] { (byte)(i + j) }, Cancellation);
                    await stream.ReadExactlyAsync(buffer, Cancellation).AsTask().WaitAsync(s_patience, Cancellation);
                    Assert.Equal((byte)(i + j), buffer[0]);
                }
            }
        }));
    }

    [Fact]
    public async Task SeveralNetworksKnowNothingOfEachOther()
    {
        ProgramNetwork one = new(), other = new();
        await using RunningProgram first = Start(one, "echo", "80"), second = Start(other, "echo", "80");
        foreach (var program in new[] { first, second })
        {
            await using var stream = await program.ConnectAsync(80, Cancellation).AsTask().WaitAsync(s_patience, Cancellation);
            await CheckEchoAsync(stream, 100);
        }

        // (in the same one the port is taken, and the program that has it is another than the one that is asked)
        const int AddressInUse = 98;
        await using var third = Start(one, "echo", "80");
        var error = await Assert.ThrowsAsync<SocketException>(() => third.ConnectAsync(80, Cancellation).AsTask().WaitAsync(s_patience, Cancellation));
        Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
        Assert.Equal(AddressInUse, await third.Completion);
    }

    [Fact]
    public async Task ProgramsReachEachOther()
    {
        const int Refused = 111;
        var network = new ProgramNetwork();
        Assert.Equal(Refused, await _program.RunAsync(new ProgramOptions { Arguments = ["get", "127.0.0.1", "80"], Network = network }, Cancellation));
        await using var server = Start(network, "echo", "80");
        await network.WaitForListenerAsync(80, Cancellation).WaitAsync(s_patience, Cancellation);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(async i =>
        {
            byte[] sent = SomeBytes(100_000 + i);
            using var output = new MemoryStream();
            var options = new ProgramOptions
            {
                Arguments = ["get", "127.0.0.1", "80"], StandardInput = new MemoryStream(sent), StandardOutput = output, Network = network, HasNetwork = false,
            };
            Assert.Equal(0, await _program.RunAsync(options, Cancellation).WaitAsync(s_patience, Cancellation));
            Assert.Equal(sent, output.ToArray());
        }));
    }

    [Fact]
    public async Task ReachesTheApplication()
    {
        var network = new ProgramNetwork();
        using var listener = network.Listen(80);
        Assert.Equal(80, listener.Port);
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(() => network.Listen(80)).SocketErrorCode);
        var accepting = listener.AcceptAsync(Cancellation).AsTask();
        using var output = new MemoryStream();
        var run = _program.RunAsync(
            new ProgramOptions { Arguments = ["get", "127.0.0.2", "80"], StandardInput = new MemoryStream("ping"u8.ToArray()), StandardOutput = output, Network = network }, Cancellation);
        await using (var stream = await accepting.WaitAsync(s_patience, Cancellation))
        {
            using var received = new MemoryStream();
            await stream.CopyToAsync(received, Cancellation).WaitAsync(s_patience, Cancellation);
            Assert.Equal("ping", TextOf(received));
            await stream.WriteAsync("pong"u8.ToArray(), Cancellation);
        }

        Assert.Equal(0, await run.WaitAsync(s_patience, Cancellation));
        Assert.Equal("pong", TextOf(output));

        // One that is disposed takes nobody any more, and tells who waits
        accepting = listener.AcceptAsync(Cancellation).AsTask();
        listener.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => accepting.WaitAsync(s_patience, Cancellation));
        using var another = network.Listen(0);
        Assert.InRange(another.Port, 1024, ushort.MaxValue);
        using var again = network.Listen(80);
    }

    [Fact]
    public async Task HasAStreamAsOfASocket()
    {
        var network = new ProgramNetwork();
        using var listener = network.Listen(80);
        await using var one = await network.ConnectAsync(80, Cancellation);
        await using var other = await listener.AcceptAsync(Cancellation);

        // A read of nothing waits for something to read, and one that is given up takes nothing
        byte[] buffer = new byte[10];
        var waiting = one.ReadAsync(Memory<byte>.Empty, Cancellation).AsTask();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var cancelled = one.ReadAsync(buffer, cancellation.Token).AsTask();
        Assert.False(waiting.IsCompleted || cancelled.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await other.WriteAsync("abc"u8.ToArray(), Cancellation);
        Assert.Equal(0, await waiting.WaitAsync(s_patience, Cancellation));
        Assert.Equal(3, await one.ReadAsync(buffer, Cancellation));

        // The methods that keep the thread do the same
        var reading = OwnThread.Run(() => one.Read(buffer, 0, 10));
        other.Write([1, 2]);
        Assert.Equal(2, await reading.WaitAsync(s_patience, Cancellation));

        // Who has more to say than there is room for waits, and is told when the connection is broken
        var writing = one.WriteAsync(new byte[10_000_000], Cancellation).AsTask();
        await Task.Delay(50, Cancellation);
        Assert.False(writing.IsCompleted);
        await other.DisposeAsync();
        var error = await Assert.ThrowsAsync<IOException>(() => writing.WaitAsync(s_patience, Cancellation));
        Assert.Equal(SocketError.ConnectionReset, Assert.IsType<SocketException>(error.InnerException).SocketErrorCode);
        Assert.Equal(0, await one.ReadAsync(buffer, Cancellation));
        await using var second = await network.ConnectAsync(80, Cancellation);
        await using var taken = await listener.AcceptAsync(Cancellation);
        var kept = OwnThread.Run(() =>
        {
            second.Write(new byte[4_000_000]);
            return 0;
        });
        await taken.ReadExactlyAsync(new byte[1000], Cancellation);
        await taken.DisposeAsync();
        error = await Assert.ThrowsAsync<IOException>(() => kept.WaitAsync(s_patience, Cancellation));
        Assert.Equal(SocketError.ConnectionReset, Assert.IsType<SocketException>(error.InnerException).SocketErrorCode);

        // Who waits as the stream is disposed is told so
        await using var third = await network.ConnectAsync(80, Cancellation);
        waiting = third.ReadAsync(buffer, Cancellation).AsTask();
        await third.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(s_patience, Cancellation));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => third.WriteAsync(buffer, Cancellation).AsTask());
        Assert.False(third.CanRead || third.CanWrite);
    }

    [Fact]
    public async Task WaitsForAProgramToListen()
    {
        var network = new ProgramNetwork();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var given = network.ConnectAsync(80, cancellation.Token).AsTask();
        var connecting = network.ConnectAsync(80, Cancellation).AsTask();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given.WaitAsync(s_patience, Cancellation));
        Assert.False(connecting.IsCompleted);

        // What another one listens at is not the program's
        using var listener = network.Listen(81);
        await using var program = Start(network, "echo", "80");
        await using var stream = await connecting.WaitAsync(s_patience, Cancellation);
        await CheckEchoAsync(stream, 100);
        var other = program.ConnectAsync(81, Cancellation).AsTask();
        Assert.False(other.IsCompleted);

        // The connections of a program end with it
        await program.StopAsync();
        Assert.Equal(0, await stream.ReadAsync(new byte[1], Cancellation).AsTask().WaitAsync(s_patience, Cancellation));
        var error = await Assert.ThrowsAsync<SocketException>(() => other.WaitAsync(s_patience, Cancellation));
        Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);

        await using var without = Start(null, "echo", "0");
        await Assert.ThrowsAsync<InvalidOperationException>(() => without.ConnectAsync(80, Cancellation).AsTask());
        Assert.Throws<ArgumentOutOfRangeException>(() => network.Listen(-1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => network.ConnectAsync(65536, Cancellation).AsTask());
    }

    [Fact]
    public async Task HasAnEndOfWhatNobodyTakes()
    {
        const int Most = 4096;
        var network = new ProgramNetwork();
        using var listener = network.Listen(80);
        for (int i = 0; i < Most; i++)
        {
            await using var stream = await network.ConnectAsync(80, Cancellation);
        }

        var error = await Assert.ThrowsAsync<SocketException>(() => network.ConnectAsync(80, Cancellation).AsTask());
        Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
        Assert.Equal((int)LinuxErrno.ConnectionRefused, await _program.RunAsync(
            new ProgramOptions { Arguments = ["get", "127.0.0.1", "80"], Network = network }, Cancellation).WaitAsync(s_patience, Cancellation));
        await using var taken = await listener.AcceptAsync(Cancellation);
        await using var last = await network.ConnectAsync(80, Cancellation);
    }

    [Fact]
    public async Task ReachesEachWhoSharesAPort()
    {
        var output = new Pipe();
        await using var program = _program.Start(new ProgramOptions { Arguments = ["shares", "80"], Network = new ProgramNetwork(), StandardOutput = output.Writer.AsStream() });
        await output.Reader.ReadAtLeastAsync(5, Cancellation).AsTask().WaitAsync(s_patience, Cancellation);
        int[] reached = new int[2];
        for (int i = 0; i < 10; i++)
        {
            byte[] number = new byte[1];
            await program.WaitForListenerAsync(80, Cancellation);
            await using var stream = await program.ConnectAsync(80, Cancellation);
            await stream.ReadExactlyAsync(number, Cancellation).AsTask().WaitAsync(s_patience, Cancellation);
            reached[number[0]]++;
        }

        Assert.Equal([5, 5], reached);
    }

    // ---- The operating system's network beside it ----

    [Fact]
    public async Task KeepsNobodyWaitingWhileTheSystemClosesASocket()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Other systems do not wait in a close.");
        int port = FindFreePort();
        var network = new ProgramNetwork { SystemPorts = [port] };
        using var system = new TcpListener(IPAddress.Loopback, port);
        system.Start();
        var closes = new Pipe();
        await using var program = _program.Start(new ProgramOptions { Arguments = ["lingers", $"{port}"], Network = network, StandardOutput = closes.Writer.AsStream() });
        using (var client = await system.AcceptTcpClientAsync(Cancellation).AsTask().WaitAsync(s_patience, Cancellation))
        {
            await closes.Reader.ReadAtLeastAsync(6, Cancellation);
            await Task.Delay(100, Cancellation);

            using var listener = network.Listen(80);
            await using var one = await network.ConnectAsync(80, Cancellation).AsTask().WaitAsync(s_patience, Cancellation);
            await using var other = await listener.AcceptAsync(Cancellation);
            await other.WriteAsync(new byte[1], Cancellation);
            Assert.Equal(1, await one.ReadAsync(new byte[1], Cancellation));
            Assert.False(program.Completion.IsCompleted);
        }

        Assert.Equal(0, await program.Completion.WaitAsync(s_patience, Cancellation));
    }

    [Theory]
    [InlineData(Systems.This)]
    [InlineData(Systems.MacOS)]
    [InlineData(Systems.Windows)]
    public async Task HasTheSystemsPortsThatAreNamed(Systems system)
    {
        var systemSockets = SocketsOf(system);
        int port = FindFreePort(), closed = FindFreePort();
        var network = new ProgramNetwork { SystemPorts = [port, closed] };
        await using (var program = _program.Start(new ProgramOptions { Arguments = ["echo", $"{port}"], Network = network, SystemSockets = systemSockets }))
        {
            await using (var stream = await program.ConnectAsync(port, Cancellation).AsTask().WaitAsync(s_patience, Cancellation))
            {
                await CheckEchoAsync(stream, 100_000);
            }

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, Cancellation);
            await CheckEchoAsync(client.GetStream(), 100_000);
            Assert.Equal(0, await program.StopAsync());
        }

        // What listens there in the system is reached by a program
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var run = _program.RunAsync(
            new ProgramOptions { Arguments = ["get", "127.0.0.1", $"{port}"], Network = network, SystemSockets = systemSockets }, Cancellation);
        using (var accepted = await listener.AcceptTcpClientAsync(Cancellation).AsTask().WaitAsync(s_patience, Cancellation))
        {
            Assert.Equal(0, await accepted.GetStream().ReadAsync(new byte[1], Cancellation));
        }

        Assert.Equal(0, await run.WaitAsync(s_patience, Cancellation));
        using var error = new MemoryStream();
        using var hidden = new TcpListener(IPAddress.Loopback, 0);
        hidden.Start();

        // (a socket of macOS that was refused once does not connect any more, also in a program of C; and only Linux has a port be
        // closed before its socket is)
        string again = OperatingSystem.IsMacOS() ? "0" : "1", leaves = OperatingSystem.IsLinux() ? "1" : "0";
        string[] ports = [$"{port}", $"{closed}", $"{((IPEndPoint)hidden.LocalEndpoint).Port}", again, leaves];
        run = _program.RunAsync(
            new ProgramOptions { Arguments = ["uses", .. ports], StandardError = error, Network = network, SystemSockets = systemSockets }, Cancellation);
        using (var accepted = await listener.AcceptTcpClientAsync(Cancellation).AsTask().WaitAsync(s_patience, Cancellation))
        {
            await accepted.GetStream().WriteAsync("x"u8.ToArray(), Cancellation);
        }

        Assert.Equal((0, ""), (await run.WaitAsync(s_patience, Cancellation), TextOf(error)));
        Assert.Throws<ArgumentException>(() => network.Listen(port));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProgramNetwork { SystemPorts = [0] });
    }

    [Theory]
    [InlineData(Systems.This)]
    [InlineData(Systems.MacOS)]
    [InlineData(Systems.Windows)]
    public async Task IsOneThingForSeveralThreads(Systems system)
    {
        int port = FindFreePort(), free = FindFreePort();
        using var error = new MemoryStream();
        var options = new ProgramOptions
        {
            Arguments = ["races", $"{port}", $"{free}"],
            StandardError = error,
            Network = new ProgramNetwork { SystemPorts = [port, free] },
            SystemSockets = SocketsOf(system),
        };
        int exitCode = await _program.RunAsync(options, Cancellation).WaitAsync(s_patience, Cancellation);
        Assert.Equal((0, ""), (exitCode, TextOf(error)));
    }

    [Fact]
    public async Task HasNothingOfTheSystemsThatItWasNotGiven()
    {
        const int Refused = 111, NoAccess = 13;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // This machine is the network's, whatever listens there in the system
        await CheckAsync(Refused, null, new ProgramNetwork(), hasNetwork: true, "get", "127.0.0.1", $"{port}");

        // Without the system's network there is nothing else, and no port of the system's
        foreach (string[] arguments in (string[][])[["get", "192.0.2.1", "80"], ["get", "127.0.0.1", $"{port}"], ["echo", $"{port}"], ["message", "0"]])
        {
            await CheckAsync(NoAccess, nameof(LinuxSyscallHost.HasNetwork), new ProgramNetwork { SystemPorts = [port] }, hasNetwork: false, arguments);
        }

        // The network has no messages: the system's are the program's, but for a port that would be open to others
        int messages = FindFreePort();
        await CheckAsync(0, null, new ProgramNetwork(), hasNetwork: true, "message", "0");
        await CheckAsync(0, null, new ProgramNetwork { SystemPorts = [messages] }, hasNetwork: true, "message", $"{messages}");
        await CheckAsync(NoAccess, $"{messages}", new ProgramNetwork(), hasNetwork: true, "message", $"{messages}");

        async Task CheckAsync(int expected, string? expectedInLog, ProgramNetwork network, bool hasNetwork, params string[] arguments)
        {
            var logged = new List<string>();
            var options = new ProgramOptions { Arguments = arguments, Network = network, HasNetwork = hasNetwork, Log = logged.Add };
            Assert.Equal(expected, await _program.RunAsync(options, Cancellation).WaitAsync(s_patience, Cancellation));
            Assert.Equal(expectedInLog is null ? 0 : 1, logged.Count);
            Assert.All(logged, line => Assert.Contains(expectedInLog!, line));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FindsThisMachineByItsName(bool hasNetwork)
    {
        using var output = new MemoryStream();
        var options = new ProgramOptions { Arguments = ["find", "localhost"], StandardOutput = output, Network = new ProgramNetwork(), HasNetwork = hasNetwork };
        Assert.Equal(0, await _program.RunAsync(options, Cancellation).WaitAsync(s_patience, Cancellation));
        Assert.Equal("127.0.0.1\n", TextOf(output));
    }
}
