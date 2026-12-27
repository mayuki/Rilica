using System.Diagnostics;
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
                sem_post(&semaphore);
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

        #define SHOW(name, call) do { timer(20, 0); errno = 0; long begun = now(); long result = call; int seen = count; const char *text = end(result); printf("%s %s %d %s\n", name, text, seen, now() - begun < 1500 ? "soon" : "late"); } while (0)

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
            writes = 1;
            timer(20, 20); writeAt = 3;
            long result = read(ends[0], &byte, 1);
            int seen = count;
            printf("read %s %d\n", end(result), flags ? seen >= 3 : seen >= 1);
            if (!flags) { write(ends[1], "x", 1); read(ends[0], &byte, 1); }
            timer(20, 20); writeAt = 3;
            result = recv(ends[0], &byte, 1, 0);
            seen = count;
            printf("recv %s %d\n", end(result), flags ? seen >= 3 : seen >= 1);
            if (!flags) { write(ends[1], "x", 1); read(ends[0], &byte, 1); }
            struct mmsghdr message = { { .msg_iov = &(struct iovec) { &byte, 1 }, .msg_iovlen = 1 } };
            timer(20, 20); writeAt = 3;
            result = recvmmsg(ends[0], &message, 1, 0, 0);
            seen = count;
            printf("recvmmsg %s %d\n", end(result), flags ? seen >= 3 : seen >= 1);
            if (!flags) { write(ends[1], "x", 1); read(ends[0], &byte, 1); }
            writes = 0;

            // (musl's sem_wait ends by a handler without the flag; one that posts it is as good)
            timer(20, 20); writeAt = 3;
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
        sem_wait 0 0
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
            after(20);
            // (musl itself makes the call again)
            tell("sigtimedwait", syscall(SYS_rt_sigtimedwait, &other, &info, &long_, 8L));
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
            after(20); tell("flock", flock(two, LOCK_EX));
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
            moment();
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

    /// <summary>The descriptors of Linux, and the host's own as they are over the sockets of the other systems.</summary>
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
    public void AProgramHasItsSignalsAsOnLinux(string source, string output, AddressModel model, Descriptors descriptors = Descriptors.OfTheSystem)
    {
        Assert.SkipWhen(descriptors != Descriptors.OfTheSystem && !OperatingSystem.IsLinux(), "The sockets of other systems are imitated by those of Linux.");
        using var program = Build(source, model);
        program.Host.SystemDescriptors = descriptors switch
        {
            Descriptors.OnLinux => new EmulatedDescriptors(new LinuxSockets()),
            Descriptors.OnMacOS => new EmulatedDescriptors(new MacOSLikeSockets()),
            Descriptors.OnWindows => new EmulatedDescriptors(new WindowsLikeSockets()),
            _ => program.Host.SystemDescriptors,
        };

        Check(program, output);
    }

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
            _Noreturn void __rilica_fault(int signal, int code);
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
            }
            """;
        using var program = Build(Source, model);
        Assert.ThrowsAny<Exception>(() => RunInTime(program));
        Assert.Equal("4 4 1\n0\n4 4 1\n0\nback\n", program.Output);
    }
}
