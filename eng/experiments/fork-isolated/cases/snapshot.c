#include <stdio.h>
#include <stdlib.h>
#include <sys/wait.h>
#include <unistd.h>

static int await_file(const char *path) {
    for (int i=0;i<5000;i++) {
        if (access(path,F_OK)==0) return 1;
        usleep(1000);
    }
    return 0;
}
static int touch(const char *path) {
    FILE *f = fopen(path, "w");
    return f && fclose(f)==0;
}
// Keep the pointer and the access visible even after LLVM optimization.
static volatile int *volatile value;
int main(int argc, char **argv) {
    int initial = argc == 3 ? atoi(argv[2]) : 42;
    value = malloc(sizeof *value);
    if (!value) return 10;
    *value=initial;
    pid_t child=fork();
    if (child<0) return 11;
    if (child==0) {
        if (!await_file("go")) _exit(12);
        FILE *f=fopen("dump.txt","w");
        if (!f || fprintf(f,"%d\n",*value)<0 || fclose(f)!=0) _exit(13);
        if (!touch("saved")) _exit(14);
        _exit(7);
    }
    int status;
    *value=88;
    if (waitpid(child,&status,WNOHANG)!=0) return 15;
    if (!touch("go") || !await_file("saved")) return 16;
    FILE *f=fopen("dump.txt","r");
    int dump=0;
    if (!f || fscanf(f,"%d",&dump)!=1 || fclose(f)!=0) return 17;
    if (waitpid(child,&status,0)!=child || !WIFEXITED(status) || WEXITSTATUS(status)!=7) return 18;
    printf("parent=%d snapshot=%d exit=%d\n",*value,dump,WEXITSTATUS(status));
    free((void *)value);
    return dump==initial ? 0 : 19;
}
