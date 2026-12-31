using System.Diagnostics;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// C programs that use sockets, pipes, counters and what waits for them, and look themselves whether all is as Linux has
/// it: each ends with 0, or says what is not so. Each runs in an empty directory of its own.
/// </summary>
internal static class DescriptorPrograms
{
    private const string Heading =
        """
        #define _GNU_SOURCE
        #include <arpa/inet.h>
        #include <dirent.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <net/if.h>
        #include <netdb.h>
        #include <netinet/in.h>
        #include <netinet/tcp.h>
        #include <poll.h>
        #include <signal.h>
        #include <stddef.h>
        #include <stdint.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/epoll.h>
        #include <sys/eventfd.h>
        #include <sys/ioctl.h>
        #include <sys/select.h>
        #include <sys/sendfile.h>
        #include <sys/socket.h>
        #include <sys/stat.h>
        #include <sys/uio.h>
        #include <sys/un.h>
        #include <time.h>
        #include <unistd.h>

        #define CHECK(x) do { errno = 0; if (!(x)) { printf("line %d: %s (errno %d, %s)\n", __LINE__, #x, errno, strerror(errno)); return 1; } } while (0)
        #define FAILS(x, e) CHECK((x) == -1 && errno == (e))

        /* What is so when a descriptor is closed: a process that another test starts has copies of all for a moment, until it is the
           program that it starts, and Linux takes what they are of for open that long */
        #define SOON(x) do { int tries = 0; while (!(x) && ++tries < 5000) usleep(2000); CHECK(tries < 5000); } while (0)

        static long long milliseconds(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1000LL + t.tv_nsec / 1000000; }

        static short polled(int fd, short events, int wait)
        {
            struct pollfd p = { fd, events, 0 };
            int n = poll(&p, 1, wait);
            return n < 0 ? -1 : p.revents;
        }

        /* Writes as much as goes in, and says how much that is. (macOS makes room for some more a moment after it has said
           that there is none, though nobody reads.) */
        static long fill(int fd)
        {
            static char block[65536];
            long sent = 0, n;
            do
            {
                while ((n = write(fd, block, sizeof block)) > 0) sent += n;
                if (n != -1 || errno != EAGAIN) return -1;
            }
            while (polled(fd, POLLOUT, 100) == POLLOUT);
            return sent;
        }

        /* A socket that listens at a port of the system's choice on the loopback */
        static int listener(struct sockaddr_in *at, int type)
        {
            socklen_t length = sizeof *at;
            int s = socket(AF_INET, SOCK_STREAM | type, 0);
            memset(at, 0, sizeof *at);
            at->sin_family = AF_INET;
            at->sin_addr.s_addr = htonl(INADDR_LOOPBACK);
            if (s < 0 || bind(s, (struct sockaddr *)at, sizeof *at) || listen(s, 16) || getsockname(s, (struct sockaddr *)at, &length)) return -1;
            return s;
        }

        /* A connection by TCP: both ends */
        static int connection(int ends[2])
        {
            struct sockaddr_in at;
            int s = listener(&at, 0);
            ends[0] = socket(AF_INET, SOCK_STREAM, 0);
            if (s < 0 || connect(ends[0], (struct sockaddr *)&at, sizeof at)) return -1;
            ends[1] = accept(s, NULL, NULL);
            close(s);
            return ends[1] < 0 ? -1 : 0;
        }

        """;

    /// <summary>The program that has files watched, which only Linux does.</summary>
    public const string FileWatcher = "inotify";

