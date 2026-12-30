#define _GNU_SOURCE
#include <pthread.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

static _Thread_local int local = 11;
static int calls;
static void *run(void *argument) {
    sigset_t mask;
    sigemptyset(&mask);
    sigaddset(&mask, SIGUSR2);
    if (pthread_sigmask(SIG_BLOCK, &mask, NULL) || local != 11) return (void *)1;
    long tid = syscall(SYS_gettid);
    local = 37;
    ++calls;
    pid_t pid = fork();
    if (!pid) {
        if (sigprocmask(SIG_BLOCK, NULL, &mask) || !sigismember(&mask, SIGUSR2)) _exit(7);
        if (tid == getpid() || syscall(SYS_gettid) != getpid() || local != 37 || calls != 1) _exit(8);
        if ((intptr_t)argument != 413) _exit(9);
        local = 55;
        calls = 22;
        _exit(17);
    }
    int status;
    if (pid < 0 || waitpid(pid, &status, 0) != pid || !WIFEXITED(status) || WEXITSTATUS(status) != 17)
        return (void *)2;
    return (void *)(intptr_t)(local != 37 || syscall(SYS_gettid) != tid);
}

int main(void) {
    pthread_t t;
    void *result;
    local = 23;
    if (pthread_create(&t, NULL, run, (void *)413) || pthread_join(t, &result) || result) return 3;
    if (calls != 1 || local != 23) return 4;
    puts("fork from pthread: private stack, TLS, signal mask and child status OK");
    return 0;
}
