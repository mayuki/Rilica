#include <errno.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>

static int child;
static pthread_barrier_t barrier;

static void *reap(void *any) {
    int status;
    pthread_barrier_wait(&barrier);
    int pid = waitpid(any ? -1 : child, &status, 0);
    if (pid == child && WIFEXITED(status) && WEXITSTATUS(status) == 17) return (void *)1;
    if (pid == -1 && errno == ECHILD) return NULL;
    return (void *)2;
}

int main(void) {
    int fds[2];
    if (pipe(fds)) return 1;
    child = fork();
    if (child < 0) return 2;
    if (!child) {
        char c;
        close(fds[1]);
        _exit(read(fds[0], &c, 1) == 1 && c == 'x' ? 17 : 1);
    }
    close(fds[0]);
    pthread_t a, b;
    if (pthread_barrier_init(&barrier, NULL, 3) ||
        pthread_create(&a, NULL, reap, NULL) || pthread_create(&b, NULL, reap, &child)) return 3;
    pthread_barrier_wait(&barrier);
    if (write(fds[1], "x", 1) != 1 || close(fds[1])) return 4;
    void *first, *second;
    if (pthread_join(a, &first) || pthread_join(b, &second)) return 5;
    if ((intptr_t)first + (intptr_t)second != 1) return 6;
    puts("waitpid race: one status and one ECHILD");
    return 0;
}
