#include "FileCalls.h"
#include <time.h>
#include <utime.h>

/* What the lower layers have: the argument is which of them this makes, of which the second covers the first */
static void prepare(int layer)
{
    mkdir("tree", 0755); mkdir("tree/deep", 0750); mkdir("both", 0755);
    if (layer == 1)
    {
        put("file", "of the first"); put("under", "under a directory"); put("read", "read"); put("append", "one,"); put("empty", "not empty"); put("short", "shortened"); put("gone", "gone"); put("locked", "");
        mkdir("dated", 0755); put("dated/file", "in it"); symlink("file", "dated/link");
        put("one", "of two names"); link("one", "two"); symlink("tree/deep/leaf", "link"); symlink("nothing", "lost");
        put("tree/leaf", "leaf"); put("tree/deep/leaf", "deep leaf"); put("both/first", "1"); put("both/same", "of the first"); put("both/x", "x");
        mkdir("covered", 0755); put("covered/x", "x"); mkdir("moves", 0755); put("moves/x", "x"); mkdir("full", 0755); put("full/x", "x"); mkdir("bare", 0700); mkdir("again", 0755); put("again/old", "old"); mkdir("onto", 0755); put("onto/old", "old");
        chmod("read", 0440); chmod("file", 0664);
        int f = open("large", O_CREAT | O_WRONLY, 0644);
        for (int i = 0; i < 100000; i++) write(f, &i, 4);
        ftruncate(f, 5000000); pwrite(f, "end", 3, 4999997); close(f);
        struct timespec times[2] = { { 1000000000, 1 }, { 1100000000, 500 } };
        utimensat(AT_FDCWD, "file", times, 0); utimensat(AT_FDCWD, "tree/deep", times, 0);
        utimensat(AT_FDCWD, "dated/link", times, AT_SYMLINK_NOFOLLOW); utimensat(AT_FDCWD, "dated", times, 0);
    }
    else
    {
        mkdir("under", 0755); put("under/new", "in the second"); put("covered", "a file covers a directory"); put("both/second", "2"); put("both/same", "of the second"); put("only", "of the second");
    }
}

static long number(const char *path)
{
    struct stat s;
    return lstat(path, &s) ? 0 : s.st_ino;
}

static long changed(const char *path)
{
    struct stat s;
    return stat(path, &s) ? -1 : s.st_mtime;
}

static void walk(const char *path, int depth)
{
    struct dirent **names;
    int n = scandir(path, &names, NULL, alphasort);
    for (int i = 0; i < n; i++)
    {
        char each[PATH_MAX], target[100] = "";
        struct stat s;
        if (!strcmp(names[i]->d_name, ".") || !strcmp(names[i]->d_name, "..")) continue;
        snprintf(each, sizeof each, "%s/%s", path, names[i]->d_name);
        lstat(each, &s);
        if (S_ISLNK(s.st_mode)) readlink(each, target, 99);
        printf("%*s%s %o %s\n", depth * 2, "", names[i]->d_name, s.st_mode, S_ISLNK(s.st_mode) ? target : S_ISDIR(s.st_mode) ? "" : s.st_size > 100 ? "(large)" : get(each));
        if (S_ISDIR(s.st_mode)) walk(each, depth + 1);
    }
}

static void files(void)
{
    char b[100] = "";
    struct stat before, after;
    puts(get("file")); puts(get("covered")); puts(get("both/same")); puts(get("under/new")); puts(get("only")); puts(get("link")); T(access("under/x", F_OK)); T(access("covered/x", F_OK));
    list("."); list("both"); list("under"); show("file"); show("read"); show("one"); show("link"); show("both"); show("tree/deep"); show("bare");

    /* what is changed has the same number, mode and times as before */
    long n = number("file"), d = number("tree/deep"), t = number("tree");
    int r = open("file", O_RDONLY), w;
    T(changed("file")); T(fstat(r, &before)); T(read(r, b, 3)); puts(b);
    w = open("file", O_RDWR); T(w >= 0); T(changed("file")); T(number("file") == n); T(fstat(w, &after)); T(before.st_ino == after.st_ino && before.st_dev == after.st_dev && before.st_mode == after.st_mode); T(after.st_mtim.tv_nsec);
    T(pwrite(w, "OF", 2, 0)); T(pread(r, b, 12, 0)); puts(b); T(read(r, b, 100)); T(fchmod(r, 0600)); show("file"); T(ftruncate(w, 4)); T(fstat(r, &after)); T(after.st_size); T(after.st_ino == n); T(close(w)); T(close(r)); puts(get("file"));
    T(put("tree/deep/new", "new")); T(number("tree/deep") == d); T(number("tree") == t); list("tree/deep"); puts(get("tree/deep/leaf")); show("tree/deep");

    /* a directory is not changed by what is copied into it, and a link keeps its time */
    r = open("dated/file", O_RDWR); T(changed("dated")); T(close(r)); T(rename("dated/link", "dated/moved")); T(changed("dated") > 1200000000); T(lstat("dated/moved", &after)); T(after.st_mtime);
    umask(0); T(mkdir("dated/open", 0777)); show("dated/open"); T(close(open("dated/all", O_CREAT | O_WRONLY, 0666))); show("dated/all"); umask(022);

    /* what is only read is left as it is, until its mode is changed by the descriptor */
    r = open("read", O_RDONLY); T(fchmod(r, 0604)); show("read"); T(read(r, b, 4)); T(close(r)); T(chmod("under/new", 0600)); show("under/new"); puts(get("under/new"));
    T(changed("tree/deep/leaf") > 1200000000); struct utimbuf times = { 5, 6 }; T(utime("tree/deep/leaf", &times)); T(changed("tree/deep/leaf")); puts(get("tree/deep/leaf"));
    w = open("append", O_WRONLY | O_APPEND); T(write(w, "two", 3)); T(close(w)); puts(get("append")); w = open("empty", O_WRONLY | O_TRUNC); T(close(w)); show("empty"); T(truncate("short", 5)); puts(get("short")); T(truncate("no", 5));
    r = open("large", O_RDONLY); T(truncate("large", 4999999)); show("large"); T(pread(r, b, 100, 4999990)); puts(b + 7); int i; T(pread(r, &i, 4, 4 * 99999)); T(i); T(close(r));

    /* of two names, one is changed */
    T(is("one", "two")); T(put("one", "changed")); puts(get("two")); T(is("one", "two")); T(link("two", "three")); T(is("two", "three")); T(put("three", "of three")); puts(get("two")); puts(get("one")); show("two");

    /* a lock is on the file, whichever layer has it */
    r = open("locked", O_RDONLY); T(flock(r, LOCK_EX | LOCK_NB)); w = open("locked", O_RDWR); T(flock(w, LOCK_EX | LOCK_NB)); T(close(r)); T(flock(w, LOCK_EX | LOCK_NB)); T(close(w));

    /* pages */
    r = open("both/first", O_RDONLY); char *m = mmap(0, 4096, PROT_READ, MAP_SHARED, r, 0), *p = mmap(0, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE, r, 0); T(m[0]); p[0] = 'p'; T(close(r)); puts(get("both/first")); T(munmap(m, 4096)); T(munmap(p, 4096));
    w = open("both/first", O_RDWR); m = mmap(0, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, w, 0); m[0] = 'm'; T(close(w)); puts(get("both/first")); T(munmap(m, 4096));
}

