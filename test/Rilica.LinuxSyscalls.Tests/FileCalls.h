#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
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
        E(EPERM) E(ENOENT) E(ESRCH) E(EINTR) E(E2BIG) E(ENOEXEC) E(EBADF) E(ECHILD) E(EAGAIN) E(EACCES) E(EBUSY) E(EEXIST) E(EXDEV) E(ENODEV) E(ENOTDIR) E(EISDIR) E(EINVAL) E(ENOTTY) E(ETXTBSY)
        E(EFBIG) E(EIO) E(ENOSPC) E(ESPIPE) E(EROFS) E(ENAMETOOLONG) E(ENOSYS) E(ENOTEMPTY) E(ELOOP) E(EOVERFLOW) E(EOPNOTSUPP) E(ECONNREFUSED) E(EADDRINUSE) E(ENXIO)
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
