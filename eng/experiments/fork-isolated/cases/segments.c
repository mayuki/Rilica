#include <sys/ipc.h>
#include <sys/shm.h>
#include <sys/wait.h>
#include <stdio.h>
#include <unistd.h>
int main(void) {
    int key=getpid()+0x61430000;
    int id=shmget(key,4096,IPC_CREAT|IPC_EXCL|0600);
    if(id<0) return 1;
    volatile int *ptr=shmat(id,0,0);
    if(ptr==(void*)-1) return 2;
    *ptr=3;
    const volatile int *view=shmat(id,0,SHM_RDONLY);
    if(view==(void*)-1 || *view!=3) return 8;
    int pid=fork(), status;
    if(pid==0) {
        if(shmget(key,4096,0600)!=id) _exit(3);
        volatile int *other=shmat(id,0,0);
        if(other==(void*)-1 || *other!=3) _exit(4);
        *other=77;
        struct shmid_ds ds;
        if(*view!=77 || shmctl(id,IPC_STAT,&ds) || ds.shm_nattch!=5) _exit(9);
        _exit(shmdt((void*)other)!=0);
    }
    if(waitpid(pid,&status,0)!=pid) return 5;
    struct shmid_ds ds;
    if(*view!=77 || shmctl(id,IPC_STAT,&ds) || ds.shm_nattch!=2 || shmdt((void*)view)) return 10;
    int value=*ptr;
    if(shmctl(id,IPC_RMID,0) || shmdt((void*)ptr)) return 6;
    printf("attached value=%d child_status=%d\n",value,status);
    return value!=77 || status;
}
