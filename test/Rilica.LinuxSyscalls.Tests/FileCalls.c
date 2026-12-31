#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <pthread.h>
#include <sched.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/file.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/statfs.h>
#include <sys/syscall.h>
#include <sys/uio.h>
#include <sys/un.h>
#include <unistd.h>

/* Tells of each call what it answers, for a comparison with Linux */
#define T(call) do { errno = 0; long result = (long)(call); if (result == -1) printf("%s: %s\n", #call, error()); else printf("%s = %ld\n", #call, result); } while (0)

static const char *error(void)
{
#define E(name) case name: return #name;
    switch (errno)
    {
        E(EPERM) E(ENOENT) E(EINTR) E(EBADF) E(EAGAIN) E(EACCES) E(EBUSY) E(EEXIST) E(EXDEV) E(ENODEV) E(ENOTDIR) E(EISDIR) E(EINVAL) E(ENOTTY)
        E(EFBIG) E(ENOSPC) E(ESPIPE) E(EROFS) E(ENAMETOOLONG) E(ENOSYS) E(ENOTEMPTY) E(ELOOP) E(EOVERFLOW) E(EOPNOTSUPP) E(ECONNREFUSED) E(EADDRINUSE) E(ENXIO)
    }
    return errno ? "another error" : "no error";
}

static int put(const char *name, const char *text)
{
    int f = open(name, O_CREAT | O_TRUNC | O_WRONLY, 0644), n = write(f, text, strlen(text));
    return close(f) || n != strlen(text);
}

static const char *get(const char *name)
{
    static char text[200];
    int f = open(name, O_RDONLY), n = f < 0 ? -1 : read(f, text, 199);
    close(f);
    text[n < 0 ? 0 : n] = 0;
    return n < 0 ? "(none)" : text;
}

static void show(const char *path)
{
    struct stat s;
    if (lstat(path, &s)) printf("%s: %s\n", path, error());
    else printf("%s: %o %ld links, size %ld\n", path, s.st_mode, (long)s.st_nlink, S_ISDIR(s.st_mode) ? 0L : (long)s.st_size);
}

static void list(const char *path)
{
    struct dirent **names;
    int n = scandir(path, &names, NULL, alphasort);
    printf("%s:", path);
    for (int i = 0; i < n; i++) printf(" %s/%d", names[i]->d_name, names[i]->d_type);
    puts(n < 0 ? " none" : "");
}

static int is(const char *path, const char *other)
{
    struct stat a, b;
    return !stat(path, &a) && !stat(other, &b) && a.st_ino == b.st_ino && a.st_dev == b.st_dev;
}

static void names(void)
{
    T(mkdir("d", 0755)); T(mkdir("d", 0755)); T(mkdir("d/", 0755)); T(mkdir("no/d", 0755)); T(mkdir("e/", 0700));
    T(put("f", "text")); T(mkdir("f", 0755)); T(mkdir("f/x", 0755)); T(mkdir(".", 0755)); T(mkdir("..", 0755));
    T(put("d/one", "1")); T(put("d/two", "22"));
    show("d"); show("e"); show("f"); show("no"); show("f/x"); show("f/"); show("d/."); show("d/.."); show("");
    list("."); list("d"); list("f"); list("no");
    T(rmdir("d")); T(rmdir("f")); T(rmdir("no")); T(rmdir("e/.")); T(rmdir("e")); T(rmdir("e")); T(unlink("d")); T(unlink("no")); T(unlink("f/")); T(unlink("f/x"));
    T(rename("no", "x")); T(rename("d/one", "one")); T(rename("one", "d")); T(rename("d", "one")); T(rename("d", "d/in")); T(rename("one", "no/one"));
    T(rename("d/two", "one")); puts(get("one")); T(mkdir("e", 0755)); T(rename("d", "e")); list("."); T(put("e/x", "")); T(mkdir("d", 0755)); T(rename("d", "e")); T(rename("e", "d/"));
    T(rename("one", "one")); T(rename("one", "two/")); T(rename("one/", "two")); T(rename(".", "two")); T(rename("d", ".")); T(rename("d/", "e/"));
    T(renameat2(AT_FDCWD, "one", AT_FDCWD, "f", RENAME_NOREPLACE)); T(renameat2(AT_FDCWD, "one", AT_FDCWD, "g", RENAME_NOREPLACE)); list(".");
    char name[300];
    memset(name, 'n', 299), name[299] = 0;
    T(put(name, "") ); T(mkdir(name, 0755)); T(access(name, F_OK)); T(rename("g", name)); name[255] = 0; T(put(name, "x")); T(unlink(name));
}

