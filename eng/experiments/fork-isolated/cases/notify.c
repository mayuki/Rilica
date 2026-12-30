#define _GNU_SOURCE
#include <unistd.h>
#include <stdio.h>
#include <sys/wait.h>
#include <signal.h>
#include <sys/prctl.h>
static volatile sig_atomic_t ended, request;
static void handler(int n) { if(n==SIGCHLD) ended=1; else if(n==SIGUSR1) request=1; }
int main(void) {
    int p[2],st; char c;
    if(signal(SIGCHLD,handler)==SIG_ERR || signal(SIGUSR1,handler)==SIG_ERR || pipe(p)) return 1;
    pid_t pid=fork();
    if(!pid) {
        int sig=0;
        if(setsid()!=getpid() || getsid(0)!=getpid()) _exit(2);
        if(prctl(PR_SET_PDEATHSIG,SIGUSR2) || prctl(PR_GET_PDEATHSIG,&sig) || sig!=SIGUSR2) _exit(3);
        close(p[0]); if(write(p[1],"!",1)!=1) _exit(4);
        for(int i=0;i<1000&&!request;i++) usleep(1000);
        _exit(request?17:5);
    }
    close(p[1]);
    if(pid<0 || read(p[0],&c,1)!=1 || kill(pid,SIGUSR1)) return 6;
    for(int i=0;i<2000&&!ended;i++) usleep(1000);
    if(waitpid(-1,&st,WNOHANG)!=pid || !WIFEXITED(st) || WEXITSTATUS(st)!=17) return 7;
    printf("child handled SIGUSR1, parent SIGCHLD=%d\n",ended);
    return !ended;
}
