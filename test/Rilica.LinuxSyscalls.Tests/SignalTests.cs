using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Signals: handlers and what they are told, masks, what a signal does to a call that waits, timers, and which thread
/// takes one. What each program writes is what it writes on Linux.
/// </summary>
public sealed class SignalTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-signals").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private const string Handlers =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <setjmp.h>
        #include <signal.h>
        #include <stdio.h>
        #include <string.h>
        #include <unistd.h>

        static char order[256];
        static void note(const char *what) { strcat(order, what); strcat(order, " "); }
        static void told(const char *about) { printf("%s: %s\n", about, order); order[0] = 0; }

        static int isBlocked(int signal)
        {
            sigset_t set;
            sigprocmask(SIG_BLOCK, 0, &set);
            return sigismember(&set, signal);
        }

        static void change(int how, int signal)
        {
            sigset_t set;
            sigemptyset(&set);
            sigaddset(&set, signal);
            sigprocmask(how, &set, 0);
        }

        static void set(int signal, void (*handler)(int), int flags, int masked)
        {
            struct sigaction action = { .sa_handler = handler, .sa_flags = flags };
            if (masked) sigaddset(&action.sa_mask, masked);
            sigaction(signal, &action, 0);
        }

        // The first function whose address is taken: its number must not be taken for SIG_IGN
        static void first(int signal) { note(signal == SIGUSR1 ? "first" : "other"); }

        static void simple(int signal)
        {
            char text[32];
            sprintf(text, "%d%s%s", signal, isBlocked(signal) ? "b" : "", isBlocked(SIGUSR2) ? "u" : "");
            note(text);
        }

        static void nested(int signal)
        {
            note("in");
            raise(signal == SIGUSR1 ? SIGUSR2 : SIGUSR1);
            note("out");
        }

        static int depth;
        static void again(int signal)
        {
            note("again");
            if (depth++ < 2) raise(signal);
            note("done");
        }

        static void informed(int signal, siginfo_t *info, void *context)
        {
            char text[96];
            ucontext_t *place = context;
            sprintf(text, "%d:%d:%d:%d:%d:%d", info->si_signo == signal, info->si_code, info->si_pid == getpid(), info->si_uid == getuid(),
                info->si_code == SI_QUEUE ? info->si_value.sival_int : 0, sigismember(&place->uc_sigmask, SIGTERM));
            note(text);
            // (it is not blocked once the handler returns)
            sigdelset(&place->uc_sigmask, SIGTERM);
        }

        static void without(void) { note("without"); }

        static sigjmp_buf place;
        static void leaves(int signal) { siglongjmp(place, signal); }

        int main(void)
        {
            struct sigaction old;
            set(SIGUSR1, first, 0, 0);
            sigaction(SIGUSR1, 0, &old);
            printf("%d %d %d\n", old.sa_handler == first, raise(SIGUSR1), kill(getpid(), SIGUSR1));
            told("first");

            set(SIGUSR1, simple, 0, 0); raise(SIGUSR1);
            set(SIGUSR1, simple, SA_NODEFER, 0); raise(SIGUSR1);
            set(SIGUSR1, simple, 0, SIGUSR2); raise(SIGUSR1);
            note(isBlocked(SIGUSR1) || isBlocked(SIGUSR2) ? "blocked" : "open");
            told("masks");

            // One handler within another, which a mask puts off
            set(SIGUSR1, nested, 0, 0); set(SIGUSR2, simple, 0, 0); raise(SIGUSR1); told("nested");
            set(SIGUSR1, nested, 0, SIGUSR2); raise(SIGUSR1); told("put off");
            set(SIGUSR1, again, 0, 0); depth = 0; raise(SIGUSR1); told("itself later");
            set(SIGUSR1, again, SA_NODEFER, 0); depth = 0; raise(SIGUSR1); told("itself");

            set(SIGUSR1, simple, SA_RESETHAND, 0); raise(SIGUSR1);
            sigaction(SIGUSR1, 0, &old);
            note(old.sa_handler == SIG_DFL ? "default" : "kept");
            told("once");

            // What is told of a signal, and those of one kind that wait together
            struct sigaction info = { .sa_sigaction = informed, .sa_flags = SA_SIGINFO };
            sigaction(SIGUSR1, &info, 0); sigaction(SIGRTMIN, &info, 0);
            raise(SIGUSR1); kill(getpid(), SIGUSR1); sigqueue(getpid(), SIGUSR1, (union sigval) { .sival_int = 5 });
            change(SIG_BLOCK, SIGTERM);
            raise(SIGUSR1);
            note(isBlocked(SIGTERM) ? "blocked" : "open");
            told("information");

            change(SIG_BLOCK, SIGUSR1); change(SIG_BLOCK, SIGRTMIN); change(SIG_BLOCK, SIGUSR2);
            for (int i = 1; i <= 3; i++) {
                sigqueue(getpid(), SIGRTMIN, (union sigval) { .sival_int = i });
                sigqueue(getpid(), SIGUSR1, (union sigval) { .sival_int = i });
            }
            raise(SIGUSR2);
            sigset_t pending;
            sigpending(&pending);
            printf("%d %d %d %d\n", sigismember(&pending, SIGUSR1), sigismember(&pending, SIGUSR2), sigismember(&pending, SIGRTMIN), sigismember(&pending, SIGTERM));
            told("blocked");
            sigset_t none;
            sigemptyset(&none);
            sigprocmask(SIG_SETMASK, &none, 0);
            told("then");

            // One that is ignored is forgotten, and so is one that was waiting
            change(SIG_BLOCK, SIGUSR1); raise(SIGUSR1); signal(SIGUSR1, SIG_IGN); signal(SIGUSR1, simple); change(SIG_UNBLOCK, SIGUSR1);
            signal(SIGUSR1, SIG_IGN); raise(SIGUSR1);
            signal(SIGCHLD, SIG_DFL); raise(SIGCHLD); raise(SIGWINCH);
            told("ignored");

            // A handler of another type, and one that does not return
            signal(SIGUSR1, (void (*)(int))without); raise(SIGUSR1); told("type");
            signal(SIGUSR1, leaves);
            for (volatile int i = 0; i < 3; i++) {
                int result = sigsetjmp(place, 1);
                if (result == 0) { raise(SIGUSR1); note("not here"); }
                note(result == SIGUSR1 && !isBlocked(SIGUSR1) ? "left" : "wrong");
            }
            told("jumps");

            // What cannot be
            sigset_t all;
            sigfillset(&all);
            sigprocmask(SIG_SETMASK, &all, 0);
            printf("%d %d\n", isBlocked(SIGKILL), isBlocked(SIGSTOP));
            sigprocmask(SIG_SETMASK, &none, 0);
            printf("%d", raise(99)); printf(" %s\n", strerror(errno) != 0 && errno == EINVAL ? "EINVAL" : "other");
            printf("%d", sigaction(SIGKILL, &info, 0)); printf(" %d\n", errno == EINVAL);
            return 0;
        }
        """;

    /// <summary>What <see cref="Handlers"/> writes: the last of several that waited runs first, as Linux puts each on top of the one before.</summary>
    private const string HandlersOutput =
        """
        1 0 0
        first: first first 
        masks: 10b 10 10bu open 
        nested: in 12bu out 
        put off: in out 12bu 
        itself later: again done again done again done 
        itself: again again again done done done 
        once: 10b default 
        information: 1:-6:1:1:0:0 1:0:1:1:0:0 1:-1:1:1:5:0 1:-6:1:1:0:1 open 
        1 1 1 0
        blocked: 
        then: 1:-1:1:1:1:0 1:-1:1:1:2:0 1:-1:1:1:3:0 1:-1:1:1:1:0 12bu 
        ignored: 
        type: without 
        jumps: left left left 
        0 0
        -1 EINVAL
        -1 1

        """;

    private const string Waits =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <poll.h>
        #include <semaphore.h>
        #include <signal.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/epoll.h>
        #include <sys/select.h>
        #include <sys/socket.h>
        #include <sys/time.h>
        #include <time.h>
        #include <unistd.h>

        static volatile int count;
        static int ends[2], writes, writeAt;
        static sem_t semaphore;

        static void handler(int signal)
        {
            count++;
            if (count == writeAt) {
                if (writes) write(ends[1], "x", 1);
                else sem_post(&semaphore);
            }
        }

        // Has the timer end after so many milliseconds, and then as often
        static void timer(int first, int then)
        {
            struct itimerval time = { { 0, then * 1000 }, { 0, first * 1000 } };
            count = 0;
            setitimer(ITIMER_REAL, &time, 0);
        }

        static void set(int flags)
        {
            struct sigaction action = { .sa_handler = handler, .sa_flags = flags };
            sigaction(SIGALRM, &action, 0);
        }

        static const char *end(long result)
        {
            static char text[32];
            int error = errno;
            timer(0, 0);
            if (result >= 0) sprintf(text, "%ld", result);
            else sprintf(text, "%s", error == EINTR ? "EINTR" : error == EAGAIN ? "EAGAIN" : error == ETIMEDOUT ? "ETIMEDOUT" : strerror(error));
            return text;
        }

        static long now(void)
        {
            struct timespec time;
            clock_gettime(CLOCK_MONOTONIC, &time);
            return time.tv_sec * 1000 + time.tv_nsec / 1000000;
        }

        // (the timer goes off again and again: a handler that ran before the call has not ended it)
        #define SHOW(name, call) do { timer(20, 20); errno = 0; long begun = now(); long result = call; int seen = count > 0; const char *text = end(result); printf("%s %s %d %s\n", name, text, seen, now() - begun < 1500 ? "soon" : "late"); } while (0)

        static void waits(const char *name, int flags)
        {
            char byte;
            printf("%s\n", name);
            set(flags);

            // Those that no flag has go on
            struct pollfd entry = { ends[0], POLLIN };
            struct epoll_event event;
            fd_set descriptors;
            struct timespec long_ = { 5, 0 }, rest = { 0, 0 };
            struct timeval limit = { 5, 0 };
            int epoll = epoll_create1(0);
            epoll_ctl(epoll, EPOLL_CTL_ADD, ends[0], &(struct epoll_event) { EPOLLIN });
            SHOW("pause", pause());
            SHOW("poll", poll(&entry, 1, 5000));
            SHOW("poll without an end", poll(&entry, 1, -1));
            SHOW("poll of nothing", poll(0, 0, 5000));
            FD_ZERO(&descriptors); FD_SET(ends[0], &descriptors);
            SHOW("select", select(ends[0] + 1, &descriptors, 0, 0, &limit));
            SHOW("epoll", epoll_wait(epoll, &event, 1, -1));
            SHOW("nanosleep", nanosleep(&long_, &rest));
            printf("rest %d\n", rest.tv_sec == 4 && rest.tv_nsec > 0);
            SHOW("sleep", sleep(5));
            close(epoll);

            // Those that go on with SA_RESTART
            // (Without the flag the first signal ends the call. Where that fails, the 50th does, after a second. Were it the third,
            // a busy machine could have that one come before the call is over, and what it gave would end the next call)
            writes = 1;
            writeAt = flags ? 3 : 50; timer(20, 20);
            long result = read(ends[0], &byte, 1);
            int seen = count;
            printf("read %s %d\n", end(result), flags ? seen >= 3 : seen >= 1);
            if (!flags) { write(ends[1], "x", 1); read(ends[0], &byte, 1); }
            writeAt = flags ? 3 : 50; timer(20, 20);
            result = recv(ends[0], &byte, 1, 0);
            seen = count;
            printf("recv %s %d\n", end(result), flags ? seen >= 3 : seen >= 1);
            if (!flags) { write(ends[1], "x", 1); read(ends[0], &byte, 1); }
            struct mmsghdr message = { { .msg_iov = &(struct iovec) { &byte, 1 }, .msg_iovlen = 1 } };
            writeAt = flags ? 3 : 50; timer(20, 20);
            result = recvmmsg(ends[0], &message, 1, 0, 0);
            seen = count;
            printf("recvmmsg %s %d\n", end(result), flags ? seen >= 3 : seen >= 1);
            if (!flags) { write(ends[1], "x", 1); read(ends[0], &byte, 1); }
            writes = 0;

            // (musl's sem_wait ends by a handler without the flag; one that posts it is as good)
            writeAt = flags ? 3 : 50; timer(20, 20);
            result = sem_wait(&semaphore);
            seen = count;
            printf("sem_wait %s %d\n", end(result), flags ? seen >= 3 : seen >= 1);
            if (!flags) { sem_post(&semaphore); sem_wait(&semaphore); }
            writeAt = -1;

            // A socket with a limit is given up
            setsockopt(ends[0], SOL_SOCKET, SO_RCVTIMEO, &(struct timeval) { 5, 0 }, sizeof(struct timeval));
            SHOW("recv with a limit", recv(ends[0], &byte, 1, 0));
            setsockopt(ends[0], SOL_SOCKET, SO_RCVTIMEO, &(struct timeval) { 0, 0 }, sizeof(struct timeval));

            // What has something does not wait
            write(ends[1], "yz", 2);
            timer(1, 0);
            for (long begun = now(); !count && now() - begun < 2000;) { }
            printf("%zd %zd", read(ends[0], &byte, 1), read(ends[0], &byte, 1)); printf(" %d\n", count);
        }

        int main(void)
        {
            socketpair(AF_UNIX, SOCK_STREAM, 0, ends);
            sem_init(&semaphore, 0, 0);
            waits("ends", 0);
            waits("restarts", SA_RESTART);
            return 0;
        }
        """;

    private const string WaitsOutput =
        """
        ends
        pause EINTR 1 soon
        poll EINTR 1 soon
        poll without an end EINTR 1 soon
        poll of nothing EINTR 1 soon
        select EINTR 1 soon
        epoll EINTR 1 soon
        nanosleep EINTR 1 soon
        rest 1
        sleep 4 1 soon
        read EINTR 1
        recv EINTR 1
        recvmmsg EINTR 1
        sem_wait EINTR 1
        recv with a limit EINTR 1 soon
        1 1 1
        restarts
        pause EINTR 1 soon
        poll EINTR 1 soon
        poll without an end EINTR 1 soon
        poll of nothing EINTR 1 soon
        select EINTR 1 soon
        epoll EINTR 1 soon
        nanosleep EINTR 1 soon
        rest 1
        sleep 4 1 soon
        read 1 1
        recv 1 1
        recvmmsg 1 1
        sem_wait 0 1
        recv with a limit EINTR 1 soon
        1 1 1

        """;

    private const string Masks =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <poll.h>
        #include <signal.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/epoll.h>
        #include <sys/file.h>
        #include <sys/select.h>
        #include <sys/syscall.h>
        #include <sys/time.h>
        #include <time.h>
        #include <unistd.h>

        static volatile int count, last;
        static int ends[2];

        static int isBlocked(int signal)
        {
            sigset_t set;
            sigprocmask(SIG_BLOCK, 0, &set);
            return sigismember(&set, signal);
        }

        static void handler(int signal) { count++; last = signal * 10 + isBlocked(SIGUSR2); }

        static sigset_t only(int signal)
        {
            sigset_t set;
            sigemptyset(&set);
            if (signal) sigaddset(&set, signal);
            return set;
        }

        static void after(int milliseconds)
        {
            setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 0 }, { milliseconds / 1000, milliseconds % 1000 * 1000 } }, 0);
        }

        // For a call that does not unblock the signal itself: a handler that ran before it has not ended it
        static void every(int milliseconds)
        {
            setitimer(ITIMER_REAL, &(struct itimerval) { { 0, milliseconds * 1000 }, { 0, milliseconds * 1000 } }, 0);
        }

        static long ended(long result)
        {
            int error = errno;
            after(0);
            count = count > 0;
            errno = error;
            return result;
        }

        static const char *end(long result)
        {
            static char text[32];
            if (result >= 0) sprintf(text, "%ld", result);
            else sprintf(text, "%s", errno == EINTR ? "EINTR" : errno == EAGAIN ? "EAGAIN" : errno == EINVAL ? "EINVAL" : strerror(errno));
            return text;
        }

        // Is told what a call gave, which handler ran, and whether the mask is what it was
        static void tell(const char *name, long result)
        {
            const char *text = end(result);
            printf("%s %s %d %d %d%d\n", name, text, count, last, isBlocked(SIGALRM), isBlocked(SIGUSR2));
            count = last = 0;
        }

        int main(void)
        {
            pipe(ends);
            signal(SIGALRM, handler);
            signal(SIGUSR1, handler);
            signal(SIGUSR2, handler);
            sigset_t blocked = only(SIGALRM), other = only(SIGUSR2), none = only(0), both = blocked;
            sigaddset(&both, SIGUSR2);
            sigprocmask(SIG_SETMASK, &blocked, 0);

            // The signal comes while the call waits, whose mask has another in place of it
            struct pollfd entry = { ends[0], POLLIN };
            struct timespec long_ = { 5, 0 }, no = { 0, 0 };
            struct epoll_event event;
            int epoll = epoll_create1(0);
            epoll_ctl(epoll, EPOLL_CTL_ADD, ends[0], &(struct epoll_event) { EPOLLIN });
            fd_set set;
            after(20); tell("sigsuspend", sigsuspend(&other));
            after(20); tell("ppoll", ppoll(&entry, 1, &long_, &other));
            after(20); tell("ppoll of nothing", ppoll(0, 0, 0, &other));
            FD_ZERO(&set); FD_SET(ends[0], &set);
            after(20); tell("pselect", pselect(ends[0] + 1, &set, 0, 0, 0, &other));
            after(20); tell("epoll_pwait", epoll_pwait(epoll, &event, 1, -1, &other));

            // It has come before
            raise(SIGALRM); tell("nothing", 0);
            tell("sigsuspend", sigsuspend(&other));
            raise(SIGALRM); tell("ppoll", ppoll(&entry, 1, &long_, &none));
            raise(SIGALRM); tell("epoll_pwait", epoll_pwait(epoll, &event, 1, -1, &none));

            // What is there is told of, and the signal waits
            write(ends[1], "x", 1);
            raise(SIGALRM);
            tell("ppoll", ppoll(&entry, 1, &long_, &other));
            tell("epoll_pwait", epoll_pwait(epoll, &event, 1, -1, &other));
            read(ends[0], &(char) { 0 }, 1);
            sigprocmask(SIG_SETMASK, &none, 0);
            tell("unblocked", 0);

            // Those that a call takes without a handler
            siginfo_t info;
            sigprocmask(SIG_SETMASK, &both, 0);
            tell("sigtimedwait", sigtimedwait(&both, &info, &no));
            tell("sigtimedwait", sigtimedwait(&both, &info, &(struct timespec) { 0, 10000000 }));
            raise(SIGUSR2); raise(SIGALRM);
            printf("%d", sigtimedwait(&other, &info, &no)); printf(" %d %d\n", info.si_signo, info.si_code <= 0);
            printf("%d", sigwaitinfo(&both, &info)); printf(" %d\n", info.si_signo);
            after(20);
            printf("%d", sigwaitinfo(&both, &info)); printf(" %d %d\n", info.si_signo, info.si_code == SI_KERNEL);
            sigprocmask(SIG_SETMASK, &other, 0);
            every(20);
            // (musl itself makes the call again)
            tell("sigtimedwait", ended(syscall(SYS_rt_sigtimedwait, &other, &info, &long_, 8L)));
            sigprocmask(SIG_SETMASK, &none, 0);

            // The timer's own time
            struct itimerval time;
            printf("%d", alarm(10)); printf(" %d", alarm(20)); getitimer(ITIMER_REAL, &time);
            printf(" %d %d %d", time.it_value.tv_sec == 19 && time.it_value.tv_usec > 0, time.it_interval.tv_sec, time.it_interval.tv_usec);
            printf(" %d", alarm(0)); getitimer(ITIMER_REAL, &time); printf(" %d %d\n", time.it_value.tv_sec, time.it_value.tv_usec);
            printf("%s", end(setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 0 }, { 0, 1000000 } }, 0))); printf(" %s\n", end(setitimer(7, &time, 0)));
            setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 5000 }, { 0, 5000 } }, 0);
            while (count < 5) pause();
            after(0);
            printf("%d\n", last);
            count = last = 0;

            // A lock of a file
            int one = open("locked", O_RDWR | O_CREAT, 0600), two = open("locked", O_RDWR);
            flock(one, LOCK_EX);
            siginterrupt(SIGALRM, 1);
            every(20); tell("flock", ended(flock(two, LOCK_EX)));
            printf("%d\n", flock(two, LOCK_EX | LOCK_NB) == -1 && errno == EWOULDBLOCK);
            unlink("locked");

            // The stack for handlers is told again
            static char stack[65536];
            stack_t mine = { stack, 0, sizeof stack }, was;
            sigaltstack(0, &was); printf("%d", was.ss_flags == SS_DISABLE);
            sigaltstack(&mine, 0); sigaltstack(0, &was); printf(" %d %d %zu", was.ss_sp == stack, was.ss_flags, was.ss_size);
            mine.ss_flags = SS_DISABLE; sigaltstack(&mine, 0); sigaltstack(0, &was); printf(" %d\n", was.ss_flags == SS_DISABLE);
            printf("%s\n", end(ppoll(&entry, 1, &no, &none)));
            return 0;
        }
        """;

    private const string MasksOutput =
        """
        sigsuspend EINTR 1 141 10
        ppoll EINTR 1 141 10
        ppoll of nothing EINTR 1 141 10
        pselect EINTR 1 141 10
        epoll_pwait EINTR 1 141 10
        nothing 0 0 0 10
        sigsuspend EINTR 1 141 10
        ppoll EINTR 1 140 10
        epoll_pwait EINTR 1 140 10
        ppoll 1 0 0 10
        epoll_pwait 1 0 0 10
        unblocked 0 1 140 00
        sigtimedwait EAGAIN 0 0 11
        sigtimedwait EAGAIN 0 0 11
        12 12 1
        14 14
        14 14 1
        sigtimedwait EINTR 1 141 01
        0 10 1 0 0 20 0 0
        EINVAL EINVAL
        140
        flock EINTR 1 140 00
        1
        1 1 0 65536 1
        0

        """;

    private const string Threads =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <poll.h>
        #include <pthread.h>
        #include <semaphore.h>
        #include <signal.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/socket.h>
        #include <sys/time.h>
        #include <time.h>
        #include <unistd.h>

        static pthread_t main_, reader, taker;
        static int ends[2];
        static volatile int handled, ready;
        static pthread_t by;
        static sem_t done;

        static void handler(int signal) { by = pthread_self(); handled++; }

        static void moment(void) { nanosleep(&(struct timespec) { 0, 30000000 }, 0); }

        static void change(int how, int signal)
        {
            sigset_t set;
            sigemptyset(&set);
            sigaddset(&set, signal);
            pthread_sigmask(how, &set, 0);
        }

        static void *read_(void *argument)
        {
            char byte;
            ready = 1;
            long result = read(ends[0], &byte, 1);
            return (void *)(result < 0 ? -(long)errno : result);
        }

        static void *compute(void *argument)
        {
            // (a system call now and then, as programs make)
            ready = 1;
            while (!handled) getppid();
            return 0;
        }

        static void *take(void *argument)
        {
            sigset_t set;
            int signal = 0, sum = 0;
            sigemptyset(&set);
            sigaddset(&set, SIGUSR2);
            sigaddset(&set, SIGTERM);
            ready = 1;
            while (sigwait(&set, &signal) == 0 && signal != SIGTERM) { sum += signal; sem_post(&done); }
            return (void *)(long)sum;
        }

        static void *block(void *what)
        {
            struct pollfd entry = { ends[0], POLLIN };
            char byte;
            ready = 1;
            switch ((long)what) {
            case 0: read(ends[0], &byte, 1); break;
            case 1: poll(&entry, 1, -1); break;
            case 2: recv(ends[0], &byte, 1, 0); break;
            case 3: pause(); break;
            case 4: sleep(100); break;
            case 5: sem_wait(&done); break;
            }
            return 0;
        }

        static pthread_t begin(void *(*function)(void *), void *argument)
        {
            pthread_t thread;
            ready = 0;
            pthread_create(&thread, 0, function, argument);
            while (!ready) { }
            moment();
            return thread;
        }

        int main(void)
        {
            void *result;
            main_ = pthread_self();
            socketpair(AF_UNIX, SOCK_STREAM, 0, ends);
            sem_init(&done, 0, 0);
            struct sigaction action = { .sa_handler = handler };
            sigaction(SIGUSR1, &action, 0);

            // To one thread, which waits in the system
            reader = begin(read_, 0);
            printf("%d", pthread_kill(reader, SIGUSR1));
            pthread_join(reader, &result);
            printf(" %d %d %d\n", (long)result == -EINTR, handled, by == reader);

            // To the process: the first thread takes it, or another where that one blocks it
            reader = begin(read_, 0);
            handled = 0;
            kill(getpid(), SIGUSR1);
            printf("%d %d", handled, by == main_);
            change(SIG_BLOCK, SIGUSR1);
            kill(getpid(), SIGUSR1);
            pthread_join(reader, &result);
            printf(" %d %d %d\n", (long)result == -EINTR, handled, by == reader);

            // (a thread has the mask of the one that made it)
            reader = begin(read_, 0);
            handled = 0;
            pthread_kill(reader, SIGUSR1);
            moment();
            printf("%d", handled);
            change(SIG_UNBLOCK, SIGUSR1);
            printf(" %d", handled);
            write(ends[1], "x", 1);
            pthread_join(reader, &result);
            printf(" %ld\n", (long)result);

            // One that computes
            pthread_t busy = begin(compute, 0);
            change(SIG_BLOCK, SIGUSR1);
            kill(getpid(), SIGUSR1);
            pthread_join(busy, 0);
            printf("%d %d\n", handled, by == busy);

            // One that takes signals for all
            change(SIG_BLOCK, SIGUSR2);
            change(SIG_BLOCK, SIGTERM);
            taker = begin(take, 0);
            for (int i = 0; i < 3; i++) { kill(getpid(), SIGUSR2); sem_wait(&done); }
            kill(getpid(), SIGTERM);
            pthread_join(taker, &result);
            printf("%ld\n", (long)result);

            // A timer while the first thread joins, with a handler that does not end that
            signal(SIGALRM, handler);
            handled = 0;
            reader = begin(block, (void *)4);
            change(SIG_BLOCK, SIGALRM);
            change(SIG_UNBLOCK, SIGALRM);
            setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 0 }, { 0, 20000 } }, 0);
            pthread_t joined = begin(block, (void *)4);
            pthread_cancel(joined);
            pthread_join(joined, 0);
            // (the timer goes off on a thread of the host's, which may have its turn later than this one)
            for (time_t end = time(0) + 3; !handled && time(0) < end;) usleep(1000);
            printf("%d\n", handled);
            pthread_cancel(reader);
            pthread_join(reader, 0);

            // A cancelled thread, wherever it waits
            for (long i = 0; i <= 5; i++) {
                pthread_t thread = begin(block, (void *)i);
                pthread_cancel(thread);
                pthread_join(thread, &result);
                printf("%d", result == PTHREAD_CANCELED);
            }
            printf("\n");
            return 0;
        }
        """;

    private const string ThreadsOutput =
        """
        0 1 1 1
        1 1 1 2 1
        0 0 1
        1 1
        36
        1
        111111

        """;

    private const string Ends =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <pthread.h>
        #include <signal.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/socket.h>
        #include <sys/uio.h>
        #include <time.h>
        #include <unistd.h>

        static volatile int handled;
        static int ends[2], pipes[2];

        static void handler(int signal) { handled++; }
        static void moment(void) { nanosleep(&(struct timespec) { 0, 30000000 }, 0); }

        static void tell(long result) { printf("%ld %d %d\n", result, errno == EPIPE, handled); }

        static void change(int how, int signal)
        {
            sigset_t set;
            sigemptyset(&set);
            sigaddset(&set, signal);
            pthread_sigmask(how, &set, 0);
        }

        // Waits without being cancelled there: where it may not be, and in a call that is no place for it
        static void *forbids(void *argument)
        {
            char byte;
            pthread_setcancelstate(PTHREAD_CANCEL_DISABLE, 0);
            long result = read(pipes[0], &byte, 1);
            printf("%ld %c", result, byte);
            pthread_setcancelstate(PTHREAD_CANCEL_ENABLE, 0);
            pthread_testcancel();
            return 0;
        }

        static void *reads(void *argument)
        {
            char bytes[4] = "";
            FILE *file = fdopen(dup(pipes[0]), "r");
            long result = fread(bytes, 1, 3, file);
            printf("%ld %s %d", result, bytes, ferror(file));
            pthread_testcancel();
            return 0;
        }

        int main(void)
        {
            // What is written to a closed end, by a call and in one that says that it wants no signal
            socketpair(AF_UNIX, SOCK_STREAM, 0, ends);
            pipe(pipes);
            close(ends[1]);
            close(pipes[0]);
            signal(SIGPIPE, handler);
            tell(write(pipes[1], "x", 1));
            tell(send(ends[0], "x", 1, 0));
            tell(send(ends[0], "x", 1, MSG_NOSIGNAL));
            change(SIG_BLOCK, SIGPIPE);
            tell(writev(ends[0], &(struct iovec) { "x", 1 }, 1));
            change(SIG_UNBLOCK, SIGPIPE);
            printf("%d\n", handled);
            signal(SIGPIPE, SIG_IGN);
            tell(write(ends[0], "x", 1));
            fflush(stdout);
            close(pipes[1]);

            pipe(pipes);
            void *(*functions[])(void *) = { forbids, reads };
            for (int i = 0; i < 2; i++) {
                pthread_t thread;
                void *result;
                pthread_create(&thread, 0, functions[i], 0);
                moment();
                pthread_cancel(thread);
                moment();
                write(pipes[1], "abc", i ? 3 : 1);
                pthread_join(thread, &result);
                printf(" %d\n", result == PTHREAD_CANCELED);
            }
            return 0;
        }
        """;

    private const string EndsOutput =
        """
        -1 1 1
        -1 1 2
        -1 1 2
        -1 1 2
        3
        -1 1 3
        1 a 1
        3 abc 0 1

        """;

    private const string Often =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <pthread.h>
        #include <signal.h>
        #include <stdio.h>
        #include <sys/time.h>
        #include <unistd.h>

        enum { Bytes = 20000, Turns = 5000 };
        static volatile long handled;
        static int ends[2];
        static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
        static pthread_cond_t changed = PTHREAD_COND_INITIALIZER;
        static long turn;

        static void handler(int signal) { handled++; }

        static void *writes(void *argument)
        {
            for (long i = 0; i < Bytes; i++) {
                unsigned char byte = i * 7;
                while (write(ends[1], &byte, 1) != 1) if (errno != EINTR) return "write";
                if (i % 50 == 0) usleep(100);
            }
            return 0;
        }

        static void *plays(void *argument)
        {
            for (int i = 0; i < Turns; i++) {
                pthread_mutex_lock(&lock);
                while (turn % 2 != (long)argument) pthread_cond_wait(&changed, &lock);
                turn++;
                pthread_cond_broadcast(&changed);
                pthread_mutex_unlock(&lock);
            }
            return 0;
        }

        // A timer of a millisecond goes off as threads read, write and wait for each other
        int main(void)
        {
            pipe(ends);
            for (int flags = 0; flags <= SA_RESTART; flags += SA_RESTART) {
                struct sigaction action = { .sa_handler = handler, .sa_flags = flags };
                long wrong = 0, interrupted = 0;
                pthread_t threads[3];
                turn = handled = 0;
                sigaction(SIGALRM, &action, 0);
                setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 1000 }, { 0, 1000 } }, 0);
                pthread_create(&threads[0], 0, writes, 0);
                pthread_create(&threads[1], 0, plays, (void *)0);
                pthread_create(&threads[2], 0, plays, (void *)1);
                for (long i = 0; i < Bytes; i++) {
                    unsigned char byte;
                    long result;
                    while ((result = read(ends[0], &byte, 1)) != 1) {
                        if (result == 0 || errno != EINTR) return 1;
                        interrupted++;
                    }
                    wrong += byte != (unsigned char)(i * 7);
                }
                for (int i = 0; i < 3; i++) {
                    void *error;
                    pthread_join(threads[i], &error);
                    if (error) return 2;
                }
                setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 0 }, { 0, 0 } }, 0);
                printf("%ld %ld %d %d\n", wrong, turn, handled > 10, flags ? interrupted == 0 : 1);
            }
            return 0;
        }
        """;

    private const string OftenOutput =
        """
        0 10000 1 1
        0 10000 1 1

        """;

    /// <summary>
    /// Which of several threads a signal is for, and what becomes of the call that it comes into: one with a result is not
    /// undone by a cancellation, and one that waits begins anew where Linux has it so.
    /// </summary>
    private const string Chosen =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <pthread.h>
        #include <semaphore.h>
        #include <signal.h>
        #include <stdio.h>
        #include <sys/ioctl.h>
        #include <sys/syscall.h>
        #include <time.h>
        #include <unistd.h>

        static volatile sig_atomic_t first, second, waiting;
        static int ends[2];
        static sem_t asked;

        static void on_first(int signal)
        {
            // (the other signal is blocked here: it is for the other thread)
            for (int i = 0; i < 2000 && !second; i++) usleep(1000);
            first = 1;
        }
        static void on_second(int signal) { second = 1; }
        static void nothing(int signal) { }

        static void change(int how, int one, int other)
        {
            sigset_t set;
            sigemptyset(&set);
            sigaddset(&set, one);
            sigaddset(&set, other);
            pthread_sigmask(how, &set, 0);
        }

        static void *take_one(void *unused)
        {
            sigset_t set;
            int signal = 0;
            sigemptyset(&set);
            sigaddset(&set, SIGUSR1);
            sigaddset(&set, SIGUSR2);
            __atomic_add_fetch(&waiting, 1, __ATOMIC_SEQ_CST);
            // (within a time, so that one that is not woken is seen and not waited for)
            signal = sigtimedwait(&set, 0, &(struct timespec) { 2, 0 });
            // (the end of this thread would have the other look as well)
            __atomic_add_fetch(&waiting, 1, __ATOMIC_SEQ_CST);
            while (waiting < 4) usleep(100);
            return (void *)(long)signal;
        }

        static void *run_handlers(void *unused)
        {
            change(SIG_UNBLOCK, SIGUSR1, SIGUSR2);
            __atomic_add_fetch(&waiting, 1, __ATOMIC_SEQ_CST);
            for (int i = 0; i < 3000 && !(first && second); i++) usleep(1000);
            return 0;
        }

        static void *wait_for(void *with_time)
        {
            static int word;
            waiting = 1;
            if (!with_time) return (void *)(long)(sem_wait(&asked) ? errno : 0);
            return (void *)(long)(syscall(SYS_futex, &word, 0, 0, &(struct timespec) { 2, 0 }) ? errno : 0);
        }

        static void *read_bytes(void *count)
        {
            char byte;
            while (read(ends[0], &byte, 1) == 1) ++*(volatile int *)count;
            return 0;
        }

        int main(void)
        {
            pthread_t one, other;
            void *result, *results;

            // Two that wait for the same signals: each has one of them
            change(SIG_BLOCK, SIGUSR1, SIGUSR2);
            int right = 0;
            for (int i = 0; i < 50; i++) {
                waiting = 0;
                pthread_create(&one, 0, take_one, 0);
                pthread_create(&other, 0, take_one, 0);
                while (waiting < 2) { }
                if (i % 2) usleep(500);
                kill(getpid(), SIGUSR1);
                kill(getpid(), SIGUSR2);
                pthread_join(one, &result);
                pthread_join(other, &results);
                if ((long)result + (long)results != SIGUSR1 + SIGUSR2) break;
                right++;
            }
            printf("each has one: %d\n", right);

            // What a program says of a signal that it sends itself
            siginfo_t told = { .si_signo = SIGUSR1, .si_errno = 5, .si_code = SI_QUEUE };
            told.si_value.sival_int = 6;
            syscall(SYS_rt_sigqueueinfo, getpid(), SIGUSR1, &told);
            told = (siginfo_t) { 0 };
            sigset_t set;
            sigemptyset(&set);
            sigaddset(&set, SIGUSR1);
            sigwaitinfo(&set, &told);
            printf("told: %d %d %d\n", told.si_errno, told.si_code, told.si_value.sival_int);

            // A handler that blocks the signal that came with its own leaves that to the other thread
            struct sigaction action = { .sa_handler = on_first };
            sigaddset(&action.sa_mask, SIGUSR2);
            sigaction(SIGUSR1, &action, 0);
            signal(SIGUSR2, on_second);
            waiting = 0;
            pthread_create(&one, 0, run_handlers, 0);
            pthread_create(&other, 0, run_handlers, 0);
            while (waiting < 2) { }
            kill(getpid(), SIGUSR1);
            kill(getpid(), SIGUSR2);
            pthread_join(one, 0);
            pthread_join(other, 0);
            printf("handlers: %d %d\n", first, second);

            // A wait without a time begins anew with SA_RESTART, one with a time does not. (The C library passes EINTR on once
            // there is any handler without it.)
            signal(SIGUSR2, nothing);
            action = (struct sigaction) { .sa_handler = nothing };
            sigaction(SIGUSR1, &action, 0);
            change(SIG_UNBLOCK, SIGUSR1, SIGUSR2);
            sem_init(&asked, 0, 0);
            for (int with_time = 0; with_time < 2; with_time++) {
                waiting = 0;
                pthread_create(&one, 0, wait_for, with_time ? (void *)&waiting : 0);
                while (!waiting) { }
                usleep(20000);
                pthread_kill(one, SIGUSR2);
                usleep(20000);
                sem_post(&asked);
                pthread_join(one, &result);
                printf("%s\n", !result ? "taken" : (long)result == EINTR ? "EINTR" : "another");
            }

            // What a thread has read when it is cancelled it has: its next call is the one that ends it
            int lost = 0;
            pipe(ends);
            for (int i = 0; i < 1500; i++) {
                static volatile int count;
                int left, written = 0;
                count = 0;
                pthread_create(&one, 0, read_bytes, (void *)&count);
                for (int turn = 0; turn < 20 + i % 20; turn++) written += write(ends[1], "x", 1);
                pthread_cancel(one);
                pthread_join(one, &result);
                ioctl(ends[0], FIONREAD, &left);
                lost += result != PTHREAD_CANCELED || count + left != written;
                for (char byte; left > 0; left--) read(ends[0], &byte, 1);
            }
            printf("lost: %d\n", lost);
        }
        """;

    private const string ChosenOutput =
        """
        each has one: 50
        told: 5 -1 6
        handlers: 1 1
        taken
        EINTR
        lost: 0

        """;

    private const string Computes =
        """
        #include <errno.h>
        #include <setjmp.h>
        #include <signal.h>
        #include <stdatomic.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <sys/time.h>
        #include <unistd.h>

        static volatile sig_atomic_t stop, calls;
        static volatile char stop_as_char;
        static atomic_int stop_as_atomic;
        static volatile double stop_as_double;
        static volatile struct several { long unused[8], stop; } stop_as_one_of;
        static volatile int *given;
        static struct work { int unused; volatile int stop; } *work;
        static sigjmp_buf back;
        static int jumps;

        // Has the timer end after so many milliseconds, and then as often
        static void timer(int first, int then)
        {
            struct itimerval time = { { 0, then * 1000 }, { 0, first * 1000 } };
            setitimer(ITIMER_REAL, &time, 0);
        }

        static void handler(int signal)
        {
            calls++;
            if (jumps) siglongjmp(back, signal);
            stop = 1;
            stop_as_char = 1;
            atomic_store(&stop_as_atomic, 1);
            work->stop = 1;
            stop_as_double = 1;
            stop_as_one_of.stop = 1;
            if (given) *given = 1;
        }

        static void reset(void)
        {
            calls = 0; stop = 0; stop_as_char = 0; atomic_store(&stop_as_atomic, 0); work->stop = 0;
            stop_as_double = 0; stop_as_one_of.stop = 0;
        }

        __attribute__((noinline)) static int is_stopped(void) { return stop; }

        __attribute__((noinline)) static unsigned until_own(unsigned x)
        {
            volatile int own = 0;
            given = &own;
            timer(20, 0);
            while (!own) x = x * 5 + 1;
            given = 0;
            return x;
        }

        static unsigned step(unsigned x) { return x * 1664525 + 1013904223; }

        // Every loop here ends by what the handler writes, and makes no system call
        int main(void)
        {
            work = calloc(1, sizeof *work);
            signal(SIGALRM, handler);
            signal(SIGUSR1, handler);
            unsigned x = 1;
            timer(20, 0);
            while (!stop) x = step(x);
            printf("variable %d\n", calls);
            reset(); timer(20, 0);
            while (!stop_as_char) x = step(x);
            printf("of a byte %d\n", calls);
            reset(); timer(20, 0);
            while (!atomic_load_explicit(&stop_as_atomic, memory_order_relaxed)) x = step(x);
            printf("atomic %d\n", calls);
            reset(); timer(20, 0);
            while (!work->stop) x = step(x);
            printf("by its address %d\n", calls);
            reset(); timer(20, 0);
            while (!is_stopped()) x = step(x);
            printf("in a function %d\n", calls);
            reset(); timer(20, 0);
            while (stop_as_double == 0) x = step(x);
            printf("of a double %d\n", calls);
            reset(); timer(20, 0);
            for (struct several copy = { 0 }; !copy.stop; copy = stop_as_one_of) x = step(x);
            printf("of a whole structure %d\n", calls);
            reset(); x = until_own(x);
            printf("of the function's own %d\n", calls);
            reset(); timer(2, 2);
            while (calls < 20) x = step(x);
            timer(0, 0);
            printf("many %d\n", calls >= 20);

            // The error of a call stays through a handler
            reset(); errno = 0; close(-1); timer(20, 0);
            while (!stop) x = step(x);
            printf("error %d\n", errno == EBADF);

            // A handler that jumps out of the loop
            reset(); jumps = 1;
            int jumped = sigsetjmp(back, 1);
            if (!jumped) {
                timer(20, 0);
                for (;;) if (stop) break;
            }

            jumps = 0;
            printf("jumped %d %d %d\n", jumped == SIGALRM, calls, stop);

            // One that is blocked does not come, however often the program looks
            sigset_t set, none, come;
            sigemptyset(&none);
            sigemptyset(&set);
            sigaddset(&set, SIGUSR1);
            sigaddset(&set, SIGALRM);
            sigprocmask(SIG_BLOCK, &set, 0);
            reset();
            raise(SIGUSR1);
            timer(5, 0);
            do sigpending(&come); while (!sigismember(&come, SIGALRM));
            for (int i = 0; i < 1000; i++) if (stop) break;
            printf("blocked %d", calls);
            sigprocmask(SIG_SETMASK, &none, 0);
            printf(" %d\n", calls);
            return x == 0;
        }
        """;

    private const string ComputesOutput =
        """
        variable 1
        of a byte 1
        atomic 1
        by its address 1
        in a function 1
        of a double 1
        of a whole structure 1
        of the function's own 1
        many 1
        error 1
        jumped 1 1 0
        blocked 0 2

        """;

    private const string Computers =
        """
        #include <pthread.h>
        #include <signal.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <unistd.h>

        static volatile sig_atomic_t calls, by_worker, never;
        static pthread_t worker;

        static void handler(int signal)
        {
            calls++;
            if (pthread_equal(pthread_self(), worker)) by_worker++;
        }

        // Makes no system call until the handler has run in this thread
        static void *compute(void *unused)
        {
            unsigned x = 1;
            while (!by_worker) x = x * 1664525 + 1013904223;
            return 0;
        }

        static void *leave(void *unused)
        {
            usleep(2000);
            exit(0);
        }

        int main(void)
        {
            signal(SIGUSR1, handler);
            signal(SIGUSR2, handler);
            for (int i = 0; i < 100; i++) {
                by_worker = calls = 0;
                pthread_create(&worker, 0, compute, 0);
                if (i % 10 == 0) usleep(2000);
                pthread_kill(worker, SIGUSR1);
                pthread_join(worker, 0);
                if (by_worker != 1 || calls != 1) return 1;
            }

            printf("to a thread\n");

            // One that this thread does not take, though it looks for it as well, is the other's
            sigset_t set;
            sigemptyset(&set);
            sigaddset(&set, SIGUSR2);
            for (int i = 0; i < 100; i++) {
                by_worker = calls = 0;
                pthread_create(&worker, 0, compute, 0);
                pthread_sigmask(SIG_BLOCK, &set, 0);
                kill(getpid(), SIGUSR2);
                while (!by_worker) { }
                pthread_join(worker, 0);
                if (by_worker != 1 || calls != 1) return 2;
                pthread_sigmask(SIG_UNBLOCK, &set, 0);
            }

            printf("to the program\n");

            // The program ends by another thread while this one computes
            pthread_create(&worker, 0, leave, 0);
            while (!never) { }
            return 3;
        }
        """;

    private const string ComputersOutput =
        """
        to a thread
        to the program

        """;

    /// <summary>The descriptors of Linux, and the host's own as they are over the sockets of the other systems.</summary>
    private const string Reads =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <poll.h>
        #include <signal.h>
        #include <stddef.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/epoll.h>
        #include <sys/mman.h>
        #include <sys/select.h>
        #include <sys/signalfd.h>
        #include <sys/stat.h>
        #include <sys/syscall.h>
        #include <sys/time.h>
        #include <unistd.h>

        static int fd, calls;

        static void say(const char *name, long result)
        {
            int error = errno;
            if (result >= 0) printf("%s %ld\n", name, result);
            else printf("%s %s\n", name, error == EINTR ? "EINTR" : error == EAGAIN ? "EAGAIN" : error == EINVAL ? "EINVAL" : error == EBADF ? "EBADF" : error == EFAULT ? "EFAULT" : strerror(error));
        }

        // Where a system call finds nothing: after the end of a memory of the program's own, whose addresses are small, and else
        // in a page that may not be read. (It is a file's, since that of no file always may on Windows)
        static char *no_room(void)
        {
            if ((unsigned long)&calls >> 32 == 0) return (char *)(1L << 40);
            int file = open("page", O_RDWR | O_CREAT, 0600);
            ftruncate(file, 4096);
            char *page = mmap(0, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE, file, 0);
            mprotect(page, 4096, PROT_NONE);
            close(file);
            return page;
        }

        static sigset_t set_of(int one, int other, int third)
        {
            sigset_t set;
            sigemptyset(&set);
            if (one) sigaddset(&set, one);
            if (other) sigaddset(&set, other);
            if (third) sigaddset(&set, third);
            return set;
        }

        static int is_ready(int of)
        {
            struct pollfd entry = { of, POLLIN | POLLOUT, 0 };
            int count = poll(&entry, 1, 0);
            return count < 0 ? -1 : count == 0 ? 0 : entry.revents;
        }

        // Reads what there is, and tells of each
        static void read_all(const char *name, int of)
        {
            struct signalfd_siginfo found[8];
            memset(found, 0x55, sizeof found);
            long size = read(of, found, sizeof found);
            say(name, size);
            for (int i = 0; i < size / (long)sizeof *found; i++) {
                struct signalfd_siginfo *s = &found[i];
                int other = 0;
                for (unsigned k = offsetof(struct signalfd_siginfo, ssi_utime); k < sizeof *s; k++) other |= ((char *)s)[k];
                printf("  %s%d code %d process %s user %s int %d ptr %d others %d\n", s->ssi_signo >= SIGRTMIN ? "RT" : "", s->ssi_signo >= SIGRTMIN ? s->ssi_signo - SIGRTMIN : s->ssi_signo,
                    s->ssi_code, s->ssi_pid == getpid() ? "own" : s->ssi_pid ? "?" : "none", s->ssi_uid == (s->ssi_code == SI_KERNEL ? 0 : getuid()) ? "right" : "?",
                    s->ssi_int, (int)s->ssi_ptr, other | s->ssi_errno | s->ssi_fd | s->ssi_tid | s->ssi_band | s->ssi_overrun | s->ssi_trapno | s->ssi_status);
            }
        }

        static void timer(int first, int then)
        {
            struct itimerval time = { { 0, then * 1000 }, { 0, first * 1000 } };
            setitimer(ITIMER_REAL, &time, 0);
        }

        static void handler(int signal) { calls++; if (signal == SIGALRM) kill(getpid(), SIGUSR1); }

        int main(void)
        {
            setvbuf(stdout, 0, _IONBF, 0);
            sigset_t all = set_of(SIGUSR1, SIGUSR2, SIGRTMIN), blocked = all, other;
            sigaddset(&blocked, SIGALRM);
            sigaddset(&blocked, SIGURG);
            sigprocmask(SIG_BLOCK, &blocked, 0);

            // What has come is there to be read, in the order in which it would be taken
            fd = signalfd(-1, &all, SFD_NONBLOCK | SFD_CLOEXEC);
            printf("made %d\n", fd > 2);
            read_all("nothing", fd);
            say("ready", is_ready(fd));
            kill(getpid(), SIGUSR1);
            say("ready", is_ready(fd));
            kill(getpid(), SIGUSR1);
            sigqueue(getpid(), SIGRTMIN, (union sigval){ .sival_int = 7 });
            sigqueue(getpid(), SIGRTMIN, (union sigval){ .sival_int = 8 });
            raise(SIGUSR2);
            read_all("several", fd);
            say("ready", is_ready(fd));
            sigpending(&other);
            printf("pending %d %d\n", sigismember(&other, SIGUSR1), sigismember(&other, SIGRTMIN));

            // As many as there is room for
            char room[1024], *nowhere = no_room();
            say("small", read(fd, room, 127));
            kill(getpid(), SIGUSR1);
            kill(getpid(), SIGUSR2);
            say("small", read(fd, room, 127));
            say("nowhere", read(fd, nowhere, 128));
            say("one", read(fd, room, 255));
            say("ready", is_ready(fd));
            read_all("rest", fd);
            say("write", write(fd, room, 8));
            say("ready", is_ready(fd));

            // What it is
            struct stat status;
            fstat(fd, &status);
            printf("flags %d %d mode %o\n", fcntl(fd, F_GETFL) & (O_ACCMODE | O_NONBLOCK), fcntl(fd, F_GETFD), status.st_mode);

            // With others that are waited for
            int epoll = epoll_create1(0), ends[2];
            pipe(ends);
            struct epoll_event event = { EPOLLIN, { .fd = fd } }, seen[4];
            say("add", epoll_ctl(epoll, EPOLL_CTL_ADD, fd, &event));
            event.data.fd = ends[0];
            epoll_ctl(epoll, EPOLL_CTL_ADD, ends[0], &event);
            say("epoll", epoll_wait(epoll, seen, 4, 0));
            kill(getpid(), SIGUSR1);
            say("epoll", epoll_wait(epoll, seen, 4, -1));
            printf("its own %d %d\n", seen[0].data.fd == fd, seen[0].events);
            say("again", epoll_wait(epoll, seen, 4, 0));
            read_all("read", fd);
            say("epoll", epoll_wait(epoll, seen, 4, 0));
            event = (struct epoll_event){ EPOLLIN | EPOLLET, { .fd = fd } };
            epoll_ctl(epoll, EPOLL_CTL_MOD, fd, &event);
            kill(getpid(), SIGUSR1);
            say("edge", epoll_wait(epoll, seen, 4, 0));
            say("edge", epoll_wait(epoll, seen, 4, 0));
            kill(getpid(), SIGUSR2);
            say("edge", epoll_wait(epoll, seen, 4, 0));
            read_all("read", fd);
            fd_set reads;
            FD_ZERO(&reads);
            FD_SET(fd, &reads);
            say("select", select(fd + 1, &reads, 0, 0, &(struct timeval){ 0, 1000 }));
            kill(getpid(), SIGUSR1);
            FD_SET(fd, &reads);
            say("select", select(fd + 1, &reads, 0, 0, 0));

            // What it is for can be changed, for all of its descriptors
            int twin = dup(fd);
            other = set_of(SIGUSR2, 0, 0);
            printf("same %d\n", signalfd(fd, &other, 0) == fd);
            say("ready", is_ready(twin));
            read_all("changed", twin);
            kill(getpid(), SIGUSR2);
            read_all("changed", twin);
            printf("same %d\n", signalfd(twin, &all, 0) == twin);
            say("ready", is_ready(fd));
            close(fd);
            read_all("twin", twin);
            fd = twin;

            // Whoever else takes a signal leaves nothing to be read
            kill(getpid(), SIGUSR1);
            other = set_of(SIGUSR1, 0, 0);
            say("sigwaitinfo", sigwaitinfo(&other, 0) == SIGUSR1);
            say("ready", is_ready(fd));
            kill(getpid(), SIGUSR1);
            signal(SIGUSR1, SIG_IGN);
            say("ignored", is_ready(fd));
            kill(getpid(), SIGUSR1);
            say("ignored", is_ready(fd));
            read(fd, room, sizeof room);
            signal(SIGUSR1, handler);
            kill(getpid(), SIGUSR1);
            say("handled", is_ready(fd));
            sigprocmask(SIG_UNBLOCK, &other, 0);
            say("handled", is_ready(fd));
            printf("calls %d\n", calls);
            sigprocmask(SIG_BLOCK, &other, 0);

            // One that nothing is done about has come only where it is blocked
            other = set_of(SIGURG, 0, 0);
            int urgent = signalfd(-1, &other, SFD_NONBLOCK);
            kill(getpid(), SIGURG);
            read_all("urgent", urgent);
            sigprocmask(SIG_UNBLOCK, &other, 0);
            kill(getpid(), SIGURG);
            read_all("urgent", urgent);
            close(urgent);

            // One waits for what comes
            other = set_of(SIGALRM, SIGUSR1, 0);
            int waits = signalfd(-1, &other, 0);
            timer(20, 0);
            read_all("alarm", waits);
            timer(20, 0);
            struct pollfd entry = { waits, POLLIN, 0 };
            say("poll", poll(&entry, 1, -1));
            read_all("alarm", waits);
            timer(5, 5);
            int ticks = 0;
            while (ticks < 5) ticks += read(waits, room, 128) == 128;
            timer(0, 0);
            printf("ticks %d\n", ticks);
            fcntl(waits, F_SETFL, O_NONBLOCK);
            while (read(waits, room, 128) == 128);
            say("empty", read(waits, room, 128));
            fcntl(waits, F_SETFL, 0);

            // A handler ends the wait, or not
            other = set_of(SIGUSR1, 0, 0);
            signalfd(waits, &other, 0);
            struct sigaction action = { .sa_handler = handler };
            sigaction(SIGALRM, &action, 0);
            other = set_of(SIGALRM, 0, 0);
            sigprocmask(SIG_UNBLOCK, &other, 0);
            long result;
            do {
                // (a handler that ran before the call has not ended it, but has sent what it reads)
                timer(20, 0);
                result = read(waits, room, 128);
            } while (result == 128);
            say("interrupted", result);
            say("then", read(waits, room, 128));
            action.sa_flags = SA_RESTART;
            sigaction(SIGALRM, &action, 0);
            timer(20, 0);
            say("restarted", read(waits, room, 128));

            // What is wrong
            say("flags", signalfd(-1, &all, 1));
            say("closed", signalfd(99, &all, 0));
            say("pipe", signalfd(ends[0], &all, 0));
            say("counter", signalfd(epoll, &all, 0));
            say("size", syscall(SYS_signalfd4, -1, &all, 4, 0));
            say("nowhere", syscall(SYS_signalfd4, -1, nowhere, 8, 0));
            sigfillset(&other);
            say("all", signalfd(waits, &other, 0) == waits);
            kill(getpid(), SIGUSR2);
            read_all("all", waits);
            return 0;
        }
        """;

    private const string ReadsOutput =
        """
        made 1
        nothing EAGAIN
        ready 0
        ready 1
        several 512
          12 code -6 process own user right int 0 ptr 0 others 0
          10 code 0 process own user right int 0 ptr 0 others 0
          RT0 code -1 process own user right int 7 ptr 7 others 0
          RT0 code -1 process own user right int 8 ptr 8 others 0
        ready 0
        pending 0 0
        small EINVAL
        small EINVAL
        nowhere EFAULT
        one 128
        ready 0
        rest EAGAIN
        write EINVAL
        ready 0
        flags 2050 1 mode 600
        add 0
        epoll 0
        epoll 1
        its own 1 1
        again 1
        read 128
          10 code 0 process own user right int 0 ptr 0 others 0
        epoll 0
        edge 1
        edge 0
        edge 1
        read 256
          10 code 0 process own user right int 0 ptr 0 others 0
          12 code 0 process own user right int 0 ptr 0 others 0
        select 0
        select 1
        same 1
        ready 0
        changed EAGAIN
        changed 128
          12 code 0 process own user right int 0 ptr 0 others 0
        same 1
        ready 1
        twin 128
          10 code 0 process own user right int 0 ptr 0 others 0
        sigwaitinfo 1
        ready 0
        ignored 0
        ignored 1
        handled 1
        handled 0
        calls 1
        urgent 128
          23 code 0 process own user right int 0 ptr 0 others 0
        urgent EAGAIN
        alarm 128
          14 code 128 process none user right int 0 ptr 0 others 0
        poll 1
        alarm 128
          14 code 128 process none user right int 0 ptr 0 others 0
        ticks 5
        empty EAGAIN
        interrupted EINTR
        then 128
        restarted 128
        flags EINVAL
        closed EBADF
        pipe EINVAL
        counter EINVAL
        size EINVAL
        nowhere EFAULT
        all 1
        all 128
          12 code 0 process own user right int 0 ptr 0 others 0

        """;

    /// <summary>Waits that are over by what is not enough, or by what another thread gets: they go on, and a signal ends them.</summary>
    private const string Contended =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <poll.h>
        #include <pthread.h>
        #include <sched.h>
        #include <signal.h>
        #include <stdint.h>
        #include <stdio.h>
        #include <sys/eventfd.h>
        #include <sys/socket.h>
        #include <sys/time.h>
        #include <sys/un.h>
        #include <time.h>
        #include <unistd.h>

        static volatile int handled, turns, over;
        static int counter, ends[2];

        static void handler(int signal) { handled++; }
        static void moment(void) { nanosleep(&(struct timespec) { 0, 30000000 }, 0); }

        static void on(int signal, int flags)
        {
            struct sigaction action = { .sa_handler = handler, .sa_flags = flags };
            sigaction(signal, &action, 0);
        }

        // Again and again until it is told to stop: one signal alone may come before the call has begun to wait
        static void rings(int microseconds)
        {
            struct itimerval timer = { { 0, microseconds }, { 0, microseconds } };
            setitimer(ITIMER_REAL, &timer, 0);
        }

        static void *reads_later(void *unused)
        {
            uint64_t value;
            while (!handled) moment();
            moment();
            read(counter, &value, 8);
            return 0;
        }

        static void *reads(void *unused)
        {
            char byte;
            while (!over) if (read(ends[0], &byte, 1) == 1) turns++;
            return 0;
        }

        int main(void)
        {
            // A counter with room for one
            uint64_t value = UINT64_MAX - 2, two = 2, one = 1;
            pthread_t threads[2];
            counter = eventfd(0, 0);
            write(counter, &value, 8);
            struct pollfd entry = { counter, POLLOUT };
            printf("%d", poll(&entry, 1, 0));

            // and two to be written: a signal ends the wait,
            on(SIGALRM, 0);
            rings(20000);
            long result = write(counter, &two, 8);
            int error = errno;
            rings(0);
            printf(" %ld %d %d\n", result, error == EINTR, handled > 0);

            // or its handler is called, and it goes on until there is room
            on(SIGALRM, SA_RESTART);
            handled = 0;
            rings(20000);
            pthread_create(threads, 0, reads_later, 0);
            result = write(counter, &two, 8);
            rings(0);
            printf("%ld %d", result, handled > 0);
            pthread_join(threads[0], 0);
            read(counter, &value, 8);
            printf(" %d\n", (int)value);

            // A socket whose receiver has no room for another message (Windows has no such sockets)
            struct sockaddr_un address = { AF_UNIX, "receiver" };
            int from = socket(AF_UNIX, SOCK_DGRAM, 0), to = socket(AF_UNIX, SOCK_DGRAM, 0);
            result = from == -1 ? -1 : bind(to, (struct sockaddr *)&address, sizeof address);
            on(SIGALRM, 0);
            handled = 0;
            rings(20000);
            if (from == -1) while (!handled) { } else while ((result = sendto(from, ends, 8, 0, (struct sockaddr *)&address, sizeof address)) == 8) { }
            rings(0);
            printf("%ld %d\n", result, handled > 0);

            // A signal comes to one of two readers with a byte, which the other may get: its handler is called all the same
            on(SIGUSR1, SA_RESTART);
            on(SIGUSR2, 0);
            socketpair(AF_UNIX, SOCK_STREAM, 0, ends);
            for (int i = 0; i < 2; i++) pthread_create(&threads[i], 0, reads, 0);
            int missed = 0;
            for (int i = 0; i < 2000 && !missed; i++) {
                int before = handled, turn = turns;
                write(ends[1], "x", 1);
                pthread_kill(threads[i & 1], SIGUSR1);
                for (int n = 0; (handled == before || turns == turn) && !missed; n++) if (n < 1000) sched_yield(); else { usleep(1000); missed = n > 4000; }
            }
            printf("%d\n", missed);
            over = 1;
            write(ends[1], "xx", 2);
            return 0;
        }
        """;

    private const string ContendedOutput =
        """
        1 -1 1 1
        8 1 2
        -1 1
        0

        """;

    private const string Readers =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <pthread.h>
        #include <signal.h>
        #include <stdio.h>
        #include <sys/epoll.h>
        #include <sys/signalfd.h>
        #include <sys/syscall.h>
        #include <sys/time.h>
        #include <unistd.h>

        enum { Times = 500 };
        static int reads, epoll, answers[2];

        // Reads what is sent to the process, and to it alone
        static void *reader(void *unused)
        {
            struct signalfd_siginfo found;
            for (long i = 0; i < Times; i++) {
                if (read(reads, &found, sizeof found) != sizeof found || found.ssi_signo != SIGUSR1) return "read";
                write(answers[1], "r", 1);
            }

            // Waits for it among others
            for (long i = 0; i < Times; i++) {
                struct epoll_event event;
                if (epoll_wait(epoll, &event, 1, -1) != 1 || read(reads, &found, sizeof found) != sizeof found || found.ssi_signo != SIGUSR2) return "epoll";
                write(answers[1], "r", 1);
            }

            return 0;
        }

        static void *one_of_several(void *unused)
        {
            struct signalfd_siginfo found;
            while (read(reads, &found, sizeof found) == sizeof found) {
                write(answers[1], found.ssi_signo == SIGUSR1 ? "s" : "e", 1);
                if (found.ssi_signo != SIGUSR1) break;
            }

            return 0;
        }

        static volatile sig_atomic_t calls, begun, ended;

        static void handler(int signal) { calls++; }

        static void *interrupted(void *unused)
        {
            struct signalfd_siginfo found;
            begun = 1;
            long result = read(reads, &found, sizeof found);
            ended = 1;
            return result < 0 && errno == EINTR ? "EINTR" : "read";
        }

        int main(void)
        {
            sigset_t set;
            sigemptyset(&set);
            sigaddset(&set, SIGUSR1);
            sigaddset(&set, SIGUSR2);
            sigaddset(&set, SIGALRM);
            pthread_sigmask(SIG_BLOCK, &set, 0);
            sigdelset(&set, SIGALRM);
            reads = signalfd(-1, &set, 0);
            epoll = epoll_create1(0);
            struct epoll_event event = { EPOLLIN };
            epoll_ctl(epoll, EPOLL_CTL_ADD, reads, &event);
            pipe(answers);

            // (a timer beside it, that nobody reads)
            struct itimerval time = { { 0, 1000 }, { 0, 1000 } };
            setitimer(ITIMER_REAL, &time, 0);
            pthread_t thread;
            pthread_create(&thread, 0, reader, 0);
            char answer;
            int done = 0;
            for (int i = 0; i < Times; i++) {
                if (i % 2) kill(getpid(), SIGUSR1);
                else pthread_kill(thread, SIGUSR1);
                done += read(answers[0], &answer, 1) == 1;
            }

            for (int i = 0; i < Times; i++) {
                kill(getpid(), SIGUSR2);
                done += read(answers[0], &answer, 1) == 1;
            }

            void *wrong;
            pthread_join(thread, &wrong);
            printf("%d %s\n", done, wrong ? (char *)wrong : "right");

            // Several that read the same share what comes, until each has read that it is to end
            pthread_t several[4];
            for (int i = 0; i < 4; i++) pthread_create(&several[i], 0, one_of_several, 0);
            done = 0;
            for (int i = 0; i < Times; i++) {
                kill(getpid(), SIGUSR1);
                done += read(answers[0], &answer, 1) == 1 && answer == 's';
            }

            for (int i = 0; i < 4; i++) {
                kill(getpid(), SIGUSR2);
                done += read(answers[0], &answer, 1) == 1 && answer == 'e';
            }

            for (int i = 0; i < 4; i++) pthread_join(several[i], 0);
            printf("%d\n", done);

            // One that has come to this thread is nothing that another can read, whose handlers are called while it waits
            struct sigaction action = { .sa_handler = handler };
            sigaction(SIGURG, &action, 0);
            pthread_kill(pthread_self(), SIGUSR2);
            pthread_create(&thread, 0, interrupted, 0);
            while (!begun) { }
            usleep(20000);
            pthread_kill(thread, SIGURG);
            for (int i = 0; i < 2000 && !ended; i++) usleep(1000);
            printf("%s", ended ? "" : "late ");
            struct signalfd_siginfo found;
            read(reads, &found, sizeof found);
            pthread_join(thread, &wrong);
            printf("%s %d %d\n", (char *)wrong, calls, found.ssi_signo == SIGUSR2);

            // The error that the program itself gives with one
            siginfo_t told = { .si_signo = SIGUSR1, .si_errno = 5, .si_code = SI_QUEUE };
            syscall(SYS_rt_sigqueueinfo, getpid(), SIGUSR1, &told);
            read(reads, &found, sizeof found);
            printf("%d\n", found.ssi_errno);
            return 0;
        }
        """;

    private const string ReadersOutput =
        """
        1000 right
        504
        EINTR 1 1
        5

        """;

    public enum Descriptors { OfTheSystem, OnLinux, OnMacOS, OnWindows }

    [Theory]
    [InlineData(Handlers, HandlersOutput, AddressModel.Isolated)]
    [InlineData(Handlers, HandlersOutput, AddressModel.Host)]
    [InlineData(Waits, WaitsOutput, AddressModel.Isolated)]
    [InlineData(Waits, WaitsOutput, AddressModel.Host)]
    [InlineData(Waits, WaitsOutput, AddressModel.Host, Descriptors.OnLinux)]
    [InlineData(Waits, WaitsOutput, AddressModel.Host, Descriptors.OnMacOS)]
    [InlineData(Waits, WaitsOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Masks, MasksOutput, AddressModel.Isolated)]
    [InlineData(Masks, MasksOutput, AddressModel.Host)]
    [InlineData(Masks, MasksOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Threads, ThreadsOutput, AddressModel.Host)]
    [InlineData(Threads, ThreadsOutput, AddressModel.Host, Descriptors.OnMacOS)]
    [InlineData(Threads, ThreadsOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Ends, EndsOutput, AddressModel.Host)]
    [InlineData(Ends, EndsOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Often, OftenOutput, AddressModel.Host)]
    [InlineData(Often, OftenOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Chosen, ChosenOutput, AddressModel.Host)]
    [InlineData(Chosen, ChosenOutput, AddressModel.Host, Descriptors.OnMacOS)]
    [InlineData(Chosen, ChosenOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Reads, ReadsOutput, AddressModel.Isolated)]
    [InlineData(Reads, ReadsOutput, AddressModel.Host)]
    [InlineData(Reads, ReadsOutput, AddressModel.Host, Descriptors.OnLinux)]
    [InlineData(Reads, ReadsOutput, AddressModel.Host, Descriptors.OnMacOS)]
    [InlineData(Reads, ReadsOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Readers, ReadersOutput, AddressModel.Host)]
    [InlineData(Readers, ReadersOutput, AddressModel.Host, Descriptors.OnMacOS)]
    [InlineData(Readers, ReadersOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Contended, ContendedOutput, AddressModel.Host)]
    [InlineData(Contended, ContendedOutput, AddressModel.Host, Descriptors.OnLinux)]
    [InlineData(Contended, ContendedOutput, AddressModel.Host, Descriptors.OnMacOS)]
    [InlineData(Contended, ContendedOutput, AddressModel.Host, Descriptors.OnWindows)]
    [InlineData(Computes, ComputesOutput, AddressModel.Isolated)]
    [InlineData(Computes, ComputesOutput, AddressModel.Host)]
    [InlineData(Computers, ComputersOutput, AddressModel.Host)]
    public void AProgramHasItsSignalsAsOnLinux(string source, string output, AddressModel model, Descriptors descriptors = Descriptors.OfTheSystem)
    {
        Assert.SkipWhen(descriptors != Descriptors.OfTheSystem && !OperatingSystem.IsLinux(), "The sockets of other systems are imitated by those of Linux.");
        using var program = Build(source, model);
        Use(program, descriptors);
        Check(program, output);
    }

    private static void Use(LinuxProgram program, Descriptors descriptors) => program.Host.SystemDescriptors = descriptors switch
    {
        Descriptors.OnLinux => new EmulatedDescriptors(new LinuxSockets()),
        Descriptors.OnMacOS => new EmulatedDescriptors(new MacOSLikeSockets()),
        Descriptors.OnWindows => new EmulatedDescriptors(new WindowsLikeSockets()),
        _ => program.Host.SystemDescriptors,
    };

    private LinuxProgram Build(string source, AddressModel model)
    {
        var program = LinuxProgram.BuildWithLibc(source, model);
        program.Host.RootDirectory = _directory;
        return program;
    }

    private static void Check(LinuxProgram program, string output, int code = 0)
    {
        int ended = RunInTime(program);
        Assert.Equal(output, program.Output);
        Assert.Equal(code, ended);
        Assert.Equal("", program.Error);
        Assert.Empty(program.Logged);
    }

    /// <summary>Runs a program, which is to end by itself: one that waits for ever fails the test, and does not hang it.</summary>
    private static int RunInTime(LinuxProgram program)
    {
        int code = -1;
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(() => code = program.Run()), 8 << 20) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), $"The program does not end. It said: {program.Output}");
        return error is null ? code : throw error;
    }

    /// <summary>The number by which a program asks for the signals that have come to it as it computes (<c>RILICA_LOOK</c>).</summary>
    private const long Look = long.MinValue + 8;

    /// <summary>
    /// A signal stays where the thread that it is for makes no system call and reads nothing that a handler may have
    /// written. The other threads have looked once then, and do not ask the host again whenever they read such a variable.
    /// </summary>
    [Fact]
    public void ASignalOfAnotherThreadIsLookedForOnce()
    {
        const string Source =
            """
            #include <pthread.h>
            #include <signal.h>
            #include <stdio.h>

            static volatile sig_atomic_t calls, is_there;
            static int is_over; // (no thread looks for signals where it reads this, which C has no handler write to)

            static void handler(int signal) { calls++; }

            static void *compute(void *unused)
            {
                is_there = 1;
                while (!is_over) __asm__ volatile("" : : : "memory");
                return 0;
            }

            int main(void)
            {
                pthread_t worker;
                signal(SIGUSR1, handler);
                pthread_create(&worker, 0, compute, 0);
                while (!is_there) { }
                pthread_kill(worker, SIGUSR1);
                for (int i = 0; i < 1000000; i++) {
                    if (calls) return 1;
                }

                is_over = 1;
                pthread_join(worker, 0);
                printf("%d\n", calls);
            }
            """;
        using var program = LinuxProgram.BuildCounted(Source, AddressModel.Host);
        Check(program, "1\n");
        Assert.InRange(CountedSyscallImports.CallsOf(program.Host, Look), 1, 10);
    }

    /// <summary>
    /// A signal of the program's is for the first thread where that one waits, as on Linux: neither the thread that sends it
    /// nor another one that makes system calls just then takes it. A program that waits for the end to be asked for
    /// (<c>while (!got) pause();</c>) would wait on if its handler ran elsewhere.
    /// </summary>
    [Theory]
    [InlineData(Descriptors.OfTheSystem)]
    [InlineData(Descriptors.OnMacOS)]
    [InlineData(Descriptors.OnWindows)]
    public void ASignalOfTheProgramIsForTheFirstThreadWhereItWaits(Descriptors descriptors)
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <poll.h>
            #include <pthread.h>
            #include <signal.h>
            #include <stdio.h>
            #include <unistd.h>

            enum { Turns = 60 };
            static pthread_t first;
            static _Atomic int there, elsewhere, is_over, turn;

            static void handler(int signal)
            {
                if (pthread_equal(pthread_self(), first)) there++;
                else elsewhere++;
            }

            static void *calls(void *unused)
            {
                while (!is_over) getppid();
                return 0;
            }

            // (nobody can know that the first thread waits by now: it is given some time, which may be too little now and then)
            static void *sends(void *unused)
            {
                for (int i = 1; i <= Turns; i++) {
                    while (turn < i) usleep(100);
                    usleep(3000);
                    kill(getpid(), SIGTERM);
                }
                return 0;
            }

            int main(void)
            {
                pthread_t sender, other;
                int ends[2];
                char byte;
                first = pthread_self();
                signal(SIGTERM, handler);
                raise(SIGTERM); // (what calls a handler is compiled by then, on the sender's side too)
                pipe(ends);
                pthread_create(&other, 0, calls, 0);
                pthread_create(&sender, 0, sends, 0);
                while (turn < Turns) {
                    int before = there + elsewhere;
                    turn++;
                    // It waits in a call of the system's, and for time to pass
                    while (there + elsewhere == before) {
                        if (turn % 2) poll(&(struct pollfd) { ends[0], POLLIN }, 1, 20);
                        else usleep(20000);
                    }
                }

                is_over = 1;
                pthread_join(sender, 0);
                pthread_join(other, 0);
                printf("%d %d\n", there + elsewhere == Turns + 1, there > Turns / 2);
            }
            """;
        Assert.SkipWhen(descriptors != Descriptors.OfTheSystem && !OperatingSystem.IsLinux(), "The sockets of other systems are imitated by those of Linux.");
        using var program = Build(Source, AddressModel.Host);
        Use(program, descriptors);
        Check(program, "1 1\n");
    }

    /// <summary>
    /// It stays with that thread also where another one ends before it is awake: what has come to nobody is given out again then,
    /// and the first thread is not seen to wait any more.
    /// </summary>
    [Fact]
    public void ASignalStaysWithTheThreadThatIsWokenForIt()
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <pthread.h>
            #include <signal.h>
            #include <stdio.h>
            #include <time.h>
            #include <unistd.h>

            enum { Turns = 500, Ending = 4 };
            static pthread_t first;
            static _Atomic int there, elsewhere, turns, end;

            static void handler(int signal)
            {
                if (pthread_equal(pthread_self(), first)) there++;
                else elsewhere++;
            }

            // One that would have the signal, too, since it waits
            static void *sleeps(void *unused)
            {
                for (;;) sleep(1000);
            }

            static void *ends(void *pause)
            {
                while (!end) { }
                for (volatile long i = 0; i < (long)pause * 300; i++) { }
                return 0;
            }

            static void *sends(void *unused)
            {
                // (fewer where many others compute)
                for (time_t late = time(0) + 10; turns < Turns && time(0) < late; turns++) {
                    pthread_t threads[Ending];
                    int before = there + elsewhere;
                    end = 0;
                    for (long k = 0; k < Ending; k++) pthread_create(&threads[k], 0, ends, (void *)(k + turns % 7));
                    usleep(1500);
                    end = 1;
                    kill(getpid(), SIGTERM);
                    while (there + elsewhere == before) usleep(50);
                    for (int k = 0; k < Ending; k++) pthread_join(threads[k], 0);
                }

                // (now and then the first thread does not wait yet when the signal comes)
                printf("%d %d\n", there + elsewhere == turns + 1, elsewhere <= turns / 50);
                fflush(stdout);
                _exit(0);
            }

            int main(void)
            {
                pthread_t sender, sleeper;
                first = pthread_self();
                signal(SIGTERM, handler);
                raise(SIGTERM);
                pthread_create(&sleeper, 0, sleeps, 0);
                pthread_create(&sender, 0, sends, 0);

                // (no wait that ends by itself: on Windows it would do so at the same tick as the sender's, so just as the signal comes)
                for (;;) sleep(1000);
            }
            """;
        using var program = Build(Source, AddressModel.Host);
        Check(program, "1 1\n");
    }

    /// <summary>
    /// One that has looked for signals and goes on to wait is not seen to wait yet. A signal that comes just then is for the
    /// first thread, as far as anybody can tell. That one computes and may not look for long, so the other is to be woken.
    /// </summary>
    [Fact]
    public void ASignalEndsAWaitThatIsAboutToBegin()
    {
        const string Source =
            """
            #include <pthread.h>
            #include <semaphore.h>
            #include <signal.h>
            #include <stdio.h>
            #include <time.h>
            #include <unistd.h>

            enum { Turns = 2000 };
            static _Atomic int turn, handled;
            static sem_t is_over;

            // (neither atomic nor volatile: where such a variable is read, the thread looks for signals)
            int ends;
            unsigned long number = 1;

            static void handler(int signal) { handled++; }

            static void step(void) { for (int i = 0; i < 1000; i++) number = number * 6364136223846793005 + (number >> 7); }
            static void (*volatile computes)(void) = step;

            static void *waits(void *unused)
            {
                for (;;) {
                    turn++;
                    while (sem_wait(&is_over)) { }
                }
            }

            static void *sends(void *unused)
            {
                // (fewer where many others compute)
                int late = 0;
                time_t end = time(0) + 10;
                for (int i = 1; i <= Turns && !late && time(0) < end; i++) {
                    while (turn < i) { }
                    for (volatile int pause = i % 64 * 16; pause > 0; pause--) { }
                    time_t sent = time(0);
                    kill(getpid(), SIGUSR1);
                    while (handled < i && !(late = time(0) > sent + 10)) { }
                    sem_post(&is_over);
                }
                printf(late ? "late\n" : "in time\n");
                __atomic_store_n(&ends, 1, __ATOMIC_SEQ_CST);
                return 0;
            }

            int main(void)
            {
                pthread_t sender, waiter;
                sigset_t signals;
                sem_init(&is_over, 0, 0);
                signal(SIGUSR1, handler);
                raise(SIGUSR1);
                handled = 0;
                pthread_create(&waiter, 0, waits, 0);
                sigemptyset(&signals);
                sigaddset(&signals, SIGUSR1);
                pthread_sigmask(SIG_BLOCK, &signals, 0);
                pthread_create(&sender, 0, sends, 0);
                pthread_sigmask(SIG_UNBLOCK, &signals, 0);
                for (void (*step)(void) = computes; !ends;) step();
                return 0;
            }
            """;
        using var program = Build(Source, AddressModel.Host);
        Check(program, "in time\n");
    }

    /// <summary>
    /// A thread that is about to wait is woken for a signal that another one takes as well. If that one has it first, the
    /// wait goes on for the rest of its time, and the program sees nothing of it.
    /// </summary>
    [Fact]
    public void AWaitThatIsWokenForNothingGoesOn()
    {
        const string Source =
            """
            #include <errno.h>
            #include <poll.h>
            #include <pthread.h>
            #include <semaphore.h>
            #include <signal.h>
            #include <stdio.h>
            #include <sys/epoll.h>
            #include <time.h>
            #include <unistd.h>

            enum { Kinds = 4, Turns = 60, Time = 5 };
            static _Atomic int turn, handled, is_over;
            static _Thread_local int handled_here;
            static int wrong[Kinds], early[Kinds];

            static void handler(int signal) { handled_here++, handled++; }

            static long now(int clock)
            {
                struct timespec time;
                clock_gettime(clock, &time);
                return time.tv_sec * 1000000000 + time.tv_nsec;
            }

            static int wait_for(int kind, int epoll, sem_t *never)
            {
                struct epoll_event event;
                struct timespec time = { 0, Time * 1000000 };
                long end = now(CLOCK_REALTIME) + time.tv_nsec;
                struct timespec until = { end / 1000000000, end % 1000000000 };
                switch (kind) {
                    case 0: turn++; return poll(0, 0, Time);
                    case 1: turn++; return epoll_wait(epoll, &event, 1, Time);
                    case 2: turn++; return nanosleep(&time, 0);
                    default: turn++; return sem_timedwait(never, &until) != -1 || errno != ETIMEDOUT;
                }
            }

            static void *waits(void *unused)
            {
                int epoll = epoll_create1(0);
                sem_t never;
                sem_init(&never, 0, 0);
                for (int i = 0; i < Kinds * Turns; i++) {
                    int before = handled_here, kind = i / Turns;
                    long from = now(CLOCK_MONOTONIC);
                    int result = wait_for(kind, epoll, &never);
                    long took = now(CLOCK_MONOTONIC) - from;
                    if (handled_here == before) wrong[kind] += result != 0, early[kind] += took < 2 * 1000000;
                }
                is_over = 1;
                return 0;
            }

            static void *sends(void *unused)
            {
                for (int i = 1; i <= Kinds * Turns; i++) {
                    while (turn < i) { }
                    for (volatile int pause = i % 60 * 16; pause > 0; pause--) { }
                    kill(getpid(), SIGUSR1);
                }
                return 0;
            }

            int main(void)
            {
                pthread_t sender, waiter;
                sigset_t signals;
                sigaction(SIGUSR1, &(struct sigaction) { .sa_handler = handler }, 0);
                raise(SIGUSR1);
                pthread_create(&waiter, 0, waits, 0);
                sigemptyset(&signals);
                sigaddset(&signals, SIGUSR1);
                pthread_sigmask(SIG_BLOCK, &signals, 0);
                pthread_create(&sender, 0, sends, 0);
                pthread_sigmask(SIG_UNBLOCK, &signals, 0);

                // (it looks for signals wherever it reads the variable)
                while (!is_over) { }
                pthread_join(waiter, 0);
                pthread_join(sender, 0);
                for (int i = 0; i < Kinds; i++) printf("%d %d\n", wrong[i], early[i]);
            }
            """;
        using var program = Build(Source, AddressModel.Host);
        Check(program, "0 0\n0 0\n0 0\n0 0\n");
    }

    /// <summary>A thread that reads a stream of the caller's cannot be woken: a signal is not left to it, but for whoever looks.</summary>
    [Fact]
    public void ASignalIsNotLeftToAThreadThatNothingWakes()
    {
        const string Source =
            """
            #include <pthread.h>
            #include <signal.h>
            #include <stdio.h>
            #include <time.h>
            #include <unistd.h>

            static _Atomic int is_over, calls;
            static _Atomic long sent, took;

            static long now(void)
            {
                struct timespec time;
                clock_gettime(CLOCK_MONOTONIC, &time);
                return time.tv_sec * 1000 + time.tv_nsec / 1000000;
            }

            static void handler(int signal)
            {
                took = now() - sent;
                calls++;
            }

            static void *computes(void *unused)
            {
                while (!is_over) getppid();
                return 0;
            }

            static void *sends(void *unused)
            {
                sigset_t signals;
                sigemptyset(&signals);
                sigaddset(&signals, SIGTERM);
                pthread_sigmask(SIG_BLOCK, &signals, 0);
                usleep(200000);
                sent = now();
                kill(getpid(), SIGTERM);
                return 0;
            }

            int main(void)
            {
                pthread_t sender, other;
                char byte;
                signal(SIGTERM, handler);
                pthread_create(&other, 0, computes, 0);
                pthread_create(&sender, 0, sends, 0);
                long count = read(0, &byte, 1);
                pthread_join(sender, 0);
                is_over = 1;
                pthread_join(other, 0);
                printf("%ld %d %d\n", count, calls, took < 2000);
            }
            """;
        using var program = Build(Source, AddressModel.Host);
        program.Host.StandardInput = new LateInput();
        Check(program, "0 1 1\n");
    }

    /// <summary>Has nothing, and takes its time to say so.</summary>
    private sealed class LateInput : MemoryStream
    {
        public override int Read(Span<byte> buffer)
        {
            Thread.Sleep(TimeSpan.FromSeconds(4));
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    }

    /// <summary>Every thread that computes when its program ends does so where it looks for signals, and not the first one alone.</summary>
    [Fact]
    public void AllThreadsThatComputeEndWithTheProgram()
    {
        const string Source =
            """
            #include <pthread.h>
            #include <signal.h>

            static volatile sig_atomic_t never;
            static _Atomic int there;

            static void handler(int signal) { }
            static void *compute(void *unused) { for (there++; !never;) { } return 0; }

            // (more threads than processors, so that some do not run when the program ends)
            int main(void)
            {
                pthread_t worker;
                signal(SIGUSR1, handler);
                for (int i = 0; i < 12; i++) pthread_create(&worker, 0, compute, 0);
                while (there < 12) { }
            }
            """;
        using var program = LinuxProgram.BuildCounted(Source, AddressModel.Host);
        Check(program, "");
        Assert.True(
            SpinWait.SpinUntil(() => CountedSyscallImports.CallsOf(program.Host, Look) >= 12, TimeSpan.FromSeconds(10)),
            $"{CountedSyscallImports.CallsOf(program.Host, Look)} of 12 threads have looked.");
    }

    /// <summary>
    /// A timer that goes off once as a call begins to wait for it: the call must not find that nothing has come, and then
    /// that nothing will. The program tries to wait at the very moment, which it learns from whether it came too late.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void ASignalThatComesAsAWaitBeginsIsNotMissed(AddressModel model)
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <signal.h>
            #include <stdio.h>
            #include <sys/signalfd.h>
            #include <sys/time.h>
            #include <time.h>
            #include <unistd.h>

            static volatile int handled;
            static void handler(int signal) { handled++; }

            static long now(void)
            {
                struct timespec time;
                clock_gettime(CLOCK_MONOTONIC, &time);
                return time.tv_sec * 1000000000L + time.tv_nsec;
            }

            int main(void)
            {
                sigset_t alarm, none, pending;
                sigemptyset(&none);
                sigemptyset(&alarm);
                sigaddset(&alarm, SIGALRM);
                signal(SIGALRM, handler);
                sigprocmask(SIG_BLOCK, &alarm, 0);
                int descriptor = signalfd(-1, &alarm, 0), missed[3] = { 0, 0, 0 };
                long wait = 1000000, end = now() + 1000000000;
                for (int i = 0; now() < end; i++) {
                    struct signalfd_siginfo read_;
                    siginfo_t accepted;
                    long start = now();
                    setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 0 }, { 0, 100 } }, 0);
                    while (now() - start < wait) { }
                    sigpending(&pending);
                    wait += sigismember(&pending, SIGALRM) ? -2000 : 2000;
                    int before = handled;
                    switch (i % 3) {
                        case 0: missed[0] += read(descriptor, &read_, sizeof read_) != sizeof read_; break;
                        case 1: missed[1] += sigwaitinfo(&alarm, &accepted) != SIGALRM; break;
                        case 2: sigsuspend(&none); missed[2] += handled == before; break;
                    }
                    // (one that was missed comes all the same)
                    sigtimedwait(&alarm, &accepted, &(struct timespec) { 0, 0 });
                }
                printf("%d %d %d\n", missed[0], missed[1], missed[2]);
                return 0;
            }
            """;
        using var program = Build(Source, model);
        Check(program, "0 0 0\n");
    }

    /// <summary>
    /// A signal ends what waits, and nothing else: a call that has all that it needs is done though one has come just
    /// before, and no program expects otherwise. (Only <c>sendfile</c> looks for signals first on Linux too.)
    /// </summary>
    [Theory]
    [InlineData(Descriptors.OfTheSystem)]
    [InlineData(Descriptors.OnLinux)]
    [InlineData(Descriptors.OnMacOS)]
    [InlineData(Descriptors.OnWindows)]
    public void ASignalDoesNotEndACallThatNeedNotWait(Descriptors descriptors)
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <fcntl.h>
            #include <poll.h>
            #include <pthread.h>
            #include <semaphore.h>
            #include <signal.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/epoll.h>
            #include <sys/eventfd.h>
            #include <sys/file.h>
            #include <sys/select.h>
            #include <sys/socket.h>
            #include <sys/uio.h>
            #include <sys/un.h>
            #include <time.h>
            #include <unistd.h>

            static volatile int handled, done;
            static pthread_t first;
            static char ended[512];

            static void handler(int signal) { handled++; }

            // Sends the next signal once the last one has been taken: those that come before that are one with it
            static void *sends(void *argument)
            {
                while (!done) {
                    int seen = handled;
                    pthread_kill(first, SIGUSR1);
                    for (int i = 0; handled == seen && !done && i < 1000; i++) { }
                }
                return 0;
            }

            static long now(void)
            {
                struct timespec time;
                clock_gettime(CLOCK_MONOTONIC, &time);
                return time.tv_sec * 1000 + time.tv_nsec / 1000000;
            }

            static void note(const char *name)
            {
                if (errno != EINTR) { perror(name); _exit(1); }
                if (!strstr(ended, name)) strcat(ended, name);
            }

            // (a call that was ended is made again, so that the next one finds what it needs)
            #define DO(name, call) while ((call) == -1) note(name " ")

            int main(void)
            {
                int ends[2], pair[2], counter = eventfd(0, 0), epoll = epoll_create1(0), listener = socket(AF_UNIX, SOCK_STREAM, 0);
                int file = open("file", O_RDWR | O_CREAT, 0600), named = open("pipe", O_RDWR);
                char room[8] = "1234567";
                struct sockaddr_un address = { AF_UNIX, "listener" };
                struct iovec part = { room, 8 };
                struct msghdr message = { .msg_iov = &part, .msg_iovlen = 1 };
                struct mmsghdr messages = { message };
                struct epoll_event event = { EPOLLOUT };
                struct flock lock = { .l_type = F_WRLCK }, unlock = { .l_type = F_UNLCK };
                sem_t semaphore;
                pipe(ends);
                socketpair(AF_UNIX, SOCK_STREAM, 0, pair);
                bind(listener, (struct sockaddr *)&address, sizeof address);
                listen(listener, 8);
                epoll_ctl(epoll, EPOLL_CTL_ADD, ends[1], &event);
                sem_init(&semaphore, 0, 0);

                first = pthread_self();
                sigaction(SIGUSR1, &(struct sigaction) { .sa_handler = handler }, 0);
                pthread_t sender;
                pthread_create(&sender, 0, sends, 0);

                // (where many others compute, a second is not enough for the signals)
                for (long end = now() + 1000; now() < end || handled <= 10;) {
                    fd_set set;
                    FD_ZERO(&set);
                    FD_SET(ends[1], &set);
                    struct pollfd entry = { ends[1], POLLOUT };
                    long long number = 1;
                    DO("write", write(ends[1], room, 8));
                    DO("read", read(ends[0], room, 8));
                    if (named != -1) {
                        DO("writev", writev(named, &part, 1));
                        DO("readv", readv(named, &part, 1));
                    }
                    DO("send", send(pair[0], room, 8, 0));
                    DO("recv", recv(pair[1], room, 8, 0));
                    DO("sendmsg", sendmsg(pair[0], &message, 0));
                    DO("recvmsg", recvmsg(pair[1], &message, 0));
                    DO("send", send(pair[0], room, 8, 0));
                    DO("recvmmsg", recvmmsg(pair[1], &messages, 1, 0, 0));
                    DO("eventfd_write", write(counter, &number, 8));
                    DO("eventfd_read", read(counter, &number, 8));
                    DO("flock", flock(file, LOCK_EX));
                    DO("flock", flock(file, LOCK_UN));
                    DO("fcntl", fcntl(file, F_SETLKW, &lock));
                    DO("fcntl", fcntl(file, F_SETLKW, &unlock));
                    DO("poll", poll(&entry, 1, -1));
                    DO("epoll_wait", epoll_wait(epoll, &event, 1, -1));
                    DO("select", select(ends[1] + 1, 0, &set, 0, 0));
                    sem_post(&semaphore);
                    DO("sem_wait", sem_wait(&semaphore));
                    int client = socket(AF_UNIX, SOCK_STREAM, 0), served;
                    DO("connect", connect(client, (struct sockaddr *)&address, sizeof address));
                    DO("accept", served = accept(listener, 0, 0));
                    close(client);
                    close(served);
                }

                done = 1;
                pthread_join(sender, 0);
                printf("ended: %s\n%d\n", ended, handled > 10);
                return 0;
            }
            """;
        Assert.SkipWhen(descriptors != Descriptors.OfTheSystem && !OperatingSystem.IsLinux(), "The sockets of other systems are imitated by those of Linux.");
        if (!OperatingSystem.IsWindows())
        {
            using var make = Process.Start("mkfifo", [Path.Combine(_directory, "pipe")]);
            make.WaitForExit();
        }

        using var program = Build(Source, AddressModel.Host);
        Use(program, descriptors);
        Check(program, "ended: \n1\n");
    }

    /// <summary>What the program does nothing about ends it, wherever it is by then, and what it blocks does so once it does no longer.</summary>
    [Theory]
    [InlineData("alarm_in(20); for (;;) pause();", 128 + 14)]
    [InlineData("alarm_in(20); for (;;) read(ends[0], &byte, 1);", 128 + 14)]
    [InlineData("alarm_in(20); for (;;) sleep(1000);", 128 + 14)]
    [InlineData("alarm_in(20); for (;;) getppid();", 128 + 14)]
    [InlineData("raise(SIGTERM);", 128 + 15)]
    [InlineData("raise(SIGCHLD); raise(SIGURG); raise(SIGWINCH); return 3;", 3)]
    [InlineData("sigprocmask(SIG_BLOCK, &all, 0); raise(SIGTERM); raise(SIGHUP); sigprocmask(SIG_UNBLOCK, &all, 0);", 128 + 1)]
    [InlineData("sigprocmask(SIG_BLOCK, &all, 0); raise(SIGTERM); signal(SIGTERM, SIG_IGN); sigprocmask(SIG_UNBLOCK, &all, 0); return 4;", 4)]
    [InlineData("sigprocmask(SIG_BLOCK, &all, 0); raise(SIGKILL);", 128 + 9)]
    [InlineData("signal(SIGABRT, handler); abort();", 128 + 6)]
    public void WhatIsNotHandledEndsTheProgram(string body, int code)
    {
        foreach (var model in (AddressModel[])[AddressModel.Isolated, AddressModel.Host])
        {
            using var program = Build(
                $$"""
                #define _GNU_SOURCE
                #include <signal.h>
                #include <stdlib.h>
                #include <sys/time.h>
                #include <unistd.h>
                static char byte;
                static void handler(int signal) { }
                static void alarm_in(int milliseconds) { setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 0 }, { 0, milliseconds * 1000 } }, 0); }
                int main(void)
                {
                    int ends[2];
                    sigset_t all;
                    pipe(ends);
                    sigfillset(&all);
                    {{body}}
                    return 1;
                }
                """, model);
            Check(program, "", code);
        }
    }

    // What the kernel has for struct sigaction
    private const string OwnCalls =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <signal.h>
        #include <stdio.h>
        #include <sys/syscall.h>
        #include <sys/time.h>
        #include <unistd.h>

        struct action { void *handler; unsigned long flags; void *restorer; unsigned long mask; };
        static volatile sig_atomic_t calls, is_own;

        static long set(int signal, void *handler, unsigned long flags, struct action *before)
        {
            struct action action = { handler, flags };
            return syscall(SYS_rt_sigaction, signal, &action, before, 8);
        }

        """;

    /// <summary>
    /// A program that sets a handler by the system call itself has it called as one that is set by <c>sigaction</c>, where
    /// it has that function too: what calls handlers is part of it.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AHandlerThatIsSetByTheSystemCallItselfIsCalled(AddressModel model)
    {
        const string Source = OwnCalls +
            """
            static void handler(int signal, siginfo_t *info, void *context) { calls = signal; is_own = info->si_pid == getpid(); }
            static void another(int signal) { calls = -signal; }
            static void soon(void) { calls = 0; setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 5000 }, { 0, 5000 } }, 0); }

            int main(void)
            {
                struct action before = { 0 };
                struct sigaction found;
                long result = set(SIGUSR1, handler, SA_SIGINFO, &before);
                kill(getpid(), SIGUSR1);
                printf("%ld %d %d %d\n", result, before.handler == 0, calls == SIGUSR1, is_own);

                // The library and the program tell each other
                signal(SIGUSR2, another);
                sigaction(SIGUSR1, 0, &found);
                result = syscall(SYS_rt_sigaction, SIGUSR2, 0, &before, 8);
                printf("%ld %d %d\n", result, found.sa_sigaction == handler && found.sa_flags & SA_SIGINFO, before.handler == another);

                // It ends a wait, and is called while the program computes
                set(SIGALRM, handler, SA_SIGINFO, 0);
                soon();
                result = pause();
                printf("%ld %d %d\n", result, errno == EINTR, calls == SIGALRM);
                soon();
                while (!calls) { }
                printf("%d\n", calls == SIGALRM);
                set(SIGALRM, SIG_IGN, 0, 0);

                // One comes as another one is set: what was before is told as it was
                sigset_t mask;
                sigemptyset(&mask);
                sigaddset(&mask, SIGUSR1);
                sigprocmask(SIG_BLOCK, &mask, 0);
                kill(getpid(), SIGUSR1);
                result = set(SIGUSR1, another, 0, &before);
                sigprocmask(SIG_UNBLOCK, &mask, 0);
                printf("%ld %d %d\n", result, before.handler == handler, calls == -SIGUSR1);

                // What is wrong is an error
                result = syscall(SYS_rt_sigaction, SIGKILL, &before, 0, 8);
                printf("%ld %d", result, errno == EINVAL);
                result = syscall(SYS_rt_sigaction, SIGUSR1, &before, 0, 4);
                printf(" %ld %d\n", result, errno == EINVAL);
            }
            """;
        using var program = Build(Source, model);
        Check(program, "0 1 1 1\n0 1 1\n-1 1 1\n1\n0 1 1\n-1 1 -1 1\n");
    }

    /// <summary>
    /// Of threads that set what is done about the same signal at once, each is told what it has replaced: each setting is told
    /// once, but for the last one, which is there in the end.
    /// </summary>
    [Fact]
    public void ThreadsThatSetAnActionAtOnceAreToldWhatEachReplaces()
    {
        const string Source =
            """
            #include <pthread.h>
            #include <signal.h>
            #include <stdio.h>
            #include <string.h>

            enum { Threads = 4, Turns = 20000 };
            static _Atomic unsigned long together;
            static _Atomic int there, mixed;

            // A setting that has its number in two places. The numbers of all that were set and of all that were told are the
            // same ones: together they are 0
            static struct sigaction with(unsigned long number)
            {
                struct sigaction action = { .sa_handler = (void (*)(int))(number << 4) };
                memcpy(&action.sa_mask, &(unsigned long) { number << 32 }, 8);
                return action;
            }

            static unsigned long number_of(const struct sigaction *action)
            {
                unsigned long mask;
                memcpy(&mask, &action->sa_mask, 8);
                if (mask >> 32 != (unsigned long)action->sa_handler >> 4) mixed++;
                return mask >> 32;
            }

            static void *sets(void *first)
            {
                unsigned long all = 0;
                there++;
                while (there < Threads) { }
                for (unsigned long number = (unsigned long)first; number < (unsigned long)first + Turns; number++) {
                    struct sigaction action = with(number), before;
                    sigaction(SIGUSR1, &action, &before);
                    all ^= number ^ number_of(&before);
                }
                together ^= all;
                return 0;
            }

            int main(void)
            {
                pthread_t threads[Threads];
                struct sigaction last;
                for (long i = 0; i < Threads; i++) pthread_create(&threads[i], 0, sets, (void *)((i + 1) << 20));
                for (int i = 0; i < Threads; i++) pthread_join(threads[i], 0);
                sigaction(SIGUSR1, 0, &last);
                printf("%lu %d\n", together ^ number_of(&last), mixed);
            }
            """;
        using var program = Build(Source, AddressModel.Host);
        Check(program, "0 0\n");
    }

    /// <summary>Without <c>sigaction</c> there is nobody who would call it, and the program is told so when it sets it.</summary>
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AHandlerThatNothingWouldCallIsNotSet(AddressModel model)
    {
        const string Source = OwnCalls +
            """
            static void handler(int signal) { calls++; }

            int main(void)
            {
                struct action before = { 0 };
                long result = set(SIGUSR1, handler, 0, &before);
                printf("%ld %d %d\n", result, errno == ENOSYS, before.handler == 0);

                // The rest of it works
                result = set(SIGUSR1, SIG_IGN, 0, &before);
                printf("%ld %d %d\n", result, before.handler == SIG_DFL, kill(getpid(), SIGUSR1));
                result = set(SIGUSR1, SIG_DFL, 0, &before);
                printf("%ld %d %d\n", result, before.handler == SIG_IGN, calls);
                fflush(stdout);
                kill(getpid(), SIGUSR1);
            }
            """;
        using var program = Build(Source, model);
        Assert.Equal(128 + 10, RunInTime(program));
        Assert.Equal("-1 1 1\n0 1 0\n0 1 0\n", program.Output);
        Assert.Contains("sigaction", Assert.Single(program.Logged));
    }

    /// <summary>
    /// What wakes a thread from a call of the system's comes in no other call: one that has left the wait by itself just
    /// then finds that its next calls are what they are (each of them would end with <c>EINTR</c>).
    /// </summary>
    [Fact]
    public unsafe void NothingIsInterruptedOnceTheWaitIsOver()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The structure is that of Linux.");
        var sleep = (delegate* unmanaged<long*, long*, int>)NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "nanosleep");
        var wait = new EndingWait();
        bool isOver = false;
        var other = new Thread(() =>
        {
            for (var random = new Random(1); !Volatile.Read(ref isOver); Thread.SpinWait(random.Next(20_000)))
            {
                wait.Waits.Request();
            }
        }) { IsBackground = true };
        other.Start();

        int ended = 0, interrupted = 0;
        long* time = stackalloc long[2];
        for (var watch = Stopwatch.StartNew(); watch.ElapsedMilliseconds < 1000;)
        {
            using (wait.Enter())
            {
                (time[0], time[1]) = (0, 30_000);
                if (SystemWait.GoesOn && sleep(time, null) != 0 && !SystemWait.GoesOn)
                {
                    ended++;
                }
            }

            (time[0], time[1]) = (0, 1_000);
            interrupted += sleep(time, null) == 0 ? 0 : 1;
        }

        Volatile.Write(ref isOver, true);
        other.Join();
        Assert.Equal(0, interrupted);
        Assert.InRange(ended, 1, int.MaxValue);
    }

    private sealed class EndingWait : SystemWait
    {
        public override bool EndsWait() => true;
    }

    /// <summary>
    /// A wait for a connection that is interrupted for nothing goes on until there is one: at once when the other side takes
    /// it, or not at all where the time is over that the socket waits. The queue of the other side is full, and has no
    /// room for another attempt.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public unsafe void AConnectionIsWaitedForAgainAfterAnInterruption(bool isOfThisMachine, bool hasTime)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The calls are those of Linux.");
        const int SocketLevel = 1, SendTime = 21;
        EndPoint at = isOfThisMachine ? new UnixDomainSocketEndPoint(Path.Combine(_directory, "queue")) : new IPEndPoint(IPAddress.Loopback, 0);
        Socket Make() => new(at.AddressFamily, SocketType.Stream, ProtocolType.Unspecified);
        using var listener = Make();
        listener.Bind(at);
        listener.Listen(0);
        at = listener.LocalEndPoint!;
        Socket[] others = [Make(), Make(), Make()];
        foreach (var other in isOfThisMachine ? others.AsSpan(0, 1) : others)
        {
            other.Blocking = false;
            try
            {
                other.Connect(at);
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress)
            {
            }
        }

        Assert.InRange(HostKernel.OpenSocket(isOfThisMachine ? 1 : 2, type: 1, 0, out var waiting), 0, long.MaxValue);
        using var closes = waiting;
        if (hasTime)
        {
            long* time = stackalloc long[] { 0, 500_000 };
            Assert.Equal(0, HostKernel.SetOption(waiting, SocketLevel, SendTime, time, 16));
        }

        var wait = new LastingWait();
        bool isInCall = false;
        long result = 0;
        byte[] address = at.Serialize().Buffer[..at.Serialize().Size].ToArray();
        var thread = new Thread(() =>
        {
            using (wait.Enter())
            {
                Volatile.Write(ref isInCall, true);
                result = HostKernel.Connect(waiting, address);
            }
        }) { IsBackground = true };
        thread.Start();

        // (IsWaiting comes too early: a thread that enters its first call cannot be woken before it is known which one it is.
        // The host looks for requests after that. Here nothing does, so that each of them interrupts the call)
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref isInCall), 10_000));
        for (int i = 1; i <= 3; i++)
        {
            wait.Waits.Request();
            Assert.True(SpinWait.SpinUntil(() => wait.Interruptions == i || !thread.IsAlive, 10_000));
        }

        if (!hasTime)
        {
            Assert.False(thread.Join(50));
            listener.Accept().Dispose();
        }

        Assert.True(thread.Join(20_000));
        Assert.Equal(hasTime ? -(long)(isOfThisMachine ? LinuxErrno.Again : LinuxErrno.InProgress) : 0, result);
        Assert.Equal(!hasTime, HostKernel.GetName(waiting, ofPeer: true, new byte[128], out _) == 0);
        Assert.Equal(3, wait.Interruptions);
        Array.ForEach(others, static other => other.Dispose());
    }

    private sealed class LastingWait : SystemWait
    {
        private int _interruptions;

        public int Interruptions => Volatile.Read(ref _interruptions);

        public override bool EndsWait()
        {
            Interlocked.Increment(ref _interruptions);
            return false;
        }
    }

    /// <summary>
    /// A signal that a thread blocks does nothing to its waits, whose time is over when it is, however often one comes: the
    /// system counts the time of a socket from the beginning in each call.
    /// </summary>
    [Fact]
    public void WhatAThreadBlocksDoesNotLengthenItsWaits()
    {
        const string Source =
            """
            #include <errno.h>
            #include <pthread.h>
            #include <signal.h>
            #include <stdio.h>
            #include <sys/socket.h>
            #include <sys/time.h>
            #include <time.h>
            #include <unistd.h>

            static _Atomic int is_over;
            static pthread_t waits;

            static void handler(int signal) { }

            static void *sends(void *unused)
            {
                // (it ends at last where the wait does not before)
                for (int i = 0; i < 300 && !is_over; i++) {
                    pthread_kill(waits, SIGRTMIN);
                    usleep(20000);
                }
                return 0;
            }

            int main(void)
            {
                pthread_t sender;
                sigset_t signals;
                int pair[2];
                char byte;
                waits = pthread_self();
                sigaction(SIGRTMIN, &(struct sigaction) { .sa_handler = handler }, 0);
                sigemptyset(&signals);
                sigaddset(&signals, SIGRTMIN);
                pthread_sigmask(SIG_BLOCK, &signals, 0);
                socketpair(AF_UNIX, SOCK_STREAM, 0, pair);
                setsockopt(pair[0], SOL_SOCKET, SO_RCVTIMEO, &(struct timeval) { 0, 200000 }, sizeof(struct timeval));
                pthread_create(&sender, 0, sends, 0);
                time_t begun = time(0);
                int result = recv(pair[0], &byte, 1, 0), error = errno;
                printf("%d %d %s\n", result, error == EAGAIN, time(0) - begun < 4 ? "in time" : "late");
                is_over = 1;
                pthread_join(sender, 0);
            }
            """;
        using var program = Build(Source, AddressModel.Host);
        Check(program, "-1 1 in time\n");
    }

    /// <summary>An instruction that fails (<c>__rilica_fault</c>) has its handler called there and then, which jumps away.</summary>
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AFaultHasItsHandlerCalled(AddressModel model)
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <setjmp.h>
            #include <signal.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <unistd.h>
            void __rilica_fault(int signal, int code);
            static sigjmp_buf back;
            static void handler(int signal, siginfo_t *information, void *context)
            {
                printf("%d %d %d\n", signal, information->si_signo, information->si_code);
                siglongjmp(back, signal);
            }
            static int is_blocked(void)
            {
                sigset_t set;
                sigprocmask(SIG_BLOCK, 0, &set);
                return sigismember(&set, SIGILL);
            }
            static void comes_back(int signal) { write(1, "back\n", 5); }
            int main(int argc, char **argv)
            {
                struct sigaction action = { .sa_sigaction = handler, .sa_flags = SA_SIGINFO };
                sigaction(SIGILL, &action, 0);
                for (volatile int i = 0; i < 2; i++) {
                    if (!sigsetjmp(back, 1)) __rilica_fault(SIGILL, ILL_ILLOPC);
                    printf("%d\n", is_blocked());
                }
                signal(SIGILL, comes_back);
                fflush(stdout);
                __rilica_fault(SIGILL, ILL_ILLOPC);
                signal(SIGILL, SIG_DFL);
                __rilica_fault(SIGILL, ILL_ILLOPC);
                puts("nobody");
            }
            """;
        using var program = Build(Source, model);
        RunInTime(program);
        Assert.Equal("4 4 1\n0\n4 4 1\n0\nback\nnobody\n", program.Output);
    }
}
