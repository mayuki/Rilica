#define _GNU_SOURCE
#include <sys/mman.h>
#include <sys/wait.h>
#include <unistd.h>
#include <stdio.h>
int main(void) {
    volatile int *shared=mmap(0,4096,PROT_READ|PROT_WRITE,MAP_SHARED|MAP_ANONYMOUS,-1,0);
    volatile int *priv=mmap(0,4096,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);
    if(shared==MAP_FAILED || priv==MAP_FAILED) return 2;
    *priv=*shared=1;
    int p=fork(), st;
    if(p==0) { *priv=*shared=9; _exit(0); }
    if(p<0 || waitpid(p,&st,0)!=p || st) return 3;
    printf("shared=%d private=%d\n",*shared,*priv);
    return *shared!=9 || *priv!=1;
}