static void names(void)
{
    char b[100] = "";
    T(open("file", O_CREAT | O_EXCL | O_WRONLY, 0644)); T(mkdir("tree", 0755)); T(mkdir("file", 0755)); T(symlink("x", "file")); T(link("only", "file"));

    /* what is taken away is gone from below too, and stays so */
    int r = open("gone", O_RDONLY); T(unlink("gone")); show("gone"); T(unlink("gone")); T(read(r, b, 4)); puts(b); struct stat s; T(fstat(r, &s)); T(s.st_nlink); T(close(r)); T(access("gone", F_OK)); T(put("gone", "back")); puts(get("gone")); T(unlink("gone")); show("gone"); list(".");
    T(unlink("tree")); T(unlink("bare")); T(rmdir("file")); T(rmdir("full")); T(rmdir("bare")); show("bare"); T(unlink("full/x")); list("full"); T(rmdir("full")); show("full"); T(mkdir("full", 0700)); list("full"); show("full");
    T(unlink("covered")); show("covered"); T(mkdir("covered", 0755)); list("covered"); T(unlink("again/old")); T(rmdir("again")); T(mkdir("again", 0755)); T(put("again/new", "new")); list("again"); T(access("again/old", F_OK));
    T(unlink("link")); T(symlink("again/new", "link")); puts(get("link")); T(unlink("lost"));

    /* a directory from below stays where it is */
    T(rename("moves", "moved")); T(rename("both", "moved")); T(rename("tree/deep", "deep")); T(mkdir("made", 0755)); T(put("made/x", "x")); T(rename("made", "moved")); list("moved"); T(rename("moved", "full")); list("full"); T(rename("full", "tree")); T(rename("full", "tree/deep"));
    T(unlink("onto/old")); T(rename("full", "onto")); list("onto"); show("full"); T(access("onto/old", F_OK)); T(rename("onto", "file")); T(rename("moves", "file")); T(rename("moves", "moves/x")); T(rename("moves", "tree"));

    /* and a file does not */
    long n = number("file"); T(rename("file", "renamed")); T(number("renamed") == n); show("file"); puts(get("renamed")); T(rename("only", "both/same")); puts(get("both/same")); show("only"); T(rename("both/same", "tree/leaf")); puts(get("tree/leaf")); T(rename("both/x", "both")); T(rename("both/x", "both/first")); list("both");
    T(renameat2(AT_FDCWD, "short", AT_FDCWD, "empty", RENAME_NOREPLACE)); T(renameat2(AT_FDCWD, "short", AT_FDCWD, "gone", RENAME_NOREPLACE)); puts(get("gone")); T(link("read", "tree/read")); T(is("read", "tree/read")); T(rename("one", "two")); puts(get("two")); T(rename("lost", "x"));
    list("."); T(chdir("both")); T(put("here", "here")); T(chdir("..")); list("both"); T(rename(".", "x"));
}

int main(int argc, char **argv)
{
    if (chdir(argv[1])) return 1;
    umask(022);
    if (*argv[2] == 'p') { prepare(atoi(argv[3])); return 0; }
    if (*argv[2] == 'f') { puts("-- files"); files(); }
    if (*argv[2] == 'n') { puts("-- names"); names(); }
    puts("-- all"); walk(".", 0);
    return 0;
}