    /// <summary>The programs, by a name for each.</summary>
    public static IReadOnlyDictionary<string, string> Sources { get; } = new Dictionary<string, string>
    {
        ["tcp"] =
            """
            int main(void)
            {
                struct sockaddr_in at, own, other;
                socklen_t length = sizeof own;
                char buffer[64];
                signal(SIGPIPE, SIG_IGN);
                int s = listener(&at, SOCK_CLOEXEC), c = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
                CHECK(s >= 0 && c >= 0 && ntohs(at.sin_port) > 0);
                CHECK(fcntl(s, F_GETFD) == FD_CLOEXEC && fcntl(c, F_GETFD) == 0);
                CHECK(connect(c, (struct sockaddr *)&at, sizeof at) == 0);
                CHECK(getsockname(c, (struct sockaddr *)&own, &length) == 0 && length == sizeof own && own.sin_port != at.sin_port);
                CHECK(getpeername(c, (struct sockaddr *)&other, &length) == 0 && other.sin_port == at.sin_port && other.sin_addr.s_addr == htonl(INADDR_LOOPBACK));

                /* The other end, and its address in less room than it takes */
                length = 4;
                memset(&other, 0xff, sizeof other);
                int a = accept4(s, (struct sockaddr *)&other, &length, SOCK_CLOEXEC);
                CHECK(a >= 0 && fcntl(a, F_GETFD) == FD_CLOEXEC && length == sizeof other && other.sin_port == own.sin_port && other.sin_addr.s_addr == 0xffffffff);
                length = sizeof other;
                CHECK(getpeername(a, (struct sockaddr *)&other, &length) == 0 && !memcmp(&other.sin_addr, &own.sin_addr, 4) && other.sin_port == own.sin_port);

                /* Every way to read and to write */
                CHECK(send(c, "one", 3, 0) == 3 && recv(a, buffer, 64, 0) == 3 && !memcmp(buffer, "one", 3));
                CHECK(write(a, "two!", 4) == 4 && read(c, buffer, 2) == 2 && read(c, buffer + 2, 64) == 2 && !memcmp(buffer, "two!", 4));
                struct iovec v[3] = { { "ab", 2 }, { NULL, 0 }, { "cde", 3 } }, w[2] = { { buffer, 1 }, { buffer + 10, 20 } };
                CHECK(writev(c, v, 3) == 5 && readv(a, w, 2) == 5 && buffer[0] == 'a' && !memcmp(buffer + 10, "bcde", 4));
                CHECK(send(c, "peek", 4, MSG_NOSIGNAL) == 4 && recv(a, buffer, 64, MSG_PEEK) == 4 && recv(a, buffer, 64, 0) == 4);
                CHECK(send(c, "12", 2, 0) == 2 && send(c, "345", 3, 0) == 3 && recv(a, buffer, 5, MSG_WAITALL) == 5 && !memcmp(buffer, "12345", 5));

                /* Nothing there: for one call, for the socket, and for a time */
                FAILS(recv(a, buffer, 64, MSG_DONTWAIT), EAGAIN);
                CHECK(fcntl(a, F_GETFL) == O_RDWR && fcntl(a, F_SETFL, O_RDWR | O_NONBLOCK) == 0 && fcntl(a, F_GETFL) == (O_RDWR | O_NONBLOCK));
                FAILS(read(a, buffer, 64), EAGAIN);
                CHECK(fcntl(a, F_SETFL, 0) == 0);
                struct timeval limit = { 0, 50000 }, is = { 1, 1 };
                length = sizeof is;
                CHECK(setsockopt(a, SOL_SOCKET, SO_RCVTIMEO, &limit, sizeof limit) == 0 && getsockopt(a, SOL_SOCKET, SO_RCVTIMEO, &is, &length) == 0);
                CHECK(is.tv_sec == 0 && is.tv_usec >= 40000 && is.tv_usec <= 60000);
                long long before = milliseconds();
                FAILS(recv(a, buffer, 64, 0), EAGAIN);
                CHECK(milliseconds() - before >= 40 && milliseconds() - before < 5000);

                /* One end after the other is done */
                CHECK(shutdown(c, SHUT_WR) == 0 && read(a, buffer, 64) == 0 && send(a, "late", 4, 0) == 4 && read(c, buffer, 64) == 4);
                FAILS(send(c, "x", 1, 0), EPIPE);
                FAILS(write(c, "x", 1), EPIPE);
                CHECK(close(a) == 0 && read(c, buffer, 64) == 0 && close(c) == 0);
                FAILS(read(c, buffer, 64), EBADF);

                /* What is no socket, and a socket that is asked for what it has not */
                int file = open("file", O_RDWR | O_CREAT, 0644);
                FAILS(listen(file, 1), ENOTSOCK);
                FAILS(recv(file, buffer, 1, 0), ENOTSOCK);
                FAILS(listen(77, 1), EBADF);
                FAILS(lseek(s, 0, SEEK_CUR), ESPIPE);
                FAILS(pread(s, buffer, 1, 0), ESPIPE);
                FAILS(ftruncate(s, 0), EINVAL);
                CHECK(posix_fadvise(s, 0, 0, POSIX_FADV_WILLNEED) == 0 && posix_fadvise(s, 0, 0, 9) == EINVAL);
                FAILS(fsync(s), EINVAL);
                FAILS(getpeername(s, (struct sockaddr *)&other, &length), ENOTCONN);
                FAILS(socket(AF_INET, 77, 0), EINVAL);
                FAILS(accept4(s, NULL, NULL, 1), EINVAL);
                struct stat status;
                CHECK(fstat(s, &status) == 0 && S_ISSOCK(status.st_mode));
                return 0;
            }
            """,
        ["tcp-without-waiting"] =
            """
            static int refuses(struct sockaddr_in *at)
            {
                int s = socket(AF_INET, SOCK_STREAM, 0), refused = connect(s, (struct sockaddr *)at, sizeof *at) == -1 && errno == ECONNREFUSED;
                close(s);
                return refused;
            }

            int main(void)
            {
                struct sockaddr_in at;
                int error = 1;
                socklen_t length = sizeof error;
                static char block[65536];
                int s = listener(&at, SOCK_NONBLOCK);
                FAILS(accept(s, NULL, NULL), EAGAIN);
                CHECK(polled(s, POLLIN, 0) == 0);

                /* A connection that is made while the program goes on */
                int c = socket(AF_INET, SOCK_STREAM | SOCK_NONBLOCK, 0);
                int made = connect(c, (struct sockaddr *)&at, sizeof at);
                CHECK(made == 0 || errno == EINPROGRESS || made == -1);
                CHECK(polled(c, POLLOUT, 5000) == POLLOUT && getsockopt(c, SOL_SOCKET, SO_ERROR, &error, &length) == 0 && error == 0 && length == 4);
                CHECK(connect(c, (struct sockaddr *)&at, sizeof at) == 0 || errno == EISCONN);
                FAILS(connect(c, (struct sockaddr *)&at, sizeof at), EISCONN);
                FAILS(connect(c, (struct sockaddr *)&at, 8), EISCONN);
                CHECK(polled(s, POLLIN, 5000) == POLLIN);
                int a = accept4(s, NULL, NULL, SOCK_NONBLOCK);
                CHECK(a >= 0 && fcntl(a, F_GETFL) == (O_RDWR | O_NONBLOCK) && fcntl(a, F_GETFD) == 0);

                /* As much as goes in, until the other end takes some of it */
                long sent = fill(c), n;
                CHECK(sent >= 65536);
                CHECK(polled(c, POLLOUT, 0) == 0 && polled(a, POLLIN | POLLOUT, 0) == (POLLIN | POLLOUT));
                for (long got = 0; got < sent; got += n)
                {
                    if ((n = recv(a, block, sizeof block, 0)) < 0) { CHECK(polled(a, POLLIN, 5000) == POLLIN); n = 0; }
                }
                FAILS(recv(a, block, 1, 0), EAGAIN);
                CHECK(polled(c, POLLOUT, 5000) == POLLOUT);

                /* The other end is gone */
                CHECK(close(a) == 0 && polled(c, POLLIN | POLLRDHUP, 5000) == (POLLIN | POLLRDHUP) && recv(c, block, 1, 0) == 0);

                /* Nobody listens */
                CHECK(close(s) == 0);
                SOON(refuses(&at));
                int refused = socket(AF_INET, SOCK_STREAM | SOCK_NONBLOCK, 0);
                if (connect(refused, (struct sockaddr *)&at, sizeof at)) CHECK(polled(refused, POLLOUT, 5000) & (POLLERR | POLLOUT));
                CHECK(getsockopt(refused, SOL_SOCKET, SO_ERROR, &error, &length) == 0 && error == ECONNREFUSED);
                refused = socket(AF_INET, SOCK_STREAM, 0);
                FAILS(connect(refused, (struct sockaddr *)&at, sizeof at), ECONNREFUSED);
                return 0;
            }
            """,
        ["socket-options"] =
            """
            int main(void)
            {
                int s = socket(AF_INET, SOCK_STREAM, 0), u = socket(AF_INET, SOCK_DGRAM, 0), on = 1, value = -1;
                socklen_t length = sizeof value;
                #define GET(s, level, name) (value = -1, length = 4, getsockopt(s, level, name, &value, &length) || length != 4 ? -99 : value)
                #define SET(s, level, name, to) (on = (to), setsockopt(s, level, name, &on, 4))
                CHECK(GET(s, SOL_SOCKET, SO_TYPE) == SOCK_STREAM && GET(u, SOL_SOCKET, SO_TYPE) == SOCK_DGRAM);
                CHECK(GET(s, SOL_SOCKET, SO_REUSEADDR) == 0 && SET(s, SOL_SOCKET, SO_REUSEADDR, 1) == 0 && GET(s, SOL_SOCKET, SO_REUSEADDR) == 1);
                CHECK(SET(s, SOL_SOCKET, SO_KEEPALIVE, 1) == 0 && GET(s, SOL_SOCKET, SO_KEEPALIVE) == 1);
                CHECK(SET(s, IPPROTO_TCP, TCP_NODELAY, 1) == 0 && GET(s, IPPROTO_TCP, TCP_NODELAY) == 1);
                CHECK(SET(s, IPPROTO_TCP, TCP_KEEPIDLE, 77) == 0 && GET(s, IPPROTO_TCP, TCP_KEEPIDLE) == 77);
                CHECK(SET(s, IPPROTO_TCP, TCP_KEEPINTVL, 7) == 0 && GET(s, IPPROTO_TCP, TCP_KEEPINTVL) == 7);
                CHECK(SET(s, IPPROTO_TCP, TCP_KEEPCNT, 3) == 0 && GET(s, IPPROTO_TCP, TCP_KEEPCNT) == 3);
                CHECK(SET(s, SOL_SOCKET, SO_SNDBUF, 65536) == 0 && GET(s, SOL_SOCKET, SO_SNDBUF) >= 65536);
                CHECK(SET(s, SOL_SOCKET, SO_RCVBUF, 65536) == 0 && GET(s, SOL_SOCKET, SO_RCVBUF) >= 65536);
                CHECK(SET(u, SOL_SOCKET, SO_BROADCAST, 1) == 0 && GET(u, SOL_SOCKET, SO_BROADCAST) == 1);
                CHECK(SET(u, IPPROTO_IP, IP_TTL, 33) == 0 && GET(u, IPPROTO_IP, IP_TTL) == 33);
                struct linger linger = { 1, 5 }, is = { 0, 0 };
                length = sizeof is;
                CHECK(setsockopt(s, SOL_SOCKET, SO_LINGER, &linger, sizeof linger) == 0 && getsockopt(s, SOL_SOCKET, SO_LINGER, &is, &length) == 0);
                CHECK(length == sizeof is && is.l_onoff == 1 && is.l_linger == 5);
                struct sockaddr_in at = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
                CHECK(GET(s, SOL_SOCKET, SO_ACCEPTCONN) == 0 && bind(s, (struct sockaddr *)&at, sizeof at) == 0 && listen(s, 1) == 0);
                CHECK(GET(s, SOL_SOCKET, SO_ACCEPTCONN) == 1);
                FAILS(SET(s, SOL_SOCKET, 9999, 1), ENOPROTOOPT);
                FAILS(getsockopt(s, SOL_SOCKET, 9999, &value, &length), ENOPROTOOPT);
                FAILS(setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &on, -1), EINVAL);

                /* Less room than the value takes */
                length = 1, value = 0;
                CHECK(getsockopt(u, SOL_SOCKET, SO_TYPE, &value, &length) == 0 && length == 1 && value == SOCK_DGRAM);

                /* More room than there is anywhere */
                length = INT32_MAX, value = 0;
                CHECK(getsockopt(u, SOL_SOCKET, SO_TYPE, &value, &length) == 0 && length == 4 && value == SOCK_DGRAM);
                return 0;
            }
            """,
        ["udp"] =
            """
            int main(void)
            {
                struct sockaddr_in one = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) }, two = one, from;
                socklen_t length = sizeof one;
                char buffer[64], other[64];
                int a = socket(AF_INET, SOCK_DGRAM, 0), b = socket(AF_INET, SOCK_DGRAM | SOCK_NONBLOCK, 0);
                CHECK(bind(a, (struct sockaddr *)&one, sizeof one) == 0 && getsockname(a, (struct sockaddr *)&one, &length) == 0);
                CHECK(bind(b, (struct sockaddr *)&two, sizeof two) == 0 && getsockname(b, (struct sockaddr *)&two, &length) == 0);
                FAILS(recv(b, buffer, 64, 0), EAGAIN);
                FAILS(send(a, "x", 1, 0), EDESTADDRREQ);

                /* An address is given with its length: with room for any other is as good, and with less than its own is not */
                struct sockaddr_storage any = { 0 };
                memcpy(&any, &two, sizeof two);
                CHECK(sendto(a, "any", 3, 0, (struct sockaddr *)&any, sizeof any) == 3 && polled(b, POLLIN, 5000) == POLLIN && recv(b, buffer, 64, 0) == 3);
                FAILS(sendto(a, "x", 1, 0, (struct sockaddr *)&two, 8), EINVAL);
                FAILS(connect(a, (struct sockaddr *)&two, 8), EINVAL);
                int other_one = socket(AF_INET, SOCK_DGRAM, 0);
                FAILS(bind(other_one, (struct sockaddr *)&one, 8), EINVAL);
                any.ss_family = AF_INET6;
                FAILS(bind(other_one, (struct sockaddr *)&any, sizeof(struct sockaddr_in6)), EAFNOSUPPORT);
                FAILS(connect(other_one, (struct sockaddr *)&any, sizeof(struct sockaddr_in6)), EAFNOSUPPORT);
                close(other_one);

                /* Each message is one, and what there is no room for is gone */
                CHECK(sendto(a, "first", 5, 0, (struct sockaddr *)&two, sizeof two) == 5 && sendto(a, "", 0, 0, (struct sockaddr *)&two, sizeof two) == 0);
                CHECK(sendto(a, "third", 5, 0, (struct sockaddr *)&two, sizeof two) == 5);
                CHECK(polled(b, POLLIN, 5000) == POLLIN && recvfrom(b, buffer, 3, 0, (struct sockaddr *)&from, &length) == 3 && !memcmp(buffer, "fir", 3));
                CHECK(length == sizeof from && from.sin_family == AF_INET && from.sin_port == one.sin_port && from.sin_addr.s_addr == one.sin_addr.s_addr);
                CHECK(polled(b, POLLIN, 5000) == POLLIN && recv(b, buffer, 64, 0) == 0);
                CHECK(polled(b, POLLIN, 5000) == POLLIN && recv(b, buffer, 64, 0) == 5 && !memcmp(buffer, "third", 5));

                /* In parts, with an address and with flags */
                struct iovec out[2] = { { "in ", 3 }, { "parts", 5 } }, in[2] = { { buffer, 2 }, { other, 4 } };
                struct msghdr message = { .msg_name = &two, .msg_namelen = sizeof two, .msg_iov = out, .msg_iovlen = 2 };
                CHECK(sendmsg(a, &message, 0) == 8);
                memset(&from, 0, sizeof from);
                message = (struct msghdr){ .msg_name = &from, .msg_namelen = sizeof from, .msg_iov = in, .msg_iovlen = 2 };
                CHECK(polled(b, POLLIN, 5000) == POLLIN && recvmsg(b, &message, 0) == 6 && !memcmp(buffer, "in", 2) && !memcmp(other, " par", 4));
                CHECK(message.msg_flags == MSG_TRUNC && message.msg_namelen == sizeof from && from.sin_port == one.sin_port);

                /* Several at once (which are there a moment after they were sent) */
                CHECK(connect(a, (struct sockaddr *)&two, sizeof two) == 0 && send(a, "1", 1, 0) == 1 && send(a, "22", 2, 0) == 2);
                CHECK(polled(b, POLLIN, 5000) == POLLIN && usleep(20000) == 0);
                struct mmsghdr several[3] = { { { .msg_iov = &in[0], .msg_iovlen = 1 } }, { { .msg_iov = &in[1], .msg_iovlen = 1 } }, { { .msg_iov = &in[1], .msg_iovlen = 1 } } };
                CHECK(recvmmsg(b, several, 3, 0, NULL) == 2 && several[0].msg_len == 1 && several[1].msg_len == 2 && buffer[0] == '1' && !memcmp(other, "22", 2));
                CHECK(sendmmsg(a, (struct mmsghdr[2]){ { { .msg_iov = &out[0], .msg_iovlen = 1 } }, { { .msg_iov = &out[1], .msg_iovlen = 1 } } }, 2, 0) == 2);
                CHECK(polled(b, POLLIN, 5000) == POLLIN && recv(b, buffer, 64, 0) == 3);
                CHECK(polled(b, POLLIN, 5000) == POLLIN && recv(b, buffer, 64, 0) == 5);

                /* That nobody is there is told to who sends to one alone, where the network tells it */
                CHECK(close(b) == 0 && send(a, "lost", 4, 0) == 4);
                if (polled(a, POLLIN, 300)) FAILS(recv(a, buffer, 64, MSG_DONTWAIT), ECONNREFUSED);
                return 0;
            }
            """,
        ["ipv6"] =
            """
            int main(void)
            {
                /* (for the loopback alone, so that no firewall asks) */
                struct sockaddr_in6 at = { .sin6_family = AF_INET6 }, from;
                CHECK(inet_pton(AF_INET6, "::ffff:127.0.0.1", &at.sin6_addr) == 1);
                socklen_t length = sizeof at;
                int off = 0, s = socket(AF_INET6, SOCK_STREAM, 0);
                if (s < 0 && errno == EAFNOSUPPORT) return 0;
                CHECK(setsockopt(s, IPPROTO_IPV6, IPV6_V6ONLY, &off, sizeof off) == 0);
                if (bind(s, (struct sockaddr *)&at, sizeof at) && errno == EADDRNOTAVAIL) return 0;
                CHECK(listen(s, 5) == 0 && getsockname(s, (struct sockaddr *)&at, &length) == 0 && length == sizeof at && at.sin6_family == AF_INET6);

                /* One of the older addresses, which this one sees as one of its own */
                struct sockaddr_in to = { .sin_family = AF_INET, .sin_port = at.sin6_port, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
                int c = socket(AF_INET, SOCK_STREAM, 0), a;
                CHECK(connect(c, (struct sockaddr *)&to, sizeof to) == 0 && (a = accept(s, (struct sockaddr *)&from, &length)) >= 0);
                CHECK(from.sin6_family == AF_INET6 && IN6_IS_ADDR_V4MAPPED(&from.sin6_addr) && from.sin6_addr.s6_addr[12] == 127);
                return 0;
            }
            """,
        ["unix"] =
            """
            int main(void)
            {
                struct sockaddr_un at = { AF_UNIX, "directory/socket" }, name;
                socklen_t length = sizeof name;
                struct stat status;
                char buffer[64];
                CHECK(mkdir("directory", 0755) == 0);
                int s = socket(AF_UNIX, SOCK_STREAM, 0), c = socket(AF_UNIX, SOCK_STREAM, 0);
                FAILS(connect(c, (struct sockaddr *)&at, sizeof at), ENOENT);
                CHECK(bind(s, (struct sockaddr *)&at, sizeof at) == 0);
                FAILS(connect(c, (struct sockaddr *)&at, sizeof at), ECONNREFUSED);
                CHECK(listen(s, 5) == 0 && stat("directory/socket", &status) == 0 && S_ISSOCK(status.st_mode));
                CHECK(chdir("directory") == 0);
                strcpy(at.sun_path, "socket");
                CHECK(connect(c, (struct sockaddr *)&at, offsetof(struct sockaddr_un, sun_path) + 6) == 0);
                int a = accept(s, (struct sockaddr *)&name, &length);
                CHECK(a >= 0 && name.sun_family == AF_UNIX && length == sizeof(sa_family_t));

                /* By the words that it was bound with */
                length = sizeof name;
                CHECK(getsockname(a, (struct sockaddr *)&name, &length) == 0 && !strcmp(name.sun_path, "directory/socket") && length == 2 + 17);
                length = 2 + 3;
                memset(&name, 'x', sizeof name);
                CHECK(getsockname(s, (struct sockaddr *)&name, &length) == 0 && !memcmp(name.sun_path, "dirx", 4) && length == 2 + 17);
                CHECK(write(c, "text", 4) == 4 && read(a, buffer, 64) == 4 && close(c) == 0 && read(a, buffer, 64) == 0);

                /* The name is a file's */
                int again = socket(AF_UNIX, SOCK_STREAM, 0);
                FAILS(bind(again, (struct sockaddr *)&at, sizeof at), EADDRINUSE);
                CHECK(unlink("socket") == 0 && umask(077) >= 0 && bind(again, (struct sockaddr *)&at, sizeof at) == 0);
                CHECK(stat("socket", &status) == 0 && S_ISSOCK(status.st_mode));
                #ifndef WINDOWS
                CHECK((status.st_mode & 0777) == 0700);
                #endif
                FAILS(open("socket", O_RDWR), ENXIO);
                DIR *entries = opendir(".");
                for (struct dirent *entry; (entry = readdir(entries));) CHECK(entry->d_type == (entry->d_name[0] == '.' ? DT_DIR : DT_SOCK));

                /* Ends without a name */
                int pair[2];
                CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_NONBLOCK, 0, pair) == 0 && write(pair[0], "ab", 2) == 2 && read(pair[1], buffer, 64) == 2);
                FAILS(read(pair[1], buffer, 64), EAGAIN);
                length = sizeof name;
                CHECK(getpeername(pair[0], (struct sockaddr *)&name, &length) == 0 && length == 2 && close(pair[0]) == 0);
                SOON(polled(pair[1], POLLIN, 0) == (POLLIN | POLLHUP));
                CHECK(read(pair[1], buffer, 64) == 0);
                return 0;
            }
            """,
        ["unix-messages"] =
            """
            int main(void)
            {
                struct sockaddr_un at = { AF_UNIX, "one" }, to = { AF_UNIX, "two" }, name, hidden = { AF_UNIX, "\0rilica-nobody" };
                socklen_t length = sizeof name;
                static char large[100000], buffer[100000];
                int one = socket(AF_UNIX, SOCK_DGRAM, 0), two = socket(AF_UNIX, SOCK_DGRAM, 0);
                #ifdef WINDOWS
                CHECK(one == -1 && two == -1);
                FAILS(socket(AF_UNIX, SOCK_DGRAM, 0), ESOCKTNOSUPPORT);
                #else
                /* Messages, whose sender has a name */
                CHECK(bind(one, (struct sockaddr *)&at, sizeof at) == 0);
                FAILS(sendto(one, "message", 7, 0, (struct sockaddr *)&to, sizeof to), ENOENT);
                CHECK(bind(two, (struct sockaddr *)&to, sizeof to) == 0 && sendto(one, "message", 7, 0, (struct sockaddr *)&to, sizeof to) == 7);
                CHECK(recvfrom(two, buffer, 64, 0, (struct sockaddr *)&name, &length) == 7 && !memcmp(buffer, "message", 7));
                char *last = strrchr(name.sun_path, '/');
                CHECK(name.sun_family == AF_UNIX && !strcmp(last ? last + 1 : name.sun_path, "one"));
                CHECK(sendto(one, large, sizeof large, 0, (struct sockaddr *)&to, sizeof to) == sizeof large && recv(two, buffer, sizeof buffer, 0) == sizeof buffer);
                #endif

                /* A name that no file has, which Linux may choose, and other systems have not */
                int chosen = socket(AF_UNIX, SOCK_STREAM, 0);
                FAILS(connect(chosen, (struct sockaddr *)&hidden, sizeof hidden), ECONNREFUSED);
                #ifdef NOT_LINUX
                FAILS(bind(chosen, (struct sockaddr *)&hidden, sizeof hidden), EADDRNOTAVAIL);
                FAILS(bind(chosen, (struct sockaddr *)&hidden, sizeof(sa_family_t)), EADDRNOTAVAIL);
                #else
                chosen = socket(AF_UNIX, SOCK_DGRAM, 0);
                length = sizeof name;
                CHECK(bind(chosen, (struct sockaddr *)&at, sizeof(sa_family_t)) == 0 && getsockname(chosen, (struct sockaddr *)&name, &length) == 0);
                CHECK(length == 2 + 6 && name.sun_path[0] == 0 && sendto(one, "to it", 5, 0, (struct sockaddr *)&name, length) == 5 && recv(chosen, buffer, 64, 0) == 5);
                #endif
                return 0;
            }
            """,
        ["eventfd"] =
            """
            int main(void)
            {
                uint64_t value = 0, small[1];
                eventfd_t got;
                int e = eventfd(3, EFD_NONBLOCK | EFD_CLOEXEC);
                CHECK(e >= 0 && fcntl(e, F_GETFD) == FD_CLOEXEC && fcntl(e, F_GETFL) == (O_RDWR | O_NONBLOCK) && polled(e, POLLIN | POLLOUT, 0) == (POLLIN | POLLOUT));
                CHECK(read(e, &value, 8) == 8 && value == 3);
                FAILS(read(e, &value, 8), EAGAIN);
                CHECK(polled(e, POLLIN | POLLOUT, 0) == POLLOUT && eventfd_write(e, 2) == 0 && eventfd_write(e, 5) == 0 && eventfd_read(e, &got) == 0 && got == 7);

                /* What is no number of 8 bytes, and what does not fit any more */
                FAILS(read(e, small, 4), EINVAL);
                FAILS(write(e, small, 4), EINVAL);
                value = UINT64_MAX;
                FAILS(write(e, &value, 8), EINVAL);
                value = UINT64_MAX - 1;
                CHECK(write(e, &value, 8) == 8 && polled(e, POLLIN | POLLOUT, 0) == POLLIN);
                value = 1;
                FAILS(write(e, &value, 8), EAGAIN);

                /* One at a time, and in more than one buffer */
                int s = eventfd(2, EFD_SEMAPHORE);
                CHECK(eventfd_read(s, &got) == 0 && got == 1 && read(s, &value, 8) == 8 && value == 1 && polled(s, POLLIN, 0) == 0);
                struct iovec one = { &value, 8 };
                value = 4;
                CHECK(writev(s, &one, 1) == 8 && readv(s, &one, 1) == 8 && value == 1);

                /* The same counter by another descriptor */
                int d = dup(e);
                CHECK(eventfd_read(d, &got) == 0 && got == UINT64_MAX - 1 && close(e) == 0 && eventfd_write(d, 1) == 0 && polled(d, POLLIN, 0) == POLLIN);
                FAILS(eventfd(0, 0x100), EINVAL);
                return 0;
            }
            """,
        ["timerfd"] =
            """
            #include <sys/timerfd.h>
            static struct itimerspec none, is;
            static struct itimerspec in(int first, int interval) { return (struct itimerspec){ { 0, interval * 1000000 }, { 0, first * 1000000 } }; }
            static long long nanoseconds(struct timespec time) { return time.tv_sec * 1000000000LL + time.tv_nsec; }
            static struct timespec after(int clock, int time)
            {
                struct timespec now;
                clock_gettime(clock, &now);
                long long then = nanoseconds(now) + time * 1000000LL;
                return (struct timespec){ then / 1000000000, then % 1000000000 };
            }

            int main(void)
            {
                uint64_t count = 0;
                int t = timerfd_create(CLOCK_MONOTONIC, TFD_NONBLOCK | TFD_CLOEXEC);
                CHECK(t >= 0 && fcntl(t, F_GETFD) == FD_CLOEXEC && fcntl(t, F_GETFL) == (O_RDWR | O_NONBLOCK) && polled(t, POLLIN | POLLOUT, 0) == 0);
                CHECK(timerfd_gettime(t, &is) == 0 && !memcmp(&is, &none, sizeof is));
                FAILS(read(t, &count, 8), EAGAIN);

                /* Once, and not before its time */
                struct itimerspec once = in(50, 0), often = in(1, 2);
                long long before = milliseconds();
                CHECK(timerfd_settime(t, 0, &once, &is) == 0 && !memcmp(&is, &none, sizeof is));
                CHECK(timerfd_gettime(t, &is) == 0 && nanoseconds(is.it_value) <= 50000000 && nanoseconds(is.it_interval) == 0);
                CHECK(polled(t, POLLIN, 10000) == POLLIN && milliseconds() - before >= 50);
                FAILS(read(t, &count, 4), EINVAL);
                CHECK(read(t, &count, 8) == 8 && count == 1 && polled(t, POLLIN, 0) == 0);
                CHECK(timerfd_gettime(t, &is) == 0 && !memcmp(&is, &none, sizeof is));

                /* As soon as its time is over, also for who does not wait (a busy machine may be late once) */
                int seen = 0;
                for (int i = 0; i < 10 && !seen; i++) {
                    struct itimerspec soon = in(1, 500);
                    CHECK(timerfd_settime(t, 0, &soon, NULL) == 0);
                    for (struct timespec end = after(CLOCK_MONOTONIC, 1), now = { 0, 0 }; nanoseconds(now) <= nanoseconds(end) + 50000;) clock_gettime(CLOCK_MONOTONIC, &now);
                    seen = polled(t, POLLIN, 0) == POLLIN && read(t, &count, 8) == 8 && count == 1;
                }
                CHECK(seen);

                /* Again and again, counted until somebody reads */
                CHECK(timerfd_settime(t, 0, &often, NULL) == 0 && usleep(30000) == 0 && read(t, &count, 8) == 8 && count >= 15);
                CHECK(polled(t, POLLIN, 10000) == POLLIN && timerfd_gettime(t, &is) == 0);
                CHECK(nanoseconds(is.it_interval) == 2000000 && nanoseconds(is.it_value) <= 2000000);
                CHECK(timerfd_settime(t, 0, &none, &is) == 0 && nanoseconds(is.it_interval) == 2000000 && polled(t, POLLIN, 0) == 0);
                FAILS(read(t, &count, 8), EAGAIN);

                /* By the clock of the day, for one who waits in read */
                int day = timerfd_create(CLOCK_REALTIME, 0);
                struct itimerspec then = { { 0, 0 }, after(CLOCK_REALTIME, 30) };
                CHECK(timerfd_settime(day, TFD_TIMER_ABSTIME | TFD_TIMER_CANCEL_ON_SET, &then, NULL) == 0 && read(day, &count, 8) == 8 && count == 1);
                CHECK(nanoseconds(after(CLOCK_REALTIME, 1)) >= nanoseconds(then.it_value));
                CHECK(timerfd_settime(day, 0, &once, NULL) == 0 && read(day, &count, 8) == 8 && count == 1);

                /* A time that is over, from which on it would have gone off */
                then = in(0, 10);
                then.it_value = after(CLOCK_MONOTONIC, -60);
                CHECK(timerfd_settime(t, TFD_TIMER_ABSTIME, &then, NULL) == 0 && polled(t, POLLIN, 10000) == POLLIN && read(t, &count, 8) == 8 && count >= 7);

                /* One that nobody lives to see */
                then = (struct itimerspec){ { 0, 0 }, { INT64_MAX, 0 } };
                CHECK(timerfd_settime(t, 0, &then, NULL) == 0 && timerfd_gettime(t, &is) == 0 && is.it_value.tv_sec > 1000000000 && polled(t, POLLIN, 0) == 0);

                /* An epoll tells of it anew when it was read from and goes off again. By another descriptor it is the same one */
                struct epoll_event event = { .events = EPOLLIN | EPOLLET }, got[2];
                int e = epoll_create1(0), d = dup(t);
                often = in(5, 5);
                CHECK(epoll_ctl(e, EPOLL_CTL_ADD, t, &event) == 0 && epoll_wait(e, got, 2, 0) == 0 && timerfd_settime(d, 0, &often, NULL) == 0);
                CHECK(epoll_wait(e, got, 2, 10000) == 1 && got[0].events == EPOLLIN && epoll_wait(e, got, 2, 40) == 0);
                CHECK(read(d, &count, 8) == 8 && count >= 8 && epoll_wait(e, got, 2, 10000) == 1);
                CHECK(close(t) == 0 && polled(d, POLLIN, 10000) == POLLIN && close(e) == 0);

                FAILS(write(d, &count, 8), EINVAL);
                FAILS(timerfd_create(CLOCK_PROCESS_CPUTIME_ID, 0), EINVAL);
                FAILS(timerfd_create(CLOCK_MONOTONIC, 1), EINVAL);
                FAILS(timerfd_settime(d, 8, &once, NULL), EINVAL);
                FAILS(timerfd_settime(e, 0, &once, NULL), EBADF);
                FAILS(timerfd_gettime(eventfd(0, 0), &is), EINVAL);
                once.it_value.tv_nsec = 1000000000;
                FAILS(timerfd_settime(d, 0, &once, NULL), EINVAL);
                once.it_value = (struct timespec){ -1, 0 };
                FAILS(timerfd_settime(d, 0, &once, NULL), EINVAL);
                return 0;
            }
            """,
        [FileWatcher] =
            """
            #include <sys/inotify.h>
            /* What has come, each as what was done and the name that it is about */
            static char *come(int watcher)
            {
                static char bytes[4096], text[4096];
                char *to = text;
                uint32_t cookie = 0;
                *to = 0;
                for (long n = read(watcher, bytes, sizeof bytes), at = 0; at < n;) {
                    struct inotify_event *event = (struct inotify_event *)(bytes + at);
                    to += sprintf(to, "%x:%s ", event->mask, event->len ? event->name : "");
                    if ((event->mask & IN_MOVED_TO) && event->cookie != cookie) to += sprintf(to, "(of another) ");
                    cookie = event->cookie;
                    at += sizeof *event + event->len;
                }
                return text;
            }

            int main(void)
            {
                char small[4];
                int count = 0, w = inotify_init1(IN_NONBLOCK | IN_CLOEXEC);
                CHECK(w >= 0 && fcntl(w, F_GETFD) == FD_CLOEXEC && fcntl(w, F_GETFL) == O_NONBLOCK && polled(w, POLLIN, 0) == 0);
                CHECK(mkdir("watched", 0700) == 0);
                int d = inotify_add_watch(w, "watched", IN_CREATE | IN_CLOSE_WRITE | IN_DELETE | IN_MOVE);
                CHECK(d > 0 && inotify_add_watch(w, "watched/", IN_CREATE | IN_CLOSE_WRITE | IN_DELETE | IN_MOVE) == d);
                FAILS(read(w, small, 4), EAGAIN);

                int f = open("watched/one", O_WRONLY | O_CREAT, 0600);
                CHECK(f >= 0 && write(f, "text", 4) == 4 && close(f) == 0 && polled(w, POLLIN, 10000) == POLLIN && ioctl(w, FIONREAD, &count) == 0 && count >= 32);
                /* (a process that another test is just starting has the file open too until it is another program, and the word of its end comes only then) */
                for (int i = 0; i < 10000 && count < 64; i++) { usleep(1000); ioctl(w, FIONREAD, &count); }
                FAILS(read(w, small, 4), EINVAL);
                CHECK(rename("watched/one", "watched/two") == 0 && unlink("watched/two") == 0);
                CHECK(!strcmp(come(w), "100:one 8:one 40:one 80:two 200:two "));

                /* A file, which an epoll waits for, and one that it is no more */
                struct epoll_event event = { .events = EPOLLIN | EPOLLET }, got[2];
                int e = epoll_create1(0), file = open("file", O_RDWR | O_CREAT, 0600), m = inotify_add_watch(w, "file", IN_MODIFY);
                CHECK(m > 0 && m != d && epoll_ctl(e, EPOLL_CTL_ADD, w, &event) == 0 && epoll_wait(e, got, 2, 0) == 0);
                CHECK(write(file, "text", 4) == 4 && epoll_wait(e, got, 2, 10000) == 1 && got[0].events == EPOLLIN && !strcmp(come(w), "2: "));
                CHECK(ftruncate(file, 1) == 0 && epoll_wait(e, got, 2, 10000) == 1 && !strcmp(come(w), "2: "));
                CHECK(inotify_rm_watch(w, m) == 0 && write(file, "text", 4) == 4 && !strcmp(come(w), "8000: "));
                FAILS(inotify_rm_watch(w, m), EINVAL);
                CHECK(rmdir("watched") == 0 && !strcmp(come(w), "8000: "));

                /* A link itself, where that is asked for */
                CHECK(symlink("nowhere", "link") == 0 && inotify_add_watch(w, "link", IN_ATTRIB | IN_DONT_FOLLOW) > 0);
                FAILS(inotify_add_watch(w, "link", IN_ATTRIB), ENOENT);
                CHECK(mkdir("place", 0700) == 0 && symlink("place", "way") == 0 && inotify_add_watch(w, "way/", IN_ATTRIB | IN_DONT_FOLLOW | IN_ONLYDIR) > 0);
                FAILS(inotify_add_watch(w, "way", IN_ATTRIB | IN_DONT_FOLLOW | IN_ONLYDIR), ENOTDIR);
                FAILS(inotify_add_watch(w, "file", IN_ATTRIB | IN_ONLYDIR), ENOTDIR);
                FAILS(inotify_add_watch(w, "file", 0), EINVAL);
                FAILS(inotify_add_watch(e, "file", IN_ATTRIB), EINVAL);
                FAILS(inotify_add_watch(-1, "file", IN_ATTRIB), EBADF);
                FAILS(inotify_init1(1), EINVAL);
                FAILS(write(w, "text", 4), EBADF);
                return 0;
            }
            """,
        ["pipe"] =
            """
            int main(void)
            {
                int p[2], q[2], waiting;
                static char block[65536];
                struct stat status;
                signal(SIGPIPE, SIG_IGN);
                CHECK(pipe(p) == 0 && fcntl(p[0], F_GETFL) == O_RDONLY && fcntl(p[1], F_GETFL) == O_WRONLY && fstat(p[0], &status) == 0 && S_ISFIFO(status.st_mode));
                CHECK(write(p[1], "hello", 5) == 5 && ioctl(p[0], FIONREAD, &waiting) == 0 && waiting == 5 && polled(p[0], POLLIN, 0) == POLLIN);
                CHECK(read(p[0], block, 3) == 3 && read(p[0], block + 3, 10) == 2 && !memcmp(block, "hello", 5) && polled(p[0], POLLIN, 0) == 0);
                FAILS(write(p[0], "x", 1), EBADF);
                FAILS(read(p[1], block, 1), EBADF);
                FAILS(lseek(p[0], 0, SEEK_CUR), ESPIPE);
                CHECK(posix_fadvise(p[0], 0, 0, POSIX_FADV_SEQUENTIAL) == ESPIPE);

                /* The end of what is written comes with the last descriptor of that end */
                int d = dup(p[1]);
                CHECK(write(p[1], "a", 1) == 1 && close(p[1]) == 0 && read(p[0], block, 9) == 1 && write(d, "b", 1) == 1 && close(d) == 0);
                CHECK(read(p[0], block, 9) == 1 && block[0] == 'b');
                SOON(polled(p[0], POLLIN, 0) == POLLHUP);
                CHECK(read(p[0], block, 9) == 0);

                /* Without waiting */
                CHECK(pipe2(q, O_NONBLOCK | O_CLOEXEC) == 0 && fcntl(q[0], F_GETFD) == FD_CLOEXEC && fcntl(q[1], F_GETFL) == (O_WRONLY | O_NONBLOCK));
                FAILS(read(q[0], block, 1), EAGAIN);
                long written = 0, n;
                while ((n = write(q[1], block, sizeof block)) > 0) written += n;
                CHECK(written >= 4096);
                FAILS(write(q[1], block, sizeof block), EAGAIN);
                CHECK(polled(q[1], POLLOUT, 0) == 0);
                while ((n = read(q[0], block, sizeof block)) > 0) written -= n;
                CHECK(written == 0 && polled(q[1], POLLOUT, 0) == POLLOUT);

                /* Nobody reads */
                CHECK(close(q[0]) == 0);
                SOON(polled(q[1], POLLOUT, 0) & POLLERR);
                FAILS(write(q[1], "x", 1), EPIPE);
                return 0;
            }
            """,
        ["poll"] =
            """
            int main(void)
            {
                int p[2], file = open("file", O_RDWR | O_CREAT, 0644);
                CHECK(pipe(p) == 0);
                struct pollfd all[5] = { { p[0], POLLIN, 9 }, { -1, POLLIN, 9 }, { 99, POLLIN, 9 }, { file, POLLIN | POLLOUT, 9 }, { p[1], POLLIN | POLLOUT, 9 } };
                CHECK(poll(all, 5, -1) == 3 && !all[0].revents && !all[1].revents && all[2].revents == POLLNVAL && all[3].revents == (POLLIN | POLLOUT) && all[4].revents == POLLOUT);
                CHECK(poll(&all[1], 1, 0) == 0 && poll(all, 0, 0) == 0);

                /* As long as it is told, and no shorter */
                long long before = milliseconds();
                CHECK(poll(all, 2, 60) == 0 && milliseconds() - before >= 59 && milliseconds() - before < 5000);
                before = milliseconds();
                CHECK(poll(NULL, 0, 30) == 0 && milliseconds() - before >= 29);
                struct timespec time = { 0, 30000000 }, wrong = { 0, 1000000000 };
                before = milliseconds();
                CHECK(ppoll(all, 1, &time, NULL) == 0 && milliseconds() - before >= 29);
                FAILS(ppoll(all, 1, &wrong, NULL), EINVAL);
                CHECK(write(p[1], "x", 1) == 1 && poll(all, 1, -1) == 1 && all[0].revents == POLLIN);
                return 0;
            }
            """,
        ["select"] =
            """
            int main(void)
            {
                int p[2], file = open("file", O_RDWR | O_CREAT, 0644);
                fd_set in, out, other;
                struct timeval time = { 0, 30000 };
                CHECK(pipe(p) == 0);
                #define SETS() do { FD_ZERO(&in); FD_ZERO(&out); FD_ZERO(&other); FD_SET(p[0], &in); FD_SET(p[1], &out); FD_SET(p[0], &other); } while (0)
                SETS();
                CHECK(select(p[1] + 1, &in, &out, &other, NULL) == 1 && !FD_ISSET(p[0], &in) && FD_ISSET(p[1], &out) && !FD_ISSET(p[0], &other));
                CHECK(write(p[1], "x", 1) == 1);
                SETS();
                FD_SET(file, &in);
                FD_SET(file, &out);
                CHECK(select(FD_SETSIZE, &in, &out, NULL, &time) == 4 && FD_ISSET(p[0], &in) && FD_ISSET(p[1], &out) && FD_ISSET(file, &in) && FD_ISSET(file, &out));

                /* Not one that is not looked at, and one that is not open */
                char c;
                CHECK(read(p[0], &c, 1) == 1);
                SETS();
                long long before = milliseconds();
                CHECK(select(p[0] + 1, &in, &out, NULL, &time) == 0 && !FD_ISSET(p[0], &in) && milliseconds() - before >= 29);
                before = milliseconds();
                time = (struct timeval){ 0, 30000 };
                CHECK(select(0, NULL, NULL, NULL, &time) == 0 && milliseconds() - before >= 29);
                SETS();
                FD_SET(60, &in);
                FAILS(select(61, &in, NULL, NULL, NULL), EBADF);
                CHECK(close(file) == 0 && dup2(p[0], 40) == 40);
                SETS();
                FD_SET(file, &in);
                FAILS(select(64, &in, NULL, NULL, &time), EBADF);

                /* The end is something to read */
                CHECK(close(p[1]) == 0);
                FD_ZERO(&in);
                FD_SET(40, &in);
                CHECK(select(41, &in, NULL, NULL, NULL) == 1 && FD_ISSET(40, &in));
                return 0;
            }
            """,
        ["epoll"] =
            """
            static int change(int e, int operation, int fd, uint32_t events, uint64_t data)
            {
                struct epoll_event event = { .events = events, .data.u64 = data };
                return epoll_ctl(e, operation, fd, &event);
            }

            int main(void)
            {
                struct epoll_event got[4];
                char c[8];
                int e = epoll_create1(EPOLL_CLOEXEC), p[2], q[2], file = open("file", O_RDWR | O_CREAT, 0644);
                CHECK(e >= 0 && fcntl(e, F_GETFD) == FD_CLOEXEC && pipe(p) == 0 && socketpair(AF_UNIX, SOCK_STREAM, 0, q) == 0);
                CHECK(epoll_wait(e, got, 4, 0) == 0);

                /* What it is not to watch */
                FAILS(change(e, EPOLL_CTL_ADD, file, EPOLLIN, 0), EPERM);
                FAILS(change(e, EPOLL_CTL_ADD, 99, EPOLLIN, 0), EBADF);
                FAILS(change(99, EPOLL_CTL_ADD, p[0], EPOLLIN, 0), EBADF);
                FAILS(change(p[0], EPOLL_CTL_ADD, p[1], EPOLLIN, 0), EINVAL);
                FAILS(change(e, EPOLL_CTL_ADD, e, EPOLLIN, 0), EINVAL);
                FAILS(change(e, EPOLL_CTL_MOD, p[0], EPOLLIN, 0), ENOENT);
                FAILS(epoll_ctl(e, EPOLL_CTL_DEL, p[0], NULL), ENOENT);
                FAILS(epoll_wait(e, got, 0, 0), EINVAL);
                FAILS(epoll_wait(file, got, 4, 0), EINVAL);

                /* As long as there is something, each time */
                CHECK(change(e, EPOLL_CTL_ADD, p[0], EPOLLIN, 0x123456789abcdef0) == 0);
                FAILS(change(e, EPOLL_CTL_ADD, p[0], EPOLLIN, 0), EEXIST);
                long long before = milliseconds();
                CHECK(epoll_wait(e, got, 4, 40) == 0 && milliseconds() - before >= 39 && milliseconds() - before < 5000);
                CHECK(write(p[1], "ab", 2) == 2);
                for (int i = 0; i < 3; i++) CHECK(epoll_wait(e, got, 4, -1) == 1 && got[0].events == EPOLLIN && got[0].data.u64 == 0x123456789abcdef0);

                /* Several, and no more than there is room for */
                CHECK(change(e, EPOLL_CTL_ADD, q[0], EPOLLIN | EPOLLOUT, 2) == 0 && change(e, EPOLL_CTL_ADD, p[1], EPOLLOUT, 3) == 0);
                int n = epoll_wait(e, got, 4, 0), seen = 0;
                for (int i = 0; i < n; i++) seen |= got[i].data.u64 == 2 && got[i].events == EPOLLOUT ? 1 : got[i].data.u64 == 3 && got[i].events == EPOLLOUT ? 2 : got[i].data.u64 > 3 ? 4 : 8;
                CHECK(n == 3 && seen == 7);
                CHECK(epoll_wait(e, got, 2, 0) == 2);
                CHECK(change(e, EPOLL_CTL_MOD, q[0], EPOLLIN, 4) == 0 && epoll_ctl(e, EPOLL_CTL_DEL, p[1], NULL) == 0 && epoll_wait(e, got, 4, 0) == 1);

                /* It is something to wait for itself */
                int outer = epoll_create(1);
                CHECK(change(outer, EPOLL_CTL_ADD, e, EPOLLIN, 7) == 0 && epoll_wait(outer, got, 4, 0) == 1 && got[0].data.u64 == 7 && polled(e, POLLIN, 0) == POLLIN);
                CHECK(read(p[0], c, 8) == 2 && epoll_wait(outer, got, 4, 0) == 0 && polled(e, POLLIN, 0) == 0);

                /* The other end closes its half, and then all of it */
                CHECK(change(e, EPOLL_CTL_MOD, q[0], EPOLLIN | EPOLLRDHUP, 4) == 0 && shutdown(q[1], SHUT_WR) == 0);
                CHECK(epoll_wait(e, got, 4, 1000) == 1 && got[0].data.u64 == 4 && got[0].events == (EPOLLIN | EPOLLRDHUP));

                /* What is closed is watched no more */
                CHECK(close(q[0]) == 0);
                SOON(epoll_wait(e, got, 4, 0) == 0);
                CHECK(write(p[1], "c", 1) == 1 && epoll_wait(e, got, 4, 0) == 1 && close(p[0]) == 0 && close(p[1]) == 0);
                SOON(epoll_wait(e, got, 4, 0) == 0);
                CHECK(close(e) == 0);
                FAILS(epoll_wait(e, got, 4, 0), EBADF);
                return 0;
            }
            """,
        ["epoll-once"] =
            """
            int main(void)
            {
                struct epoll_event got[4], event = { .events = EPOLLIN | EPOLLOUT | EPOLLET | EPOLLRDHUP, .data.fd = 1 };
                char c[70000];
                int e = epoll_create1(0), ends[2], n = eventfd(0, EFD_NONBLOCK);
                CHECK(connection(ends) == 0 && fcntl(ends[0], F_SETFL, O_NONBLOCK) == 0 && epoll_ctl(e, EPOLL_CTL_ADD, ends[0], &event) == 0);

                /* Each thing that comes, once */
                CHECK(epoll_wait(e, got, 4, 1000) == 1 && got[0].events == EPOLLOUT && epoll_wait(e, got, 4, 0) == 0);
                CHECK(write(ends[1], "ab", 2) == 2 && epoll_wait(e, got, 4, 1000) == 1 && got[0].events == (EPOLLIN | EPOLLOUT) && epoll_wait(e, got, 4, 20) == 0);
                CHECK(read(ends[0], c, 8) == 2);
                FAILS(read(ends[0], c, 8), EAGAIN);
                CHECK(epoll_wait(e, got, 4, 20) == 0 && write(ends[1], "c", 1) == 1 && epoll_wait(e, got, 4, 1000) == 1 && (got[0].events & EPOLLIN) && read(ends[0], c, 8) == 1);

                /* There is room again when what was full is read by the other end */
                long sent = fill(ends[0]), got_there = 0;
                CHECK(sent > 0 && epoll_wait(e, got, 4, 0) == 0);
                while (got_there < sent) got_there += read(ends[1], c, sizeof c);
                CHECK(epoll_wait(e, got, 4, 5000) == 1 && (got[0].events & EPOLLOUT));

                /* A change of what is asked for tells again what is there */
                CHECK(epoll_ctl(e, EPOLL_CTL_MOD, ends[0], &event) == 0 && epoll_wait(e, got, 4, 0) == 1 && got[0].events == EPOLLOUT);
                CHECK(close(ends[1]) == 0 && epoll_wait(e, got, 4, 1000) == 1 && (got[0].events & (EPOLLIN | EPOLLRDHUP)) == (EPOLLIN | EPOLLRDHUP) && read(ends[0], c, 8) == 0);
                CHECK(epoll_wait(e, got, 4, 20) == 0 && close(ends[0]) == 0);

                /* A counter that is never read tells each time that something is added (what wakes an event loop) */
                event = (struct epoll_event){ .events = EPOLLIN | EPOLLET, .data.fd = 2 };
                CHECK(epoll_ctl(e, EPOLL_CTL_ADD, n, &event) == 0 && epoll_wait(e, got, 4, 0) == 0);
                for (int i = 0; i < 3; i++) CHECK(eventfd_write(n, 1) == 0 && epoll_wait(e, got, 4, 0) == 1 && got[0].data.fd == 2 && epoll_wait(e, got, 4, 0) == 0);

                /* Once, until it is asked for again */
                event.events = EPOLLIN | EPOLLONESHOT;
                CHECK(epoll_ctl(e, EPOLL_CTL_MOD, n, &event) == 0 && epoll_wait(e, got, 4, 0) == 1 && got[0].events == EPOLLIN && epoll_wait(e, got, 4, 0) == 0);
                CHECK(eventfd_write(n, 1) == 0 && epoll_wait(e, got, 4, 0) == 0 && epoll_ctl(e, EPOLL_CTL_MOD, n, &event) == 0 && epoll_wait(e, got, 4, 0) == 1);
                return 0;
            }
            """,
        ["epoll-descriptors"] =
            """
            int main(void)
            {
                struct epoll_event got[4], event = { .events = EPOLLIN, .data.fd = 1 };
                int e = epoll_create1(0), p[2], d;
                CHECK(pipe(p) == 0 && (d = dup(p[0])) > 0 && write(p[1], "x", 1) == 1);

                /* Two descriptors of one thing are two to watch */
                CHECK(epoll_ctl(e, EPOLL_CTL_ADD, p[0], &event) == 0);
                event.data.fd = 2;
                CHECK(epoll_ctl(e, EPOLL_CTL_ADD, d, &event) == 0 && epoll_wait(e, got, 4, 0) == 2 && got[0].data.fd + got[1].data.fd == 3);
                CHECK(epoll_ctl(e, EPOLL_CTL_DEL, p[0], NULL) == 0 && epoll_wait(e, got, 4, 0) == 1 && got[0].data.fd == 2);

                /* Another epoll by another descriptor of it */
                int f = dup(e);
                CHECK(close(e) == 0 && epoll_wait(f, got, 4, 0) == 1 && got[0].data.fd == 2 && epoll_ctl(f, EPOLL_CTL_DEL, d, NULL) == 0 && epoll_wait(f, got, 4, 0) == 0);

                /* The number of one that is closed, for something else */
                event.data.fd = 3;
                CHECK(epoll_ctl(f, EPOLL_CTL_ADD, d, &event) == 0 && close(d) == 0 && close(p[0]) == 0 && close(p[1]) == 0);
                int n = eventfd(1, 0);
                event.data.fd = 4;
                SOON(epoll_wait(f, got, 4, 0) == 0);
                CHECK(n < f && epoll_ctl(f, EPOLL_CTL_ADD, n, &event) == 0 && epoll_wait(f, got, 4, 0) == 1 && got[0].data.fd == 4);
                return 0;
            }
            """,
        ["several-of-one"] =
            """
            /* What is found of the first and of the second of two in a wait that has something */
            static int both(int e, unsigned one, unsigned other)
            {
                struct epoll_event got[4] = { 0 };
                unsigned found[3] = { 0 };
                int count = epoll_wait(e, got, 4, 5000);
                for (int i = 0; i < count; i++)
                    found[got[i].data.fd] = got[i].events;
                return count == !!one + !!other && found[1] == one && found[2] == other;
            }

            int main(void)
            {
                int ends[2], p[2], d, second, e = epoll_create1(0);
                char c[8];
                struct epoll_event event = { .events = EPOLLIN, .data.fd = 1 };
                CHECK(connection(ends) == 0 && (d = dup(ends[0])) > 0 && epoll_ctl(e, EPOLL_CTL_ADD, ends[0], &event) == 0);

                /* One that is asked to read and one to write, each told of its own alone */
                event = (struct epoll_event){ .events = EPOLLOUT, .data.fd = 2 };
                CHECK(epoll_ctl(e, EPOLL_CTL_ADD, d, &event) == 0 && both(e, 0, EPOLLOUT));
                CHECK(write(ends[1], "1", 1) == 1 && polled(d, POLLIN, 5000) == POLLIN && both(e, EPOLLIN, EPOLLOUT) && both(e, EPOLLIN, EPOLLOUT));

                /* One that is told as long as it is there, and one once */
                event.events = EPOLLIN | EPOLLOUT | EPOLLET;
                CHECK(epoll_ctl(e, EPOLL_CTL_MOD, d, &event) == 0 && both(e, EPOLLIN, EPOLLIN | EPOLLOUT) && both(e, EPOLLIN, 0));
                CHECK(read(d, c, 8) == 1 && epoll_wait(e, &event, 1, 0) == 0);

                /* The end of what comes is told to who asks for it */
                event = (struct epoll_event){ .events = EPOLLRDHUP, .data.fd = 1 };
                CHECK(epoll_ctl(e, EPOLL_CTL_MOD, ends[0], &event) == 0);
                event = (struct epoll_event){ .events = EPOLLPRI, .data.fd = 2 };
                CHECK(epoll_ctl(e, EPOLL_CTL_MOD, d, &event) == 0 && epoll_wait(e, &event, 1, 0) == 0);
                CHECK(shutdown(ends[1], SHUT_WR) == 0 && both(e, EPOLLRDHUP, 0));

                /* The same descriptor again and again in one call */
                CHECK(pipe(p) == 0 && (second = dup(p[0])) > 0 && write(p[1], "x", 1) == 1);
                struct pollfd all[] = { { p[0], POLLIN }, { p[1], POLLOUT }, { p[0], POLLIN | POLLRDNORM }, { p[1], 0 }, { second, POLLIN }, { p[0], 0 }, { p[1], POLLOUT } };
                CHECK(poll(all, 7, 5000) == 5 && all[0].revents == POLLIN && all[1].revents == POLLOUT && all[2].revents == (POLLIN | POLLRDNORM));
                CHECK(all[3].revents == 0 && all[4].revents == POLLIN && all[5].revents == 0 && all[6].revents == POLLOUT);
                return 0;
            }
            """,
        ["flags"] =
            """
            int main(void)
            {
                int ends[2], on = 1, off = 0, waiting = 0;
                char c[8];
                CHECK(connection(ends) == 0 && ioctl(ends[0], FIONBIO, &on) == 0 && fcntl(ends[0], F_GETFL) == (O_RDWR | O_NONBLOCK));
                int d = dup(ends[0]), f = fcntl(ends[0], F_DUPFD_CLOEXEC, 30);
                CHECK(d >= 0 && f == 30 && fcntl(f, F_GETFD) == FD_CLOEXEC && fcntl(d, F_GETFD) == 0 && fcntl(d, F_GETFL) == (O_RDWR | O_NONBLOCK));
                FAILS(read(d, c, 8), EAGAIN);
                CHECK(ioctl(d, FIONBIO, &off) == 0 && fcntl(ends[0], F_GETFL) == O_RDWR);
                CHECK(write(ends[1], "123", 3) == 3 && polled(d, POLLIN, 5000) == POLLIN && ioctl(ends[0], FIONREAD, &waiting) == 0 && waiting == 3);
                CHECK(close(ends[0]) == 0 && read(f, c, 8) == 3 && close(f) == 0 && write(d, "x", 1) == 1 && read(ends[1], c, 8) == 1);
                CHECK(ioctl(d, FIOCLEX) == 0 && fcntl(d, F_GETFD) == FD_CLOEXEC && ioctl(d, FIONCLEX) == 0 && fcntl(d, F_GETFD) == 0);
                FAILS(ioctl(d, TIOCGWINSZ, c), ENOTTY);
                CHECK(!isatty(d) && errno == ENOTTY);
                struct ifreq interface = { .ifr_name = "lo" };
                #ifndef EMULATED
                CHECK(ioctl(d, SIOCGIFINDEX, &interface) == 0 && interface.ifr_ifindex > 0 && ioctl(d, SIOCGIFFLAGS, &interface) == 0 && (interface.ifr_flags & IFF_LOOPBACK));
                #else
                FAILS(ioctl(d, SIOCGIFINDEX, &interface), ENODEV);
                #endif

                /* In place of another one, which is closed for it */
                CHECK(dup2(ends[1], d) == d && read(ends[1], c, 8) == 0);
                return 0;
            }
            """,
        ["sendfile"] =
            """
            int main(void)
            {
                static char content[300000], got[300000];
                int ends[2], p[2], file = open("file", O_RDWR | O_CREAT, 0644), copy = open("copy", O_RDWR | O_CREAT, 0644);
                off_t at = 100;
                for (int i = 0; i < 300000; i++) content[i] = (char)(i * 7 + i / 251);
                CHECK(file >= 0 && copy >= 0 && write(file, content, 300000) == 300000);

                /* From where the descriptor is, which moves on; and from a place of the call's own, where it does not */
                CHECK(connection(ends) == 0 && lseek(file, 10, SEEK_SET) == 10);
                CHECK(sendfile(ends[0], file, NULL, 1000) == 1000 && lseek(file, 0, SEEK_CUR) == 1010);
                CHECK(sendfile(ends[0], file, &at, 2000) == 2000 && at == 2100 && lseek(file, 0, SEEK_CUR) == 1010);
                CHECK(recv(ends[1], got, 3000, MSG_WAITALL) == 3000 && !memcmp(got, content + 10, 1000) && !memcmp(got + 1000, content + 100, 2000));

                /* No more than there is, and no more than is taken without waiting */
                CHECK(sendfile(ends[0], file, &at, 0) == 0 && at == 2100 && (at = 299990) && sendfile(ends[0], file, &at, 5000) == 10 && at == 300000);
                CHECK(sendfile(ends[0], file, &at, 5000) == 0 && at == 300000 && recv(ends[1], got, 100, 0) == 10);
                CHECK(pipe2(p, O_NONBLOCK) == 0 && (at = 0) == 0);
                ssize_t taken = sendfile(p[1], file, &at, 300000);
                CHECK(taken > 0 && taken < 300000 && at == taken);
                FAILS(sendfile(p[1], file, &at, 300000), EAGAIN);
                CHECK(at == taken);
                for (ssize_t done = 0, count; done < taken; done += count) CHECK((count = read(p[0], got + done, 300000 - done)) > 0);
                CHECK(!memcmp(got, content, taken));

                /* To a file */
                CHECK(lseek(copy, 5, SEEK_SET) == 5 && (at = 1) && sendfile(copy, file, &at, 299999) == 299999 && at == 300000 && lseek(copy, 0, SEEK_CUR) == 300004);
                CHECK(pread(copy, got, 300000, 5) == 299999 && !memcmp(got, content + 1, 299999));

                /* Several buffers at a place of the call's own */
                struct iovec parts[] = { { "abc", 3 }, { "", 0 }, { "defg", 4 } }, into[] = { { got, 2 }, { got + 10, 100 } };
                CHECK(pwritev(copy, parts, 3, 300010) == 7 && lseek(copy, 0, SEEK_CUR) == 300004 && lseek(copy, 0, SEEK_END) == 300017);
                CHECK(preadv(copy, into, 2, 300010) == 7 && !memcmp(got, "ab", 2) && !memcmp(got + 10, "cdefg", 5));
                CHECK(preadv(copy, into, 2, 300017) == 0);
                FAILS(preadv(copy, into, 2, -1), EINVAL);
                FAILS(preadv(ends[0], into, 2, 0), ESPIPE);

                CHECK(close(p[0]) == 0 && (at = 0) == 0 && signal(SIGPIPE, SIG_IGN) != SIG_ERR);
                SOON(polled(p[1], POLLOUT, 0) & POLLERR);
                FAILS(sendfile(p[1], file, &at, 10), EPIPE);
                at = -1;
                FAILS(sendfile(ends[0], file, &at, 10), EINVAL);
                FAILS(sendfile(ends[0], ends[1], NULL, 10), EINVAL);
                FAILS(sendfile(ends[0], 99, NULL, 10), EBADF);
                FAILS(sendfile(99, file, NULL, 10), EBADF);
                CHECK((copy = open("copy", O_WRONLY)) >= 0);
                FAILS(sendfile(ends[0], copy, NULL, 10), EBADF);
                CHECK((copy = open("copy", O_RDONLY)) >= 0);
                FAILS(sendfile(copy, file, NULL, 10), EBADF);
                CHECK((copy = open("copy", O_WRONLY | O_APPEND)) >= 0);
                FAILS(sendfile(copy, file, NULL, 10), EINVAL);
                return 0;
            }
            """,
        ["limit"] =
            """
            #include <sys/resource.h>
            int main(void)
            {
                /* A server that has no descriptor left takes no connection, and takes it when it has one */
                struct rlimit before, limit, now;
                struct sockaddr_in at;
                int s = listener(&at, SOCK_NONBLOCK), c = socket(AF_INET, SOCK_STREAM, 0), p[2];
                CHECK(s >= 0 && c == s + 1 && connect(c, (struct sockaddr *)&at, sizeof at) == 0 && polled(s, POLLIN, 5000) == POLLIN);
                CHECK(getrlimit(RLIMIT_NOFILE, &before) == 0 && before.rlim_cur > 16);
                limit = (struct rlimit) { c + 1, before.rlim_max };
                CHECK(setrlimit(RLIMIT_NOFILE, &limit) == 0 && getrlimit(RLIMIT_NOFILE, &now) == 0 && now.rlim_cur == c + 1 && now.rlim_max == before.rlim_max);
                FAILS(accept(s, NULL, NULL), EMFILE);
                FAILS(dup(s), EMFILE);
                FAILS(open("file", O_RDWR | O_CREAT, 0644), EMFILE);
                FAILS(eventfd(0, 0), EMFILE);
                FAILS(fcntl(s, F_DUPFD, c + 1), EINVAL);
                FAILS(dup2(s, c + 1), EBADF);
                CHECK(dup2(s, 0) == 0);
                limit.rlim_cur++;
                CHECK(setrlimit(RLIMIT_NOFILE, &limit) == 0);
                FAILS(pipe(p), EMFILE);
                CHECK(accept(s, NULL, NULL) == c + 1);
                FAILS(accept(s, NULL, NULL), EMFILE);
                CHECK(close(c) == 0);
                FAILS(accept(s, NULL, NULL), EAGAIN);
                limit = (struct rlimit) { 10, 9 };
                FAILS(setrlimit(RLIMIT_NOFILE, &limit), EINVAL);
                return 0;
            }
            """,
        ["names"] =
            """
            int main(void)
            {
                struct addrinfo hints = { .ai_family = AF_INET, .ai_socktype = SOCK_STREAM }, *found = NULL;
                char host[64], port[16];
                CHECK(getaddrinfo("127.0.0.1", "80", &hints, &found) == 0 && ((struct sockaddr_in *)found->ai_addr)->sin_port == htons(80));
                CHECK(getnameinfo(found->ai_addr, found->ai_addrlen, host, sizeof host, port, sizeof port, NI_NUMERICHOST | NI_NUMERICSERV) == 0);
                CHECK(!strcmp(host, "127.0.0.1") && !strcmp(port, "80"));
                freeaddrinfo(found);
                CHECK(getaddrinfo("localhost", NULL, &hints, &found) == 0 && ((struct sockaddr_in *)found->ai_addr)->sin_addr.s_addr == htonl(INADDR_LOOPBACK));
                freeaddrinfo(found);
                return 0;
            }
            """,
    };

