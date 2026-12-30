#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdio.h>
#include <sys/signalfd.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(x) do { if (!(x)) { perror(#x); _exit(__LINE__); } } while (0)
int main(void) {
    sigset_t mask;
    sigemptyset(&mask);
    sigaddset(&mask, SIGUSR1);
    sigaddset(&mask, SIGUSR2);
    CHECK(sigprocmask(SIG_BLOCK, &mask, NULL) == 0);
    sigdelset(&mask, SIGUSR2);
    int fd = signalfd(-1, &mask, SFD_NONBLOCK|SFD_CLOEXEC);
    int other = dup(fd), status;
    CHECK(fd >= 0 && other >= 0);
    CHECK(kill(getpid(), SIGUSR1) == 0);
    struct pollfd item = { .fd = fd, .events = POLLIN };
    CHECK(poll(&item, 1, 0) == 1 && item.revents == POLLIN);
    pid_t pid = fork();
    CHECK(pid >= 0);
    struct signalfd_siginfo record;
    if (!pid) {
        CHECK(fcntl(fd, F_GETFD) == FD_CLOEXEC && fcntl(other, F_GETFD) == 0);
        CHECK(poll(&item, 1, 0) == 0);
        CHECK(read(fd, &record, sizeof record) == -1 && errno == EAGAIN);
        sigemptyset(&mask);
        sigaddset(&mask, SIGUSR2);
        CHECK(signalfd(other, &mask, 0) == other);
        CHECK(close(other) == 0);
        for (int i=0; i<1000; i++) {
            if (read(fd, &record, sizeof record) == sizeof record) {
                CHECK(fcntl(fd, F_SETFL, 0) == 0);
                _exit(record.ssi_signo != SIGUSR2 || record.ssi_pid != getppid());
            }
            usleep(1000);
        }
        _exit(22);
    }
    CHECK(kill(pid, SIGUSR2) == 0);
    CHECK(waitpid(pid, &status, 0) == pid && status == 0);
    int flags = fcntl(other, F_GETFL);
    CHECK(flags >= 0 && !(flags & O_NONBLOCK));
    CHECK(fcntl(other, F_SETFL, O_NONBLOCK) == 0);
    CHECK(fcntl(fd, F_GETFL) & O_NONBLOCK);
    CHECK(read(fd, &record, sizeof record) == -1 && errno == EAGAIN);
    CHECK(poll(&item, 1, 0) == 0);
    CHECK(signalfd(other, &mask, 0) == other);
    CHECK(poll(&item, 1, 0) == 1 && item.revents == POLLIN);
    CHECK(read(fd, &record, sizeof record) == sizeof record && record.ssi_signo == SIGUSR1);
    puts("signalfd mask shared, pending signals private, early kill delivered");
    return 0;
}
