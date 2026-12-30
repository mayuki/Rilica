#define _POSIX_C_SOURCE 200809L
#include <stdint.h>
#include <stdio.h>
#include <time.h>
#include <unistd.h>
#include <sys/wait.h>
#include <zlib.h>
static volatile int request;
static unsigned char raw[65536], encoded[70000];
static uint64_t now(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return 1000000000ull*t.tv_sec+t.tv_nsec;
}
static __attribute__((noinline)) unsigned mix(unsigned v) {
    return (v*1664525u+1013904223u)^(v>>11);
}
static __attribute__((noinline)) unsigned step(unsigned v) {
    if (request) {
        int pid=fork();
        if(!pid) _exit(0);
        if(pid>0) waitpid(pid,0,0);
    }
    return (v*1664525u+1013904223u)^(v>>11);
}
int main(void) {
    for(unsigned i=0;i<65536;i++) raw[i]=(i*i+7*i)>>7;
    for(int round=0;round<9;round++) {
        unsigned a=3,b=3,checksum=0;
        uint64_t t0=now();
        for(int i=0;i<5000000;i++) a=mix(a);
        uint64_t t1=now();
        for(int i=0;i<1000000;i++) b=step(b);
        uint64_t t2=now();
        for(int i=0;i<32;i++) {
            unsigned long len=sizeof encoded;
            if(compress2(encoded,&len,raw,sizeof raw,1)) return 1;
            checksum+=len+encoded[i];
        }
        uint64_t t3=now();
        printf("%d %lu %lu %lu %u %u %u\n",round,t1-t0,t2-t1,t3-t2,a,b,checksum);
    }
}
