/* Puts programs in the place of others (execve), and tells what stays of what was there. It is both: as "tool" it does what its
   first argument says. It is run in an empty directory, in which it finds itself as "bin/tool". */
#include "FileCalls.h"
#include <pthread.h>
#include <signal.h>
#include <spawn.h>
#include <stdint.h>
#include <sys/epoll.h>
#include <sys/eventfd.h>
#include <sys/signalfd.h>
#include <sys/time.h>
#include <sys/wait.h>

extern char **environ;

static char *tool_path;
static int changed = 1;

#define WORDS(...) (char *[]){ "tool", ##__VA_ARGS__, NULL }
#define EXEC(...) do { execv(tool_path, WORDS(__VA_ARGS__)); printf("exec: %s\n", error()); exit(90); } while (0)

static int lock(int f, int command, int type, int start, int length)
{
    struct flock l = { .l_type = type, .l_whence = SEEK_SET, .l_start = start, .l_len = length };
    return fcntl(f, command, &l);
}

static pid_t start(char **words)
{
    pid_t child;
    fflush(stdout);
    errno = posix_spawn(&child, tool_path, NULL, NULL, words, environ);
    return errno ? -1 : child;
}

static void wait_for(const char *name, pid_t child)
{
    int status = 0;
    pid_t found = waitpid(child, &status, 0);
    if (found < 0) printf("%s: %s\n", name, error());
    else printf("%s: %s %d\n", name, WIFEXITED(status) ? "exit" : "signal", WIFEXITED(status) ? WEXITSTATUS(status) : WTERMSIG(status));
}

static void take(int signal) { changed = signal; }

static void say_signals(const char *what, const sigset_t *set)
{
    printf("%s", what);
    for (int i = 1; i < 65; i++) if (i != 32 && i != 33 && i != 34 && sigismember(set, i) == 1) printf(" %d", i);
    printf("\n");
}

/* ---- What asks for another program ---- */

static void *ask(void *name)
{
    if (name) pthread_join(*(pthread_t *)name, NULL);
    EXEC("alone");
}

static void *wait_long(void *f)
{
    char c;
    read((int)(long)f, &c, 1);
    return NULL;
}

static void *count_long(void *f)
{
    for (volatile long i = 0; ; i++) if (i % 100000 == 0) getppid();
}

static int before(const char *how, char **words)
{
    char own[20], parent[20], other[20];
    int f, both[2];
    sigset_t set;
    pthread_t t;
    sprintf(own, "%d", getpid()), sprintf(parent, "%d", getppid());

    /* with something of all that a process has */
    if (!strcmp(how, "all"))
    {
        struct itimerval time = { .it_value.tv_sec = 1000, .it_interval.tv_sec = 5 };
        f = open("file", O_CREAT | O_TRUNC | O_RDWR, 0644);
        write(f, "0123456789", 10), lseek(f, 4, SEEK_SET);
        dup2(f, 10), close(f);
        lock(10, F_SETLK, F_WRLCK, 2, 3);
        f = open("other", O_CREAT | O_RDWR | O_CLOEXEC, 0644);
        lock(f, F_SETLK, F_WRLCK, 0, 0);
        dup3(f, 11, O_CLOEXEC);
        dup2(eventfd(5, EFD_CLOEXEC), 12);
        signal(SIGUSR1, take), signal(SIGUSR2, take), signal(SIGHUP, SIG_IGN), signal(SIGCHLD, take);
        sigemptyset(&set);
        sigaddset(&set, SIGUSR1), sigaddset(&set, SIGUSR2), sigaddset(&set, SIGRTMAX);
        sigprocmask(SIG_BLOCK, &set, NULL);
        sigdelset(&set, SIGUSR1);
        dup2(signalfd(-1, &set, SFD_CLOEXEC), 13);
        kill(getpid(), SIGUSR1), pthread_kill(pthread_self(), SIGUSR2), kill(getpid(), SIGUSR2);
        sigqueue(getpid(), SIGRTMAX, (union sigval){ .sival_int = 1 }), sigqueue(getpid(), SIGRTMAX, (union sigval){ .sival_int = 2 });
        setitimer(ITIMER_REAL, &time, NULL);
        umask(031);
        mkdir("there", 0755), chdir("there");
        sprintf(other, "%d", start(WORDS("code", "8")));
        changed = 2;
        setenv("A", "left out", 1);
        char variable[PATH_MAX + 10];
        sprintf(variable, "TOOL=%s", tool_path);
        char *variables[] = { "A=given", variable, NULL };
        printf("lost, since nobody writes it");
        execve(tool_path, WORDS("after", own, parent, other), variables);
        return 91;
    }

    /* from another thread than the first one, which waits, and has others beside it that wait and compute */
    if (!strcmp(how, "thread"))
    {
        pipe(both);
        for (long i = 0; i < 3; i++) pthread_create(&t, NULL, i ? count_long : wait_long, (void *)(long)both[0]);
        pthread_create(&t, NULL, ask, NULL);
        for (;;) pause();
    }

    /* from the only one that is left */
    if (!strcmp(how, "last"))
    {
        static pthread_t first;
        first = pthread_self();
        pthread_create(&t, NULL, ask, &first);
        pthread_exit(NULL);
    }

    if (!strcmp(how, "script")) return execl("../bin/script", "script", "two words", NULL), 92;
    if (!strcmp(how, "name")) return execlp("tool", "tool", "words", "by its name", NULL), 92;
    if (!strcmp(how, "open"))
    {
        f = open(tool_path, O_RDONLY | O_CLOEXEC);
        fexecve(f, WORDS("words", "by a descriptor"), environ);
        return 92;
    }

    if (!strcmp(how, "alarm"))
    {
        struct itimerval time = { .it_value.tv_usec = 200000 };
        signal(SIGALRM, take);
        sigemptyset(&set);
        sigaddset(&set, SIGALRM);
        sigprocmask(SIG_BLOCK, &set, NULL);
        setitimer(ITIMER_REAL, &time, NULL);
        EXEC("unblock", "and wait");
    }

    if (!strcmp(how, "unblocks"))
    {
        signal(SIGTERM, take);
        sigemptyset(&set);
        sigaddset(&set, SIGTERM);
        sigprocmask(SIG_BLOCK, &set, NULL);
        raise(SIGTERM);
        EXEC("unblock");
    }

    if (!strcmp(how, "nothing")) return execv(tool_path, (char *[]){ NULL }), 92;

    /* tells by the end of a pipe that the other program has begun */
    if (!strcmp(how, "tells"))
    {
        fcntl(atoi(words[1]), F_SETFD, FD_CLOEXEC);
        EXEC("pause");
    }

    return 93;
}

