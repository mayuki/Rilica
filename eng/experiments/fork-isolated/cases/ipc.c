#include <errno.h>
#include <stdio.h>
#include <sys/shm.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(x) do { if (!(x)) { perror(#x); _exit(__LINE__); } } while (0)
int main(void) {
    int ready[2], ack[2], status;
    key_t key = getpid() + 0x51450000;
    CHECK(pipe(ready) == 0 && pipe(ack) == 0);
    pid_t reader = fork();
    CHECK(reader >= 0);
    if (!reader) {
        char ch;
        close(ready[1]); close(ack[0]);
        CHECK(read(ready[0], &ch, 1) == 1);
        int id = shmget(key, 0, 0600);
        CHECK(id >= 0);
        volatile int *ptr = shmat(id, NULL, 0);
        CHECK(ptr != (void *)-1 && *ptr == 17);
        struct shmid_ds ds;
        CHECK(shmctl(id, IPC_STAT, &ds) == 0 && ds.shm_nattch == 2);
        *ptr = 42;
        CHECK(shmctl(id, IPC_RMID, NULL) == 0);
        CHECK(write(ack[1], "a", 1) == 1);
        _exit(0);
    }
    pid_t writer = fork();
    CHECK(writer >= 0);
    if (!writer) {
        char ch;
        close(ready[0]); close(ack[1]);
        int id = shmget(key, 4096, IPC_CREAT|IPC_EXCL|0600);
        CHECK(id >= 0);
        volatile int *ptr = shmat(id, NULL, 0);
        CHECK(ptr != (void *)-1);
        *ptr = 17;
        CHECK(write(ready[1], "r", 1) == 1);
        CHECK(read(ack[0], &ch, 1) == 1);
        CHECK(shmget(key, 0, 0600) == -1 && errno == ENOENT);
        CHECK(*ptr == 42 && shmdt((void *)ptr) == 0);
        _exit(0);
    }
    close(ready[0]); close(ready[1]); close(ack[0]); close(ack[1]);
    CHECK(waitpid(reader, &status, 0) == reader && status == 0);
    CHECK(waitpid(writer, &status, 0) == writer && status == 0);
    puts("sibling lookup, attach count, IPC_RMID and last detach OK");
    return 0;
}
