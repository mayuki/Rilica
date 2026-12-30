#include <stdio.h>
#include <unistd.h>
#include <sys/wait.h>

int main(void) {
    int x = 42;
    pid_t pid = fork();
    if (pid < 0) { perror("fork"); return 10; }
    if (pid == 0) {
        x++;
        printf("child: %d\n", x);
        fflush(stdout);
        _exit(0);
    }
    if (waitpid(pid, NULL, 0) != pid) return 11;
    printf("parent: %d\n", x);
    return 0;
}