static void links(void)
{
    char text[100] = "";
    T(mkdir("a", 0755)); T(mkdir("b", 0755)); T(mkdir("b/c", 0755)); T(put("b/f", "in b")); T(put("b/c/f", "in c")); T(put("f", "here"));
    T(symlink("../b/c", "a/up")); T(symlink("b/f", "to")); T(symlink("nothing", "lost")); T(symlink("loop", "loop")); T(symlink("b", "dir")); T(symlink("x", "to")); T(symlink("", "empty"));
    T(symlink("x", "no/x")); T(symlink("x", "new/"));
    puts(get("a/up/f")); puts(get("a/up/../f")); puts(get("to")); puts(get("lost")); puts(get("loop")); puts(get("dir/f")); puts(get("dir/../f")); puts(get("no/../f")); puts(get("f/../f")); puts(get("b/f/"));
    T(readlink("to", text, 100)); puts(text); T(readlink("f", text, 100)); T(readlink("no", text, 100)); T(readlink("dir/", text, 100)); T(readlink("a/up", text, 2)); T(readlink("b", text, 100));
    show("to"); show("dir"); show("dir/"); show("lost"); show("loop");
    T(open("to", O_RDONLY | O_NOFOLLOW)); T(open("dir", O_RDONLY | O_NOFOLLOW | O_DIRECTORY)); T(open("to", O_CREAT | O_EXCL | O_WRONLY, 0644)); T(open("loop", O_RDONLY));
    T(open("lost", O_CREAT | O_EXCL | O_WRONLY, 0644)); T(put("lost", "found")); puts(get("nothing")); show("nothing");
    T(unlink("dir/")); T(rmdir("dir")); T(rmdir("dir/")); T(unlink("dir")); T(rename("to", "b/to")); T(readlink("b/to", text, 100)); puts(get("b/to"));
    T(link("f", "hard")); T(is("f", "hard")); show("f"); T(link("f", "hard")); T(link("no", "x")); T(link("a", "x")); T(link("f", "no/x")); T(link("f", "x/")); T(link("b/to", "tolink")); show("tolink");
    T(linkat(AT_FDCWD, "a/up/f", AT_FDCWD, "cf", AT_SYMLINK_FOLLOW)); T(rename("f", "hard")); show("f"); T(put("f", "longer")); puts(get("hard")); T(unlink("f")); show("hard");
    T(chdir("a/up")); T(access("../f", F_OK)); T(access("../../f", F_OK)); puts(get("f")); T(chdir("../..")); T(chdir("f")); T(chdir("hard")); T(chdir("no"));
    char real[PATH_MAX], root[PATH_MAX];
    T(realpath(".", root) == root); T(realpath("a/up/f", real) == real); puts(real + strlen(root));
    int d = open("a", O_RDONLY | O_DIRECTORY);
    T(d >= 0); T(faccessat(d, "up/f", F_OK, 0)); T(mkdirat(d, "new", 0755)); T(unlinkat(d, "new", AT_REMOVEDIR)); T(unlinkat(d, "no", 0)); T(fchdir(d)); T(access("up", F_OK)); T(chdir("..")); T(close(d));
    int f = open("hard", O_RDONLY);
    T(faccessat(f, "x", F_OK, 0)); T(fchdir(f)); T(close(f)); T(faccessat(99, "x", F_OK, 0));
    list("."); list("a");
    T(rename("b/c/f", "b")); T(rename("b/c", "b")); T(rename("b", "b/c/x")); T(rename("b", "b/c")); T(renameat2(AT_FDCWD, "b/c/f", AT_FDCWD, "b", RENAME_NOREPLACE));
}

