using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Terminals that a program opens (<c>openpty</c>) and their settings (<c>termios</c>). The programs say what they say as
/// built for Linux by itself. A terminal that a program is started in is in the tests of the command line.
/// </summary>
public sealed class TerminalTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-terminal-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Run(string source, AddressModel model, string root)
    {
        using var program = LinuxProgram.BuildWithLibc(source, model);
        program.Host.RootDirectory = root;
        program.Host.CurrentDirectory = root == "/" ? _directory : "/";
        Assert.Equal((0, "", ""), (program.Run(), program.Error, string.Join("; ", program.Logged)));
        return program.Output;
    }

    private const string Own =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <poll.h>
        #include <pty.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/epoll.h>
        #include <sys/ioctl.h>
        #include <sys/stat.h>
        #include <termios.h>
        #include <unistd.h>

        static void settings(const char *name, int fd)
        {
            struct termios t;
            int result = tcgetattr(fd, &t);
            printf("%s %d %x %x %x %x", name, result, t.c_iflag, t.c_oflag, t.c_cflag, t.c_lflag);
            printf(" %d %d %d %d", t.c_cc[VINTR], t.c_cc[VERASE], t.c_cc[VMIN], t.c_cc[VTIME]);
            printf(" %d\n", cfgetospeed(&t) == B38400);
        }

        static int has(int fd, short events, int time)
        {
            struct pollfd p = { fd, events };
            poll(&p, 1, time);
            return p.revents;
        }

        int main(void)
        {
            int master, slave, count = -1;
            char name[64], text[32] = "";
            struct termios t;
            struct winsize size = { 12, 34, 56, 78 };
            printf("%d", openpty(&master, &slave, name, 0, &size));
            printf(" %d %d %d\n", isatty(master), isatty(slave), !strcmp(ttyname(slave), name));

            // Its window, which either side may have be another
            memset(&size, 0, sizeof size);
            printf("%d", ioctl(slave, TIOCGWINSZ, &size));
            printf(" %d %d %d %d\n", size.ws_row, size.ws_col, size.ws_xpixel, size.ws_ypixel);
            size.ws_row = 50;
            printf("%d", ioctl(master, TIOCSWINSZ, &size));
            size.ws_row = 0;
            printf(" %d", ioctl(slave, TIOCGWINSZ, &size));
            printf(" %d\n", size.ws_row);

            // By lines, and with an echo
            settings("lines", slave);
            printf("%d %d", has(slave, POLLIN | POLLOUT, 0), has(master, POLLIN, 0));
            write(master, "ab\177c", 4);
            printf(" %d", has(slave, POLLIN, 50));
            write(master, "\n", 1);
            printf(" %d", has(slave, POLLIN, 5000));
            printf(" %d", ioctl(slave, FIONREAD, &count));
            printf(" %d", count);
            printf(" %zd", read(slave, text, sizeof text));
            printf(" %.2s\n", text);

            // By keys, without
            tcgetattr(slave, &t);
            cfmakeraw(&t);
            t.c_cc[VMIN] = 0;
            t.c_cc[VTIME] = 1;
            printf("%d\n", tcsetattr(slave, TCSAFLUSH, &t));
            settings("keys", slave);
            printf("%zd", read(slave, text, 1));
            write(master, "\3x", 2);
            printf(" %zd", read(slave, text, 1));
            printf(" %d", text[0]);
            printf(" %zd", read(slave, text, 1));
            printf(" %c\n", text[0]);
            write(master, "lost", 4);
            printf("%d", has(slave, POLLIN, 5000));
            printf(" %d", tcflush(slave, TCIFLUSH));
            printf(" %d", has(slave, POLLIN, 0));
            printf(" %d", tcdrain(slave));
            printf(" %d", tcsendbreak(slave, 0));
            printf(" %d\n", tcflow(slave, TCOON));

            // What waits for one among others
            struct epoll_event event = { .events = EPOLLIN, .data.fd = 7 };
            int epoll = epoll_create1(0);
            printf("%d", epoll_ctl(epoll, EPOLL_CTL_ADD, slave, &event));
            printf(" %d", epoll_wait(epoll, &event, 1, 0));
            write(master, "k", 1);
            printf(" %d", epoll_wait(epoll, &event, 1, 5000));
            printf(" %x %d", event.events, event.data.fd);
            t.c_cc[VMIN] = 1;
            tcsetattr(slave, TCSANOW, &t);
            int flags = fcntl(slave, F_GETFL) & (O_ACCMODE | O_NONBLOCK);
            printf(" %d", flags == O_RDWR);
            printf(" %d", fcntl(slave, F_SETFL, flags | O_NONBLOCK));
            printf(" %zd", read(slave, text, 8));
            printf(" %zd", read(slave, text, 8));
            printf(" %d\n", errno == EAGAIN);

            // Another descriptor of the same, and what else is asked of one
            struct stat status;
            int other = dup(slave), number = -1;
            fstat(other, &status);
            printf("%d %d", S_ISCHR(status.st_mode), (status.st_rdev >> 8) >= 136);
            printf(" %d", tcgetattr(other, &t));
            printf(" %d", ioctl(master, TIOCGPTN, &number));
            printf(" %d", number == (int)(status.st_rdev & 0xff));
            printf(" %ld", (long)lseek(other, 0, SEEK_CUR));
            printf(" %d", errno == ESPIPE);
            printf(" %d", fsync(other));
            printf(" %d", errno == EINVAL);
            printf(" %d", fchmod(other, 0600));
            fstat(other, &status);
            printf(" %o\n", status.st_mode & 0777);

            // It ends, for which it waits alone: there is still something to read, and a process that another test starts has all
            // terminals as well for a moment
            close(other);
            close(slave);
            printf("%d", (has(master, 0, 5000) & POLLHUP) != 0);
            printf(" %zd", read(master, text, sizeof text));
            printf(" %zd", read(master, text, sizeof text));
            printf(" %d", errno == EIO);
            slave = open(name, O_RDWR | O_NOCTTY);
            printf(" %d", isatty(slave));
            close(master);
            printf(" %d", (has(slave, 0, 5000) & POLLHUP) != 0);
            printf(" %zd", read(slave, text, 1));
            printf(" %d", tcgetattr(slave, &t));
            printf(" %d\n", errno == EIO);
            return 0;
        }
        """;

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AProgramHasTerminalsOfItsOwn(AddressModel model)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux has the terminals that a C library of Linux opens (/dev/pts).");
        Assert.Equal(
            """
            0 1 1 1
            0 12 34 56 78
            0 0 50
            lines 0 500 5 bf 8a3b 3 127 1 0 1
            4 0 0 1 0 3 3 ac
            0
            keys 0 0 4 bf a30 3 127 0 1 1
            0 1 3 1 x
            1 0 0 0 0 0
            0 0 1 1 7 1 0 1 -1 1
            1 1 0 0 1 -1 1 -1 1 0 600
            1 8 -1 1 1 1 0 -1 1

            """,
            Run(Own, model, "/"));
    }

    private const string Others =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <pty.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <sys/ioctl.h>
        #include <sys/socket.h>
        #include <sys/syscall.h>
        #include <termios.h>
        #include <unistd.h>

        static void show(long result) { printf(" %ld", result < 0 ? -(long)errno : result); }

        int main(void)
        {
            int ends[2], sockets[2], master, slave, count = 0;
            struct termios t = { 0 };
            pipe(ends);
            socketpair(AF_UNIX, SOCK_STREAM, 0, sockets);
            int file = open("file.txt", O_RDWR | O_CREAT, 0600);
            int of[] = { ends[0], sockets[0], file, 99 };
            for (int i = 0; i < 4; i++)
            {
                show(tcgetattr(of[i], &t));
                show(tcsetattr(of[i], TCSANOW, &t));
                show(tcgetpgrp(of[i]));
                show(tcdrain(of[i]));
                show(ioctl(of[i], TIOCSWINSZ, &t));
                show(isatty(of[i]));
                printf("\n");
            }

            // (what is asked of others besides terminals)
            write(ends[1], "abc", 3);
            show(ioctl(ends[0], FIONREAD, &count));
            printf(" %d\n", count);

            openpty(&master, &slave, 0, 0, 0);
            show(syscall(SYS_ioctl, slave, TCGETS, 8));
            show(syscall(SYS_ioctl, slave, TCSETS, 8));
            show(ioctl(slave, 0x54ff, &t));
            show(tcsetattr(slave, 9, &t));
            show(tcgetpgrp(slave));

            // (Linux says -25 of a terminal that is not the program's own. Which one that is, and which of the processes in it may read, is
            // for a program to say that is all of its process)
            show(tcsetpgrp(slave, getpid()));
            show(ioctl(slave, TIOCSCTTY, 0));
            printf("\n");

            int of_its_own = open(ptsname(master), O_WRONLY | O_APPEND | O_NOCTTY), kind = -1, is_alone = -1;
            show(fcntl(of_its_own, F_GETFL) & (O_ACCMODE | O_APPEND | O_NONBLOCK));
            show(ioctl(slave, TIOCGETD, &kind));
            show(ioctl(slave, 0x80045440, &is_alone)); /* TIOCGEXCL */
            printf(" %d %d\n", kind, is_alone);
            return 0;
        }
        """;

    [Fact]
    public void WhatIsNoTerminalHasNoSettings()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux has the terminals that a C library of Linux opens (/dev/pts).");
        Assert.Equal(
            """
             -25 -25 -25 -25 -25 0
             -25 -25 -25 -25 -25 0
             -25 -25 -25 -25 -25 0
             -9 -9 -9 -9 -9 0
             0 3
             -14 -14 -25 -22 -25 -1 -1
             1025 0 0 0 0

            """,
            Run(Others, AddressModel.Host, "/"));
    }
}
