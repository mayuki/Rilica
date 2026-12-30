#include <errno.h>
#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>
#include <stdlib.h>

static int wait_code(pid_t pid, int n) {
    int s;
    return waitpid(pid,&s,0)==pid && WIFEXITED(s) && WEXITSTATUS(s)==n;
}
static volatile int seed = 17;

int main(void) {
    pid_t p = getpid(), children[3];
    int acc=0;
    for (int i=0; i<3; i++) {
        int expect = seed;
        pid_t kid = fork();
        if (kid<0) return 10;
        if (!kid) {
            if (getppid()!=p || seed!=17+i || expect!=seed) _exit(31);
            pid_t self = getpid();
            int z = seed*2;
            pid_t g = fork();
            if (g<0) _exit(32);
            if (g==0) {
                if (getppid()!=self || self==p || z!=34+2*i) _exit(33);
                seed=999;
                _exit(5+i);
            }
            if (!wait_code(g,5+i) || seed!=expect) _exit(34);
            _exit(20+i);
        }
        children[i]=kid;
        seed++;
        acc+=expect;
    }
    for(int i=2;i>=0;i--) {
        if (!wait_code(children[i],20+i)) return 11;
        if (waitpid(children[i], NULL,0)!=-1 || errno!=ECHILD) return 12;
    }
    if (children[0]==children[1] || children[1]==children[2] || seed!=20 || acc!=54) return 13;
    printf("children=3 grandchildren=3 seed=%d sum=%d\n", seed, acc);
    return 0;
}
