#define _GNU_SOURCE
#include <errno.h>
#include <pthread.h>
#include <stdint.h>
#include <signal.h>
#include <stdio.h>
#include <sys/syscall.h>
#include <unistd.h>
#include <sys/wait.h>

enum { N = 4, LOOPS = 500 };
static _Thread_local int local = 19;
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t changed = PTHREAD_COND_INITIALIZER;
static int count, ready, release;
static long tids[N];
static uintptr_t addresses[N];

static int block(int signal) {
    sigset_t mask;
    sigemptyset(&mask);
    sigaddset(&mask, signal);
    return pthread_sigmask(SIG_BLOCK, &mask, NULL);
}

static int mask_ok(int worker) {
    sigset_t mask;
    return !pthread_sigmask(SIG_BLOCK, NULL, &mask) &&
        sigismember(&mask, SIGUSR1) == 1 && sigismember(&mask, SIGUSR2) == worker;
}

static void *run(void *argument) {
    int i = (intptr_t)argument;
    int failed = local != 19 || !mask_ok(0) || block(SIGUSR2);
    local = 31+i;
    errno = 17+i;
    tids[i] = syscall(SYS_gettid);
    addresses[i] = (uintptr_t)&local;
    pthread_mutex_lock(&lock);
    ++ready;
    pthread_cond_broadcast(&changed);
    while (!release) pthread_cond_wait(&changed, &lock);
    pthread_mutex_unlock(&lock);
    for (int n=0;n<LOOPS;++n) {
        pthread_mutex_lock(&lock);
        ++count;
        pthread_mutex_unlock(&lock);
    }
    return (void *)(intptr_t)(failed || !mask_ok(1) || local != 31+i || errno != 17+i || tids[i] == getpid());
}
int main(void) {
    pthread_t workers[N];
    if (block(SIGUSR1)) return 1;
    local = 88;
    for(int i=0;i<N;++i) {
        int rc=pthread_create(&workers[i],NULL,run,(void *)(intptr_t)i);
        if(rc) {fprintf(stderr,"create %d returned %d\n",i,rc); return 2;}
    }
    pthread_mutex_lock(&lock);
    while (ready < N) pthread_cond_wait(&changed,&lock);
    pthread_mutex_unlock(&lock);
#ifndef NO_FORK
    int pid=fork(), status;
    if (!pid) _exit(!mask_ok(0) || local != 88 || syscall(SYS_gettid) != getpid());
    if (pid<0 || waitpid(pid,&status,0)!=pid || status) return 3;
#endif
    pthread_mutex_lock(&lock);
    release=1;
    pthread_cond_broadcast(&changed);
    pthread_mutex_unlock(&lock);
    for(int i=0;i<N;++i) {
        void *result;
        if(pthread_join(workers[i],&result) || result) return 4;
        for(int j=0;j<i;++j)
            if (addresses[i]==addresses[j] || tids[i]==tids[j]) return 5;
    }
    printf("workers=%d count=%d main_tls=%d\n", ready, count, local);
    return !mask_ok(0) || count!=N*LOOPS || local!=88;
}
