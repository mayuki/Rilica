#define _GNU_SOURCE
#include <sys/stat.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>
#define CHECK(x) do { if (!(x)) {dprintf(2, "check line %d errno %d\n", __LINE__, errno); _exit(__LINE__);} } while (0)
int main(void) {
    int p[2], s[2], status;
    char buf[8]={0};
    CHECK(mkdir("dir",0700)==0 && chdir("dir")==0);
    int file=open("log", O_RDWR|O_CREAT|O_CLOEXEC, 0600);
    CHECK(file>=0 && write(file,"A",1)==1);
    CHECK(dup2(file,44)==44 && pipe(p)==0 && socketpair(AF_UNIX,SOCK_STREAM,0,s)==0);
    pid_t pid=fork();
    CHECK(pid>=0);
    if(!pid) {
        CHECK(close(p[0])==0 && close(s[0])==0);
        CHECK(read(s[1],buf,1)==1 && buf[0]=='!');
        CHECK(fcntl(file,F_GETFD)==FD_CLOEXEC);
        CHECK(fcntl(file,F_SETFD,0)==0 && close(file)==0);
        CHECK(access("log",F_OK)==0 && write(44,"B",1)==1 && close(44)==0);
        CHECK(dup2(p[1],1)==1 && close(p[1])==0);
        CHECK(write(1,"ok",2)==2 && close(1)==0);
        CHECK(write(s[1],"?",1)==1);
        _exit(17);
    }
    CHECK(close(44)==0 && close(p[1])==0 && close(s[1])==0);
    CHECK(write(s[0],"!",1)==1);
    CHECK(read(p[0],buf,2)==2 && !memcmp(buf,"ok",2));
    CHECK(read(p[0],buf,1)==0 && read(s[0],buf,1)==1 && buf[0]=='?');
    CHECK(waitpid(pid,&status,0)==pid && WIFEXITED(status) && WEXITSTATUS(status)==17);
    CHECK(read(s[0],buf,1)==0);
    CHECK(fcntl(file,F_GETFD)==FD_CLOEXEC && lseek(file,0,SEEK_CUR)==2);
    CHECK(write(file,"C",1)==1 && pread(file,buf,3,0)==3 && !memcmp(buf,"ABC",3));
    puts("file=ABC flags=independent pipe=ok socketpair=ok EOF=ok");
    return 0;
}