static void contents(void)
{
    char b[100] = "";
    int f = open("f", O_CREAT | O_EXCL | O_RDWR, 0640), g;
    T(f >= 0); show("f"); T(open("f", O_CREAT | O_EXCL | O_RDWR, 0640)); T(open("f", O_RDONLY | O_DIRECTORY)); T(open(".", O_WRONLY)); T(open(".", O_CREAT | O_RDONLY, 0644)); T(open("new/", O_CREAT | O_WRONLY, 0644)); T(open("no/f", O_CREAT | O_WRONLY, 0644));
    T(open("f/x", O_RDONLY)); T(open("no", O_RDWR)); T(open("no", O_TRUNC | O_WRONLY));
    T(write(f, "0123456789", 10)); T(read(f, b, 10)); T(lseek(f, 0, SEEK_CUR)); T(lseek(f, 2, SEEK_SET)); T(read(f, b, 3)); puts(b); T(lseek(f, -2, SEEK_END)); T(read(f, b, 10)); T(lseek(f, -1, SEEK_SET)); T(lseek(f, 0, 9)); T(lseek(f, -100, SEEK_CUR));
    T(pread(f, b, 4, 8)); T(pread(f, b, 4, 100)); T(pread(f, b, 4, -1)); T(pwrite(f, "AB", 2, 4)); T(lseek(f, 0, SEEK_CUR)); puts(get("f"));
    T(lseek(f, 20, SEEK_SET)); T(write(f, "z", 1)); show("f"); T(pread(f, b, 1, 15)); T(b[0]); T(ftruncate(f, 5)); T(lseek(f, 0, SEEK_CUR)); puts(get("f")); T(ftruncate(f, 8)); T(pread(f, b, 8, 0)); T(b[6]); T(ftruncate(f, -1)); T(truncate("f", 3)); T(truncate("no", 3)); T(truncate(".", 3)); puts(get("f"));
    g = open("f", O_WRONLY | O_APPEND); T(g >= 0); T(write(g, "de", 2)); T(lseek(g, 0, SEEK_CUR)); T(lseek(g, 0, SEEK_SET)); T(write(g, "fg", 2)); T(syscall(SYS_pwrite64, g, "h", 1, 0L)); puts(get("f")); T(read(g, b, 1)); T(fcntl(g, F_GETFL) & (O_ACCMODE | O_APPEND)); T(fcntl(g, F_SETFL, 0)); T(pwrite(g, "X", 1, 0)); puts(get("f")); T(close(g));
    g = open("f", O_RDONLY); T(write(g, "x", 1)); T(ftruncate(g, 0)); T(fallocate(g, 0, 0, 10)); int h = dup(g); T(read(g, b, 2)); T(lseek(h, 0, SEEK_CUR)); T(close(g)); T(read(h, b, 100)); T(read(h, b, 100)); T(close(h)); T(read(h, b, 1));
    struct iovec v[2] = { { "ab", 2 }, { "cde", 3 } }, w[2] = { { b, 4 }, { b + 50, 10 } };
    T(lseek(f, 0, SEEK_SET)); T(writev(f, v, 2)); T(preadv(f, w, 2, 0)); T(memcmp(b + 50, "eg", 2)); T(fsync(f)); T(fdatasync(f)); T(posix_fallocate(f, 0, 30)); show("f"); T(fallocate(f, FALLOC_FL_KEEP_SIZE, 0, 100)); show("f"); T(fallocate(f, FALLOC_FL_PUNCH_HOLE | FALLOC_FL_KEEP_SIZE, 1, 2)); T(pread(f, b, 5, 0)); T(b[0]); T(b[1]); T(b[2]); T(b[3]); T(fallocate(f, FALLOC_FL_PUNCH_HOLE, 1, 2)); T(fallocate(f, 0, 0, 0));
    T(unlink("f")); show("f"); T(pread(f, b, 1, 0)); struct stat s; T(fstat(f, &s)); T(s.st_nlink); T(put("f", "new")); T(pread(f, b, 1, 0)); T(b[0]); T(close(f));
    char *big = malloc(400000), *back = malloc(400000);
    for (int i = 0; i < 400000; i++) big[i] = i * 7 + i / 1000;
    f = open("big", O_CREAT | O_TRUNC | O_RDWR, 0644);
    T(write(f, big, 300)); T(write(f, big + 300, 131000)); T(write(f, big + 131300, 268700)); T(pread(f, back, 400000, 0)); T(memcmp(big, back, 400000)); T(ftruncate(f, 131073)); T(ftruncate(f, 270000)); T(pread(f, back, 400000, 0)); T(memcmp(big, back, 131073)); int z = 0; for (int i = 131073; i < 270000; i++) z |= back[i]; T(z);
    T(pwrite(f, "end", 3, 3000000000)); show("big"); T(pread(f, back, 5, 2999999998)); T(memcmp(back, "\0\0end", 5)); fstat(f, &s); T(s.st_blocks * 512 < 1000000); T(close(f));
}

