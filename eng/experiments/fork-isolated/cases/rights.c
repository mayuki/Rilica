#define _GNU_SOURCE
#include <fcntl.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(x) do { if (!(x)) { dprintf(2, "rights check failed at %d\n", __LINE__); _exit(__LINE__); } } while (0)

int main(void) {
    int channel[2], enabled = 1;
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_NONBLOCK, 0, channel) == 0);
    sigset_t mask;
    sigemptyset(&mask);
    sigaddset(&mask, SIGIO);
    CHECK(sigprocmask(SIG_BLOCK, &mask, NULL) == 0);
    CHECK(fcntl(channel[0], F_SETOWN, getpid()) == 0);
    CHECK(ioctl(channel[0], FIOASYNC, &enabled) == 0);

    char marker = 'X';
    struct iovec vector = { &marker, 1 };
    union { struct cmsghdr align; char bytes[CMSG_SPACE(sizeof(int))]; } control = {0};
    struct msghdr msg = { .msg_iov = &vector, .msg_iovlen = 1,
                          .msg_control = control.bytes, .msg_controllen = sizeof(control.bytes) };
    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
        close(channel[0]);
        // This pair did not exist at fork. The receiver needs the actual right.
        int reply[2];
        CHECK(socketpair(AF_UNIX, SOCK_STREAM, 0, reply) == 0);
        struct cmsghdr *header = CMSG_FIRSTHDR(&msg);
        header->cmsg_level = SOL_SOCKET;
        header->cmsg_type = SCM_RIGHTS;
        header->cmsg_len = CMSG_LEN(sizeof(int));
        memcpy(CMSG_DATA(header), &reply[1], sizeof(int));
        CHECK(sendmsg(channel[1], &msg, 0) == 1);
        close(reply[1]);
        CHECK(read(reply[0], &marker, 1) == 1 && marker == 'Y');
        _exit(0);
    }
    close(channel[1]);
    struct timespec limit = { 5, 0 };
    CHECK(sigtimedwait(&mask, NULL, &limit) == SIGIO);
    marker = 0;
    CHECK(recvmsg(channel[0], &msg, 0) == 1 && marker == 'X' && !msg.msg_flags);
    struct cmsghdr *header = CMSG_FIRSTHDR(&msg);
    CHECK(header && header->cmsg_level == SOL_SOCKET && header->cmsg_type == SCM_RIGHTS);
    int received, status;
    memcpy(&received, CMSG_DATA(header), sizeof(int));
    CHECK(write(received, "Y", 1) == 1);
    close(received);
    CHECK(waitpid(child, &status, 0) == child && status == 0);
    puts("SIGIO and transferred socket round trip");
    return 0;
}
