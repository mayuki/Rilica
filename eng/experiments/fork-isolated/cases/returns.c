#include <sys/wait.h>
#include <stdio.h>
#include <unistd.h>
#include <errno.h>
static int global=3;
static int branch(int x) {
    int value=++global;
    int p=fork();
    if(p<0) return -1;
    if(!p) return value+x;
    int status;
    if(waitpid(-1,&status,0)!=p || !WIFEXITED(status)) return -1;
    if(waitpid(-1,0,WNOHANG)!=-1 || errno!=ECHILD) return -1;
    return -WEXITSTATUS(status);
}
int main(void) {
    int x=branch(8);
    if(x>0) { printf("return from child main=%d\n",x); return x; }
    printf("waited=%d global=%d\n",-x,global);
    return x==-12 && global==4 ? 0 : 4;
}