static void attributes(void)
{
    struct stat s;
    struct timespec t[2] = { { 1000, 5 }, { 2000, 7 } };
    umask(027);
    T(put("f", "x")); show("f"); T(mkdir("d", 0777)); show("d"); T(chmod("f", 04751)); show("f"); T(chmod("no", 0644)); int f = open("f", O_RDWR); T(fchmod(f, 0600)); show("f"); T(chmod("d", 01777)); show("d");
    T(utimensat(AT_FDCWD, "f", t, 0)); T(stat("f", &s)); T(s.st_atim.tv_sec); T(s.st_atim.tv_nsec); T(s.st_mtim.tv_sec); T(s.st_mtim.tv_nsec); T(s.st_ctim.tv_sec > 100000); t[0].tv_nsec = UTIME_OMIT; t[1].tv_nsec = UTIME_NOW; T(futimens(f, t)); T(fstat(f, &s)); T(s.st_atim.tv_sec); T(s.st_mtim.tv_sec > 100000); T(utimensat(AT_FDCWD, "no", NULL, 0)); t[0].tv_nsec = 2000000000; T(utimensat(AT_FDCWD, "f", t, 0));
    T(symlink("f", "l")); T(fchmodat(AT_FDCWD, "l", 0644, 0)); show("l"); show("f"); struct timespec old[2] = { { 5, 0 }, { 6, 0 } }; T(utimensat(AT_FDCWD, "l", old, AT_SYMLINK_NOFOLLOW)); T(lstat("l", &s)); T(s.st_mtim.tv_sec); T(stat("f", &s)); T(s.st_mtim.tv_sec == 6);
    T(chown("f", -1, -1)); T(chown("f", geteuid(), getegid())); T(lchown("l", geteuid(), -1)); T(fchown(f, -1, getegid())); T(chown("no", -1, -1)); T(stat("f", &s)); T(s.st_uid == geteuid() && s.st_gid == getegid());
    T(access("f", R_OK | W_OK)); T(access("f", X_OK)); T(access("d", X_OK)); T(access("no", F_OK)); T(access("f/x", F_OK)); T(access("f/", F_OK)); T(access("d/", F_OK)); T(access("l", F_OK));
    struct statfs v; T(statfs("f", &v)); T(v.f_namelen); T(statfs("no", &v)); T(fstatfs(f, &v)); T(close(f));
    T(put("m", "1")); T(utimensat(AT_FDCWD, "m", old, 0)); T(put("m", "2")); T(stat("m", &s)); T(s.st_mtim.tv_sec > 100000); T(utimensat(AT_FDCWD, "d", old, 0)); T(put("d/x", "")); T(stat("d", &s)); T(s.st_mtim.tv_sec > 100000); T(utimensat(AT_FDCWD, "d", old, 0)); T(unlink("d/x")); T(stat("d", &s)); T(s.st_mtim.tv_sec > 100000);
    T(mknod("node", S_IFREG | 0644, 0)); show("node"); T(mknod("node", S_IFREG | 0644, 0)); T(mknod("no/x", S_IFREG, 0));
}