/* ---- What is there then ---- */

static int after(int own, int parent, pid_t child)
{
    char text[PATH_MAX];
    struct itimerval time;
    sigset_t set;
    struct sigaction action;
    struct signalfd_siginfo news;
    uint64_t count;
    printf("process %s, parent %s, thread %s\n", getpid() == own ? "same" : "another", getppid() == parent ? "same" : "another", gettid() == getpid() ? "first" : "another");
    printf("in %s", strrchr(getcwd(text, sizeof text), '/'));
    printf(", mask %o, changed %d, A=%s, B %s\n", umask(022), changed, getenv("A"), getenv("B") ? "there" : "not there");

    sigprocmask(SIG_BLOCK, NULL, &set);
    say_signals("blocks", &set);
    sigpending(&set);
    say_signals("waiting", &set);
    sigemptyset(&set);
    for (int i = 1; i < 65; i++) if (!sigaction(i, NULL, &action) && action.sa_handler == SIG_IGN && i != SIGPIPE) sigaddset(&set, i);
    say_signals("ignores", &set);
    sigemptyset(&set);
    for (int i = 1; i < 65; i++) if (!sigaction(i, NULL, &action) && action.sa_handler != SIG_IGN && action.sa_handler != SIG_DFL) sigaddset(&set, i);
    say_signals("handles", &set);
    getitimer(ITIMER_REAL, &time);
    printf("timer %d, then %ld\n", time.it_value.tv_sec > 900 && time.it_value.tv_sec <= 1000, (long)time.it_interval.tv_sec);

    printf("has");
    for (int i = 0; i < 20; i++) if (fcntl(i, F_GETFD) >= 0) printf(" %d", i);
    printf("\n");
    T(lseek(10, 0, SEEK_CUR));
    T(read(10, text, 3));
    printf("%.3s\n", text);
    T(read(12, &count, sizeof count));
    T(count);
    for (int i = 0; i < 4; i++)
    {
        read(13, &news, sizeof news);
        printf("signal %d, %d\n", news.ssi_signo, news.ssi_int);
    }

    wait_for("what the other one has started", child);
    T(wait(NULL));
    chdir("..");
    sprintf(text, "%d", getpid());
    wait_for("locks", start(WORDS("locks", text)));
    T(lock(10, F_SETLK, F_UNLCK, 0, 0));
    wait_for("locks", start(WORDS("locks", text)));
    return 11;
}

