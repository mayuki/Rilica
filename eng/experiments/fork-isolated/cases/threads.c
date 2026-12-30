#define _GNU_SOURCE
#include <pthread.h>
#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>
#include <stdatomic.h>
static atomic_int ready, done;
static _Thread_local int tls;
static int phase;
static void before(void) {phase=phase*10+1;}
static void parent(void) {phase=phase*10+2;}
static void child(void) {phase=phase*10+3;}
static void *worker(void *arg) {
    tls=8;
    atomic_store(&ready,1);
    while(!atomic_load(&done)) usleep(1000);
    return tls==8 ? 0 : arg;
}
int main(void) {
    pthread_t t;
    void *ret=0;
    tls=7;
    int rc=pthread_create(&t,0,worker,&done);
    if(!rc) while(!atomic_load(&ready)) usleep(1000);
    int reg=pthread_atfork(before,parent,child);
    printf("pthread_create=%d atfork=%d tls=%d\n",rc,reg,tls);
    fflush(stdout);
    int p=fork(),st=-1;
    if(!p) _exit(phase==13 && tls==7 ? 0 : 33);
    if(p>0 && waitpid(p,&st,0)!=p) return 4;
    atomic_store(&done,1);
    if(!rc && pthread_join(t,&ret)) return 5;
    printf("parent=%d child_status=%d thread_ok=%d\n",phase,st,!rc&&!ret);
    return phase==12 && !st && tls==7 && !ret && !reg ? 0 : 6;
}
