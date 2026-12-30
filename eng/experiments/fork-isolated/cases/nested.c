#include <stdlib.h>
#include <stdio.h>
#include <unistd.h>
#include <sys/wait.h>

static volatile int counter;
static volatile int seed = 9;

__attribute__((noinline)) static int leaf(int *stack, int *heap) {
    int v = ++counter + seed;
    puts("once before fork");
    fflush(stdout);
    pid_t old = getpid();
    pid_t child = fork();
    if (child < 0) { perror("fork"); exit(10); }
    if (child == 0) {
        if (getppid() != old || getpid() == old) _exit(50);
        *stack += 100;
        *heap += 200;
        counter += 300;
        return v + 7;
    }
    // These writes happen before waitpid in the parent and must not affect the child.
    *stack += 5;
    *heap += 6;
    int status = 0;
    if (waitpid(child, &status, 0) != child || !WIFEXITED(status) || WEXITSTATUS(status) != 23) exit(11);
    if (getpid() != old || *stack != 16 || *heap != 18 || counter != 1) exit(12);
    return v;
}

__attribute__((noinline)) static int descend(int level, int *stack, int *heap) {
    int saved = seed + level;
    int answer = level == 0 ? leaf(stack, heap) : descend(level-1, stack, heap);
    return saved + answer;
}

int main(int argc, char **argv) {
    int here = seed + 2;
    int *p = malloc(sizeof *p);
    if (!p) return 13;
    *p = seed + 3;
    int result = descend(3, &here, p);
    int kid = counter == 301;
    printf("%s stack=%d heap=%d global=%d result=%d arg=%s\n",
        kid ? "child" : "parent", here, *p, counter, result, argv[1]);
    fflush(stdout);
    free(p);
    if (kid) _exit(result == 59 && here == 111 ? 23 : 51);
    return result == 52 ? 0 : 14;
}
