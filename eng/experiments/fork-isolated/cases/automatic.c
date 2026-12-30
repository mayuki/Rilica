#define _GNU_SOURCE
#include <errno.h>
#include <pthread.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>

static int count;
static volatile sig_atomic_t outcome;
static pid_t (*volatile hidden)(void) = fork;

static __attribute__((noinline)) pid_t launch(void) {
    ++count;
    return fork();
}

static __attribute__((noinline)) int dispatch(int tag, int *before, uint64_t token) {
    int local = *before;
    // An indirect call inside a selected function has no saved call site.
    // It must not borrow the surrounding function's replay entry.
    if (tag == 9) {
        errno = 0;
        return hidden() == -1 && errno == ENOSYS ? 0 : 1;
    }
    pid_t child = launch();
    if (!child) {
        _exit(tag == 42 && count == local + 1 && *before == local &&
              token == UINT64_C(0x1122334455667788) ? 17 : 2);
    }
    int status;
    if (child < 0 || waitpid(child, &status, 0) != child) return 1;
    return !WIFEXITED(status) || WEXITSTATUS(status) != 17 || count != local + 1;
}

static int (*volatile callback)(int, int *, uint64_t) = dispatch;

static int invoke(void) {
    int previous = count;
    return callback(42, &previous, UINT64_C(0x1122334455667788));
}

static void handle(int sig) { outcome = sig == SIGUSR1 && !invoke(); }
static void *run(void *arg) { return invoke() ? arg : NULL; }

int main(void) {
#ifdef CHECK_UNSUPPORTED
    if (callback(9, &count, 0)) return 1;
#endif
    if (invoke()) return 2;
    if (signal(SIGUSR1, handle) == SIG_ERR || raise(SIGUSR1) || !outcome) return 3;
    pthread_t thread;
    void *answer;
    if (pthread_create(&thread, NULL, run, &count) || pthread_join(thread, &answer) || answer) return 4;
    if (count != 3) return 5;
    puts("callback, signal handler and pthread all resumed once");
    return 0;
}
