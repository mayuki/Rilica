#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>

#ifndef ROUNDS
#define ROUNDS 9
#endif

static volatile int data = 42;
int main(void) {
    for (int i=0; i<ROUNDS; i++) {
        data += 1;
        pid_t p=fork();
        if (p<0) return 1;
        if (!p) { data+=1; _exit(data==44+i ? 7 : 8); }
        int s;
        if (waitpid(p,&s,0)!=p || !WIFEXITED(s) || WEXITSTATUS(s)!=7) return 2;
    }
    printf("rounds=%d data=%d\n",ROUNDS,data);
    return data==42+ROUNDS ? 0 : 3;
}
