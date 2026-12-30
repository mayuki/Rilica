#include <errno.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>

// No syscall checkpoint. The experiment must refuse an unsafe snapshot,
// restore the parent's state and allow the next fork after the worker joins.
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
    if (!pid) _exit(1);
    int rejected = pid == -1 && errno == EAGAIN;
    atomic_store(&done, 1);
    if (pthread_join(thread, NULL) || !rejected) return 2;
    pid = fork();
    if (!pid) _exit(0);
    int status;
    if (pid < 0 || waitpid(pid, &status, 0) != pid || status) return 3;
    puts("snapshot refused, retry after join OK");
    return 0;
}
