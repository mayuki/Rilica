#define _GNU_SOURCE
#include <poll.h>
#include <pthread.h>
#include <stdint.h>
#include <stdatomic.h>
#include <stdio.h>
#include <sys/epoll.h>
#include <sys/wait.h>
#include <unistd.h>

static int pipes[3][2], ep;
static atomic_int ready;
static char byte = 'a';
static struct epoll_event result;

static void *wait_for_io(void *arg) {
    int n = (int)(intptr_t)arg;
    struct pollfd item = { .fd = pipes[n][0], .events = POLLIN };
    atomic_fetch_add(&ready, 1);
    int ok;
    if (!n) ok = read(item.fd, &byte, 1) == 1 && byte == 'b';
    else if (n == 1) ok = epoll_wait(ep, &result, 1, 5000) == 1 && result.data.u64 == 91;
    else ok = poll(&item, 1, 5000) == 1 && item.revents == POLLIN;
    return (void *)(intptr_t)!ok;
}

int main(void) {
    pthread_t t[3];
    for (int n = 0; n < 3; ++n) if (pipe(pipes[n])) return 1;
    ep = epoll_create1(0);
    struct epoll_event event = { .events = EPOLLIN, .data.u64 = 91 };
    if (ep < 0 || epoll_ctl(ep, EPOLL_CTL_ADD, pipes[1][0], &event)) return 2;
    for (int n = 0; n < 3; ++n)
        if (pthread_create(&t[n], NULL, wait_for_io, (void *)(intptr_t)n)) return 3;
    while (atomic_load(&ready) != 3) usleep(1000);
    usleep(30000);
    int pid = fork(), status;
    if (pid <= 0) {
        for (int n = 0; n < 3; ++n) if (write(pipes[n][1], "b", 1) != 1) _exit(4);
        if (!pid) _exit(byte != 'a' || result.data.u64 != 0);
    }
    for (int n = 0; n < 3; ++n) {
        void *ret;
        if (pthread_join(t[n], &ret) || ret) return 5;
    }
    if (pid < 0 || waitpid(pid, &status, 0) != pid || status) return 6;
    puts("fork while workers block in read, epoll and poll OK");
    return 0;
}
