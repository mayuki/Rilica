#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdio.h>
#include <sys/eventfd.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(x) do { if (!(x)) { perror(#x); _exit(__LINE__); } } while (0)

int main(void) {
    int fd = eventfd(2, EFD_CLOEXEC | EFD_NONBLOCK | EFD_SEMAPHORE);
    int alias = dup(fd);
    CHECK(fd >= 0 && alias >= 0);
    eventfd_t value;
    int pid = fork();
    CHECK(pid >= 0);
    if (!pid) {
        CHECK(fcntl(fd, F_GETFD) == FD_CLOEXEC && fcntl(alias, F_GETFD) == 0);
        CHECK(close(fd) == 0);
        CHECK(eventfd_read(alias, &value) == 0 && value == 1);
        CHECK(eventfd_write(alias, 2) == 0);
        _exit(0);
    }
    int status;
    CHECK(close(alias) == 0);
    CHECK(waitpid(pid, &status, 0) == pid && status == 0);
    struct pollfd item = { .fd = fd, .events = POLLIN };
    CHECK(poll(&item, 1, 0) == 1 && item.revents == POLLIN);
    for (int i = 0; i < 3; ++i)
        CHECK(eventfd_read(fd, &value) == 0 && value == 1);
    CHECK(eventfd_read(fd, &value) == -1 && errno == EAGAIN);
    CHECK(poll(&item, 1, 0) == 0);
    puts("eventfd semaphore and readiness shared across fork");
    return 0;
}
