#include <errno.h>
#include <stdio.h>
#include <sys/wait.h>

extern int route(int choice, int value);
extern int calls;

int main(void) {
    for (int choice = 0; choice < 2; choice++) {
        int seed = 17 + choice;
        int pid = route(choice, seed);
        // Each child returns through the library and the original main.
        if (pid < -1) return -pid;
        int status;
        if (pid <= 0 || waitpid(pid, &status, 0) != pid) return 1;
        if (!WIFEXITED(status) || WEXITSTATUS(status) != seed + choice + 3) return 2;
        if (calls != choice + 1) return 3;
    }
    if (route(2, 2) != 5 || calls != 2) return 4;
#ifdef CHECK_UNSUPPORTED
    errno = 0;
    if (route(3, 2) != -1 || errno != ENOSYS) return 5;
#endif
    puts("two callbacks returned through archive members exactly once");
    return 0;
}
