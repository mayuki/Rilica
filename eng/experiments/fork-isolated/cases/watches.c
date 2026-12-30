#include <errno.h>
#include <stdio.h>
#include <sys/epoll.h>
#include <sys/eventfd.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(x) do { if (!(x)) { perror(#x); _exit(__LINE__); } } while (0)

int main(void) {
    int ep = epoll_create1(EPOLL_CLOEXEC);
    int fd = eventfd(0, EFD_NONBLOCK);
    struct epoll_event event = {.events = EPOLLIN | EPOLLONESHOT, .data.u64 = 17};
    CHECK(ep >= 0 && fd >= 0 && epoll_ctl(ep, EPOLL_CTL_ADD, fd, &event) == 0);
    int pid = fork();
    CHECK(pid >= 0);
    if (!pid) {
        CHECK(eventfd_write(fd, 1) == 0);
        CHECK(epoll_wait(ep, &event, 1, 1000) == 1 && event.data.u64 == 17);
        CHECK(epoll_wait(ep, &event, 1, 0) == 0);
        event.events = EPOLLIN;
        event.data.u64 = 42;
        CHECK(epoll_ctl(ep, EPOLL_CTL_MOD, fd, &event) == 0);
        CHECK(close(ep) == 0 && close(fd) == 0);
        _exit(0);
    }
    int status;
    CHECK(waitpid(pid, &status, 0) == pid && status == 0);
    CHECK(epoll_wait(ep, &event, 1, 1000) == 1 && event.data.u64 == 42);
    pid = fork();
    CHECK(pid >= 0);
    if (!pid) _exit(epoll_ctl(ep, EPOLL_CTL_DEL, fd, NULL) != 0);
    CHECK(waitpid(pid, &status, 0) == pid && status == 0);
    CHECK(epoll_wait(ep, &event, 1, 0) == 0);
    puts("inherited epoll: oneshot, rearm, data and delete shared");
    return 0;
}
