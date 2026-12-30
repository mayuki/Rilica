#define _GNU_SOURCE
#include <sys/mman.h>
#include <sys/wait.h>
#include <fcntl.h>
#include <stdio.h>
#include <unistd.h>
int main(void) {
    int fd=open("mapped",O_CREAT|O_RDWR,0600);
    if(fd<0 || ftruncate(fd,4096)) return 1;
    volatile int *data=mmap(0,4096,PROT_READ|PROT_WRITE,MAP_SHARED,fd,0);
    if(data==MAP_FAILED || close(fd)) return 2;
    *data=7;
    pid_t p=fork();
    if(!p) { *data=91; _exit(0); }
    int status;
    if(p<0 || waitpid(p,&status,0)!=p || status) return 3;
    printf("file-backed shared=%d\n",*data);
    return *data!=91;
}
