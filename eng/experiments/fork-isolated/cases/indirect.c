#include <unistd.h>
#include <sys/wait.h>
static pid_t (*volatile fp)(void) = fork;
int main(void) {
    pid_t p = fp();
    if (!p) _exit(0);
    return p>0 && waitpid(p,0,0)==p ? 0 : 1;
}