    /// <param name="emulated">
    /// Whether the descriptors are made by the host, and not by Linux: what is not so then is between <c>#ifdef EMULATED</c>.
    /// What the sockets of another system do not have is between <c>#ifdef NOT_LINUX</c> and <c>#ifdef WINDOWS</c>.
    /// </param>
    public static string SourceOf(string name, bool emulated = false) =>
        (emulated ? "#define EMULATED\n" : "") + (OperatingSystem.IsLinux() ? "" : "#define NOT_LINUX\n") + (OperatingSystem.IsWindows() ? "#define WINDOWS\n" : "")
        + Heading + Sources[name];

    /// <summary>Compiles a program for the system that the tests run on, runs it in a directory, and returns what it says and how it ends.</summary>
    public static (int Code, string Output) RunNatively(string name, string directory)
    {
        string build = Directory.CreateTempSubdirectory("rilica-native-").FullName;
        try
        {
            string source = Path.Combine(build, "program.c"), program = Path.Combine(build, "program");
            File.WriteAllText(source, SourceOf(name));
            var (code, errors) = Run(Clang.Path!, [.. Clang.NativeOptions, "-w", "-o", program, source], build);
            return code == 0 ? Run(program, [], directory) : throw new InvalidOperationException($"clang failed ({code}):\n{errors}");
        }
        finally
        {
            Directory.Delete(build, recursive: true);
        }
    }

    private static (int Code, string Output) Run(string program, string[] arguments, string directory)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd() + errors.GetAwaiter().GetResult();
        process.WaitForExit();
        return (process.ExitCode, output);
    }
}