static void locks(void)
{
    struct flock l = { F_WRLCK, SEEK_SET, 0, 10 }, r = { F_RDLCK, SEEK_SET, 5, 10 };
    T(put("f", "0123456789abcdef"));
    int f = open("f", O_RDWR), g = open("f", O_RDWR), o = open("f", O_RDONLY);
    T(fcntl(f, F_SETLK, &l)); T(fcntl(g, F_SETLK, &r)); T(fcntl(g, F_GETLK, &l)); T(l.l_type == F_UNLCK); T(fcntl(o, F_SETLK, &l));
    l.l_type = F_WRLCK; T(fcntl(o, F_SETLK, &l)); l.l_pid = 0; T(fcntl(f, F_OFD_SETLK, &l)); l.l_type = F_UNLCK; T(fcntl(f, F_SETLK, &l)); l = (struct flock){ F_WRLCK, SEEK_END, -4, 0 }; T(fcntl(f, F_OFD_SETLK, &l)); struct flock q = { F_RDLCK, SEEK_SET, 0, 0 }; T(fcntl(g, F_OFD_GETLK, &q)); T(q.l_type == F_WRLCK); T(q.l_start); T(q.l_len); T(q.l_pid);
    q = (struct flock){ F_RDLCK, SEEK_SET, 0, 0 }; T(fcntl(g, F_OFD_SETLK, &q)); q.l_len = 12; T(fcntl(g, F_OFD_SETLK, &q)); q = (struct flock){ F_WRLCK, SEEK_SET, -1, 1 }; T(fcntl(f, F_SETLK, &q));
    T(flock(f, LOCK_EX)); T(flock(g, LOCK_SH | LOCK_NB)); T(flock(g, LOCK_UN)); T(flock(f, LOCK_SH)); T(flock(g, LOCK_SH | LOCK_NB)); T(flock(f, LOCK_EX | LOCK_NB)); T(close(g)); T(flock(f, LOCK_EX | LOCK_NB)); T(flock(o, LOCK_SH | LOCK_NB)); T(close(f)); T(flock(o, LOCK_EX | LOCK_NB)); T(flock(o, 7));
    f = open("f", O_RDWR); T(flock(o, LOCK_SH)); T(flock(f, LOCK_SH)); T(flock(f, LOCK_EX | LOCK_NB)); T(flock(o, LOCK_EX | LOCK_NB)); T(flock(f, LOCK_SH | LOCK_NB)); T(flock(o, LOCK_EX | LOCK_NB)); T(flock(o, LOCK_SH)); T(flock(f, LOCK_SH | LOCK_NB)); T(flock(f, LOCK_SH)); T(close(f)); T(close(o));
}

