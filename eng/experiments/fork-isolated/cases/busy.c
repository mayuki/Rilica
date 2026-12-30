#include <errno.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>

// No syscalls in this loop. A build without loop polls must decline the
// first snapshot, then recover after joining the worker.
static atomic_int ready, done;
static void *busy(void *arg) {
    atomic_store(&ready, 1);
    while (!atomic_load(&done)) {}
    return arg;
}

int main(void) {
    pthread_t thread;
    if (pthread_create(&thread, NULL, busy, NULL)) return 1;
    while (!atomic_load(&ready)) usleep(1000);
    int pid = fork();
    int status;
    if (!pid) _exit(!atomic_load(&ready) || atomic_load(&done));
#ifdef NO_POLLS
    int rejected = pid == -1 && errno == EAGAIN;
    int failed = !rejected;
#else
    int failed = pid < 0 || waitpid(pid, &status, 0) != pid || status;
#endif
    atomic_store(&done, 1);
    if (pthread_join(thread, NULL) || failed) return 2;
    pid = fork();
    if (!pid) _exit(0);
    if (pid < 0 || waitpid(pid, &status, 0) != pid || status) return 3;
#ifdef NO_POLLS
    puts("snapshot refused, retry after join OK");
#else
    puts("fork during CPU loop and after join OK");
#endif
    return 0;
}