static int tool(int count, char **words)
{
    const char *what = count > 1 ? words[1] : "";
    sigset_t set;
    pthread_t t;
    if (!strcmp(what, "before")) return before(words[2], words + 2);
    if (!strcmp(what, "after")) return after(atoi(words[2]), atoi(words[3]), atoi(words[4]));
    if (!strcmp(what, "code")) return atoi(words[2]);
    if (!strcmp(what, "pause")) for (;;) pause();
    if (!strcmp(what, "unblock"))
    {
        puts("begins");
        fflush(stdout);
        sigemptyset(&set);
        sigprocmask(SIG_SETMASK, &set, NULL);
        if (count > 2) for (;;) pause();
        return 94;
    }

    if (!strcmp(what, "alone"))
    {
        printf("alone: thread %s, changed %d\n", gettid() == getpid() ? "first" : "another", changed);
        T(pthread_create(&t, NULL, wait_long, (void *)-1));
        T(pthread_join(t, NULL));
        return 12;
    }

    if (!strcmp(what, "locks"))
    {
        for (int i = 0; i < 2; i++)
        {
            struct flock l = { .l_type = F_WRLCK, .l_whence = SEEK_SET };
            int f = open(i ? "other" : "file", O_RDWR);
            fcntl(f, F_GETLK, &l);
            printf("%s: locked by %s from %d for %d\n", i ? "other" : "file", l.l_type == F_UNLCK ? "nobody" : l.l_pid == atoi(words[2]) ? "the parent" : "another", (int)l.l_start, (int)l.l_len);
        }

        return 0;
    }

    /* one after another, each of which leaves memory behind */
    if (!strcmp(what, "chain"))
    {
        char left[20];
        memset(malloc(1 << 20), 1, 1 << 20);
        if (changed++ != 1 || !atoi(words[2])) return changed == 2 ? 13 : 95;
        sprintf(left, "%d", atoi(words[2]) - 1);
        EXEC("chain", left);
    }

    printf("%d words", count);
    for (int i = 0; i < count; i++) printf(" [%s]", strstr(words[i], "bin/") ? strrchr(words[i], '/') : words[i]);
    printf("\n");
    return 0;
}

static void script(const char *name, const char *text)
{
    char all[PATH_MAX + 100];
    sprintf(all, text, tool_path);
    put(name, all);
    chmod(name, 0755);
}

int main(int count, char **words)
{
    char path[PATH_MAX], all[3 * PATH_MAX], text[100];
    int status, both[2];
    pid_t child;
    tool_path = getenv("TOOL");
    if (!*words[0] || !strcmp(strrchr(words[0], '/') ? strrchr(words[0], '/') + 1 : words[0], "tool")) return tool(count, words);

    setvbuf(stdout, NULL, _IOFBF, 1 << 16);
    chdir(words[1]);
    getcwd(path, sizeof path);
    sprintf(all, "%s/bin/tool", path);
    setenv("TOOL", all, 1);
    tool_path = getenv("TOOL");
    umask(022);

    puts("-- where there is none");
    T(execl("bin/none", "tool", NULL));
    T(execl("none/tool", "tool", NULL));
    T(execl("bin/tool/x", "tool", NULL));
    T(execl("bin", "tool", NULL));
    T(execl("", "tool", NULL));
    T(put("text", "no program\n"));
    T(execl("text", "tool", NULL));
    T(chmod("text", 0755));
    T(execl("text", "tool", NULL));
    script("lost", "#!/none/such\n");
    T(execl("lost", "tool", NULL));
    script("round", "#!./round\n");
    T(execl("round", "tool", NULL));
    T(syscall(SYS_execveat, 99, "", WORDS(), environ, AT_EMPTY_PATH));
    setenv("PATH", path, 1);
    T(execlp("nothing", "tool", NULL));

    puts("-- what stays");
    setenv("B", "left out", 1);
    wait_for("all", start(WORDS("before", "all")));

    puts("-- threads");
    wait_for("thread", start(WORDS("before", "thread")));
    wait_for("last", start(WORDS("before", "last")));

    puts("-- by what it is found");
    script("bin/script", "#!%s one\n");
    T(chdir("bin"));
    wait_for("script", start(WORDS("before", "script")));
    T(chdir(".."));
    sprintf(all, "%s/none:%s:%s/bin", path, path, path);
    setenv("PATH", all, 1);
    wait_for("name", start(WORDS("before", "name")));
    wait_for("open", start(WORDS("before", "open")));

    puts("-- with what words");
    char *longest = malloc(1 << 17), *many[20] = { "tool" };
    memset(longest, 'a', 1 << 17), longest[(1 << 17) - 1] = 0;
    wait_for("nothing", start(WORDS("before", "nothing")));
    wait_for("long", start(WORDS("code", "9", longest)));
    for (int i = 1; i < 19; i++) many[i] = longest;
    T(execv(tool_path, many));
    T(start(many));
    T(execve(tool_path, WORDS("words"), many));
    longest[(1 << 17) - 1] = 'a', longest = realloc(longest, (1 << 17) + 1), longest[1 << 17] = 0;
    T(execv(tool_path, WORDS("code", "9", longest)));
    T(start(WORDS("code", "9", longest)));

    puts("-- signals");
    wait_for("alarm", start(WORDS("before", "alarm")));
    wait_for("unblocks", start(WORDS("before", "unblocks")));

    puts("-- to who has started it");
    pipe2(both, O_CLOEXEC);
    T(dup2(both[1], 9));
    child = start(WORDS("before", "tells", "9"));
    close(both[1]), close(9);
    T(read(both[0], text, 1));
    T(waitpid(child, &status, WNOHANG));
    T(kill(child, SIGTERM));
    wait_for("tells", child);

    puts("-- many");
    wait_for("chain", start(WORDS("chain", "100")));
    fflush(stdout);
    EXEC("words", "in the place of the first one");
}