static void maps(void)
{
    char b[20] = "";
    T(put("f", "0123456789")); T(truncate("f", 5000));
    int f = open("f", O_RDWR), o = open("f", O_RDONLY), w = open("f", O_WRONLY);
    char *p = mmap(NULL, 5000, PROT_READ | PROT_WRITE, MAP_PRIVATE, f, 0);
    T(p != MAP_FAILED); T(memcmp(p, "0123456789", 11)); p[0] = 'P'; T(pread(f, b, 1, 0)); T(b[0]); T(p[4999]); T(munmap(p, 5000));
    char *q = mmap(NULL, 100, PROT_READ, MAP_PRIVATE, o, 4096); T(q != MAP_FAILED); T(q[0]);
    T(mmap(NULL, 100, PROT_READ, MAP_PRIVATE, w, 0)); T(mmap(NULL, 100, PROT_READ, MAP_PRIVATE, f, 5)); T(mmap(NULL, 100, PROT_READ | PROT_WRITE, MAP_SHARED, o, 0));
    char *s = mmap(NULL, 5000, PROT_READ | PROT_WRITE, MAP_SHARED, f, 0), *t = mmap(NULL, 5000, PROT_READ, MAP_SHARED, o, 0);
    T(s != MAP_FAILED); T(t != MAP_FAILED); s[1] = 'S'; T(t[1]); T(pread(o, b, 3, 0)); puts(b); T(pwrite(w, "W", 1, 2)); T(s[2]); T(lseek(f, 0, SEEK_CUR)); T(write(f, "AB", 2)); T(t[0]); T(msync(s, 5000, MS_SYNC)); T(ftruncate(f, 4)); show("f"); T(ftruncate(f, 9000)); T(s[4000]); puts(get("f"));
    T(unlink("f")); s[0] = 'U'; T(t[0]); T(close(f) | close(o) | close(w)); T(s[1]); T(munmap(s, 5000)); T(munmap(t, 5000)); T(put("f", "again")); puts(get("f"));
}

static int turn, done;

static void *writes(void *file)
{
    for (int i = 1; i <= 20000; i++)
    {
        for (int n = 0; __atomic_load_n(&turn, __ATOMIC_ACQUIRE) < i; n++) if (n > 1000) sched_yield();
        for (volatile int wait = i % 500; wait > 0; wait--);
        pwrite((long)file, "x", 1, 99);
        __atomic_store_n(&done, i, __ATOMIC_RELEASE);
    }

    return NULL;
}

/* how often a file is not as long as one thread has made it, since another one makes it longer meanwhile, but less so */
static int losses(int f)
{
    pthread_t t;
    int lost = 0;
    pthread_create(&t, NULL, writes, (void *)(long)f);
    for (int i = 1; i <= 20000; i++)
    {
        ftruncate(f, 0);
        __atomic_store_n(&turn, i, __ATOMIC_RELEASE);
        fallocate(f, 0, 0, 50);
        while (__atomic_load_n(&done, __ATOMIC_ACQUIRE) < i) sched_yield();
        lost += lseek(f, 0, SEEK_END) != 100;
    }

    pthread_join(t, NULL);
    return lost;
}

static void edges(void)
{
    char b[4];
    T(put("f", "0123456789")); int f = open("f", O_RDWR | O_NONBLOCK);
    T(pwrite(f, "x", 1, LLONG_MAX)); T(pwrite(f, "x", 0, LLONG_MAX)); T(pread(f, b, 1, LLONG_MAX)); T(pread(f, b, 0, LLONG_MAX)); T(pread(f, b, 1, LLONG_MAX - 1)); show("f");
    T(fcntl(f, F_GETFL) & (O_NONBLOCK | O_APPEND | O_ACCMODE)); T(fcntl(f, F_SETFL, O_APPEND)); T(fcntl(f, F_GETFL) & (O_NONBLOCK | O_APPEND | O_ACCMODE));
    T(open("d", O_CREAT | O_DIRECTORY | O_RDWR, 0755)); T(open("f", O_CREAT | O_DIRECTORY, 0755)); T(access("d", F_OK)); T(fcntl(f, F_SETFL, 0)); T(losses(f)); T(close(f));
}

int main(int argc, char **argv)
{
    static const struct { const char *name; void (*run)(void); } all[] = {
        { "names", names }, { "links", links }, { "contents", contents }, { "attributes", attributes }, { "locks", locks }, { "maps", maps }, { "edges", edges } };
    if (chdir(argv[1])) return 9;
    umask(022);
    for (int i = 0; i < 7; i++)
    {
        printf("-- %s\n", all[i].name);
        if (mkdir(all[i].name, 0755) || chdir(all[i].name)) return 8;
        all[i].run();
        umask(022);
        if (chdir(argv[1])) return 7;
    }
    return 0;
}
