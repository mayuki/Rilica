#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(x) do { if (!(x)) { dprintf(2, "exec check failed at %d errno %d\n", __LINE__, errno); _exit(__LINE__); } } while (0)

static int data = 31;
static void handler(int sig) { (void)sig; }

int main(int argc, char **argv) {
    sigset_t mask;
    if (argc == 6) {
        CHECK(!strcmp(argv[0], "new-name") && !strcmp(argv[1], "after"));
        CHECK(getpid() == atoi(argv[2]) && getppid() == atoi(argv[3]));
        int live = atoi(argv[4]), closed = atoi(argv[5]);
        CHECK(fcntl(closed, F_GETFD) == -1 && errno == EBADF);
        CHECK(data == 31 && !getenv("BEFORE") && !strcmp(getenv("AFTER"), "two words"));
        CHECK(access("marker", F_OK) == 0);
        CHECK(sigprocmask(SIG_SETMASK, NULL, &mask) == 0 && sigismember(&mask, SIGTERM));
        struct sigaction action;
        CHECK(sigaction(SIGUSR1, NULL, &action) == 0 && action.sa_handler == SIG_IGN);
        CHECK(sigaction(SIGUSR2, NULL, &action) == 0 && action.sa_handler == SIG_DFL);
        CHECK(write(live, "Y", 1) == 1);
        return 23;
    }
    CHECK(argc == 1 && argv[0][0] == '/');
    int fds[2];
    CHECK(pipe(fds) == 0);
    int cloexec = fcntl(fds[1], F_DUPFD_CLOEXEC, 42);
    CHECK(cloexec >= 42);
    CHECK(mkdir("workdir", 0700) == 0 && chdir("workdir") == 0);
    int fd = open("marker", O_CREAT | O_RDWR, 0600);
    CHECK(fd >= 0 && ftruncate(fd, 4096) == 0);
    volatile char *view = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE, fd, 0);
    CHECK(view != MAP_FAILED);
    close(fd);
    view[0] = 'A';
    data = 99;
    CHECK(setenv("BEFORE", "1", 1) == 0);
    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
        CHECK(view[0] == 'A');
        view[0] = 'B';
        char pid[24], parent[24], live[24], closed[24];
        snprintf(pid, sizeof pid, "%d", getpid());
        snprintf(parent, sizeof parent, "%d", getppid());
        snprintf(live, sizeof live, "%d", fds[1]);
        snprintf(closed, sizeof closed, "%d", cloexec);
        char *args[] = { "new-name", "after", pid, parent, live, closed, NULL };
        char *env[] = { "AFTER=two words", NULL };
        CHECK(signal(SIGUSR1, SIG_IGN) != SIG_ERR && signal(SIGUSR2, handler) != SIG_ERR);
        sigemptyset(&mask);
        sigaddset(&mask, SIGTERM);
        CHECK(sigprocmask(SIG_BLOCK, &mask, NULL) == 0);
        CHECK(execve("/missing-test-image", args, env) == -1 && errno == ENOENT);
        CHECK(data == 99 && fcntl(cloexec, F_GETFD) == FD_CLOEXEC);
        execve(argv[0], args, env);
        _exit(90);
    }
    close(fds[1]);
    close(cloexec);
    int status;
    char byte;
    CHECK(read(fds[0], &byte, 1) == 1 && byte == 'Y');
    CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 23);
    CHECK(data == 99 && view[0] == 'A' && munmap((void *)view, 4096) == 0);
    puts("same PID, new globals, cwd, argv, env, signals, descriptors and private mapping OK");
    return 0;
}
