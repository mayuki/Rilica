#include <errno.h>
#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>

typedef void (*handler)(int);

static void finish(int status) { _exit(status); }
static void returns(int value) { (void)value; }
static handler volatile dynamic = finish;

// Any callback that can return would need the caller's frame as well.
__attribute__((noinline)) pid_t dispatch(handler action, int input) {
    pid_t pid = fork();
    if (!pid) action(input);
    return pid;
}

int main(void) {
    int status;
    pid_t pid = dispatch(finish, 17);
    if (pid <= 0 || waitpid(pid, &status, 0) != pid || status != (17 << 8)) return 1;
    pid = dispatch(dynamic, 23);
    if (pid <= 0 || waitpid(pid, &status, 0) != pid || status != (23 << 8)) return 2;
    dynamic = returns;
    errno = 0;
    if (dispatch(dynamic, 9) != -1 || errno != ENOSYS) return 3;
    puts("known callback resumed, returning callback refused");
    return 0;
}
