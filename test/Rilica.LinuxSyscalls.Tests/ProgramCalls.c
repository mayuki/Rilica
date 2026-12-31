/* Starts programs, and tells what becomes of them. It is both: as "tool" it does what its first argument says.
   It is run in an empty directory, in which it finds itself as "bin/tool". */
#include "FileCalls.h"
#include <pthread.h>
#include <signal.h>
#include <spawn.h>
#include <sys/wait.h>

extern char **environ;

/* ---- What is started ---- */

static void *leave(void *code) { exit((int)(long)code); }

static long number(const char *text) { return strtol(text, NULL, 10); }

static int lock(int f, int command, int type, int start, int length)
{
    struct flock l = { .l_type = type, .l_whence = SEEK_SET, .l_start = start, .l_len = length };
    return fcntl(f, command, &l);
}

static int tool(int count, char **words)
{
    char text[300];
    const char *what = count > 1 ? words[1] : "";
    if (!strcmp(what, "exit")) return number(words[2]);
    if (!strcmp(what, "signal")) return raise(number(words[2]));
    if (!strcmp(what, "thread"))
    {
        pthread_t t;
        pthread_create(&t, NULL, leave, (void *)number(words[2]));
        for (;;) pause();
    }

    if (!strcmp(what, "wrong")) return *(volatile int *)NULL;
    if (!strcmp(what, "say"))
    {
        printf("%s\n", words[2]);
        return 0;
    }

    if (!strcmp(what, "copy"))
    {
        for (int n; (n = read(0, text, sizeof text)) > 0;) write(1, text, n);
        return 0;
    }

    if (!strcmp(what, "read"))
    {
        int n = read(number(words[2]), text, number(words[3]));
        printf("read %d: %.*s\n", n, n < 0 ? 0 : n, text);
        return 0;
    }

    /* tells that it is there, and ends as its input does */
    if (!strcmp(what, "stay"))
    {
        write(1, "x", 1);
        while (read(0, text, 1) > 0);
        return 7;
    }

    if (!strcmp(what, "has"))
    {
        printf("has");
        for (int i = 0; i < 20; i++) if (fcntl(i, F_GETFD) >= 0) printf(" %d", i);
        printf("\n");
        return 0;
    }

    if (!strcmp(what, "signals"))
    {
        sigset_t mask;
        struct sigaction action;
        sigprocmask(SIG_BLOCK, NULL, &mask);
        printf("blocks");
        for (int i = 1; i < 32; i++) if (sigismember(&mask, i)) printf(" %d", i);
        printf(", ignores");
        for (int i = 1; i < 32; i++) if (i != SIGPIPE && !sigaction(i, NULL, &action) && action.sa_handler == SIG_IGN) printf(" %d", i);
        printf("\n");
        return 0;
    }

    if (!strcmp(what, "numbers"))
    {
        printf("parent %s, group %s, session %s\n", getppid() == number(words[2]) ? "same" : "another",
            getpgrp() == getpid() ? "own" : getpgrp() == getpgid(getppid()) ? "of the parent" : "another",
            getsid(0) == getpid() ? "own" : getsid(0) == getsid(getppid()) ? "of the parent" : "another");
        return getpid() == number(words[2]);
    }

    if (!strcmp(what, "place"))
    {
        mode_t mask = umask(0);
        printf("in %s, mask %o\n", strrchr(getcwd(text, sizeof text), '/'), mask);
        return 0;
    }

    /* "lock", a descriptor or the name of a file, and who may have it locked */
    if (!strcmp(what, "lock"))
    {
        struct flock l = { .l_type = F_WRLCK, .l_whence = SEEK_SET };
        int f = words[2][0] < 'a' ? number(words[2]) : open(words[2], O_RDWR);
        fcntl(f, F_GETLK, &l);
        printf("locked by %s from %d for %d\n", l.l_type == F_UNLCK ? "nobody" : l.l_pid == number(words[3]) ? "the parent" : "another", (int)l.l_start, (int)l.l_len);
        T(lock(f, F_SETLK, F_WRLCK, 0, 10));
        T(lock(f, F_SETLK, F_RDLCK, 5, 10));
        T(lock(f, F_SETLK, F_WRLCK, 20, 10));
        T(flock(f, LOCK_EX | LOCK_NB));
        fflush(stdout);
        write(1, "x", 1);
        while (read(0, text, 1) > 0);
        return 0;
    }

    /* what it starts goes on when it has ended */
    if (!strcmp(what, "start"))
    {
        pid_t child;
        int status;
        sprintf(text, "%d", getpid());
        char *arguments[] = { "tool", words[2], !strcmp(words[2], "numbers") ? text : words[3], NULL };
        errno = posix_spawn(&child, getenv("TOOL"), NULL, NULL, arguments, environ);
        if (errno) printf("start: %s\n", error());
        waitpid(child, &status, 0);
        return WEXITSTATUS(status);
    }

    printf("%d words", count);
    for (int i = 0; i < count; i++) printf(" [%s]", strstr(words[i], "/bin/") ? strrchr(words[i], '/') : words[i]);
    printf(" A=%s\n", getenv("A") ? getenv("A") : "(none)");
    return 0;
}

/* ---- What starts it ---- */

static char tool_path[PATH_MAX];
static volatile sig_atomic_t taken, taken_code, taken_status, taken_process;

static void take(int signal, siginfo_t *info, void *context)
{
    int before = errno;
    taken++;
    taken_code = info->si_code, taken_status = info->si_status, taken_process = info->si_pid;
    errno = before;
}

static void on(int signal, int flags)
{
    struct sigaction action = { .sa_sigaction = take, .sa_flags = SA_SIGINFO | flags };
    sigaction(signal, &action, NULL);
    taken = 0;
}

static pid_t child;

static int start_all(const char *path, posix_spawn_file_actions_t *actions, posix_spawnattr_t *attributes, char **words)
{
    fflush(stdout);
    errno = posix_spawn(&child, path, actions, attributes, words, environ);
    return errno ? -1 : 0;
}

#define WORDS(...) (char *[]){ "tool", ##__VA_ARGS__, NULL }
#define START(...) start_all(tool_path, NULL, NULL, WORDS(__VA_ARGS__))
#define START_WITH(actions, attributes, ...) start_all(tool_path, actions, attributes, WORDS(__VA_ARGS__))

static const char *ended(int status)
{
    static char text[50];
    if (WIFEXITED(status)) sprintf(text, "exit %d", WEXITSTATUS(status));
    else if (WIFSIGNALED(status)) sprintf(text, "signal %d", WTERMSIG(status));
    else sprintf(text, "%x", status);
    return text;
}

static void wait_for(const char *name)
{
    int status = 0;
    errno = 0;
    pid_t found = waitpid(child, &status, 0);
    printf("%s: %s\n", name, found < 0 ? error() : found != child ? "another one" : ended(status));
}

#define RUN(...) do { T(START(__VA_ARGS__)); wait_for(#__VA_ARGS__); } while (0)

/* One that stays until "input" is closed, and is there when this returns */
static int input[2], output[2];

static void begin(posix_spawnattr_t *attributes, char **words)
{
    char text[2000];
    int n;
    posix_spawn_file_actions_t actions;
    pipe2(input, O_CLOEXEC), pipe2(output, O_CLOEXEC);
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_adddup2(&actions, input[0], 0);
    posix_spawn_file_actions_adddup2(&actions, output[1], 1);
    if (start_all(tool_path, &actions, attributes, words)) printf("begin: %s\n", error());
    posix_spawn_file_actions_destroy(&actions);
    close(input[0]), close(output[1]);

    /* (it says "x" when it is ready, after what else it says) */
    while ((n = read(output[0], text, sizeof text)) > 0)
    {
        if (text[n - 1] == 'x') { printf("%.*s", n - 1, text); break; }
        printf("%.*s", n, text);
    }

    close(output[0]);
}

static void script(const char *name, const char *text, int mode)
{
    char all[PATH_MAX + 100];
    sprintf(all, text, tool_path);
    put(name, all);
    chmod(name, mode);
}

int main(int count, char **words)
{
    char path[PATH_MAX], own[20], text[100];
    int status, f;
    siginfo_t news;
    posix_spawn_file_actions_t actions;
    posix_spawnattr_t attributes;
    sigset_t set, before;
    if (count == 0 || !strcmp(strrchr(words[0], '/') ? strrchr(words[0], '/') + 1 : words[0], "tool")) return tool(count, words);

    setvbuf(stdout, NULL, _IOFBF, 1 << 16);
    chdir(words[1]);
    getcwd(path, sizeof path);
    sprintf(tool_path, "%s/bin/tool", path);
    sprintf(own, "%d", getpid());
    setenv("TOOL", tool_path, 1);
    umask(022);

    puts("-- ends");
    RUN("exit", "0");
    RUN("exit", "300");
    RUN("signal", "15");
    RUN("signal", "6");
    RUN("signal", "17");
    RUN("thread", "5");
    wait_for("nobody");
    T(waitpid(-1, &status, WNOHANG));
    T(wait(NULL));

    puts("-- words");
    setenv("A", "b c", 1);
    RUN("one", "", "two words");
    char *none[] = { NULL };
    T(start_all(tool_path, NULL, NULL, WORDS()));
    wait_for("no words");
    errno = posix_spawn(&child, tool_path, NULL, NULL, WORDS("x"), none);
    wait_for("no variables");

    puts("-- where it is");
    T(start_all("bin/none", NULL, NULL, WORDS()));
    T(start_all("none/tool", NULL, NULL, WORDS()));
    T(start_all("bin/tool/x", NULL, NULL, WORDS()));
    T(start_all("bin/tool/", NULL, NULL, WORDS()));
    T(start_all("bin", NULL, NULL, WORDS()));
    T(start_all("", NULL, NULL, WORDS()));
    T(start_all("bin/../bin/./tool", NULL, NULL, WORDS("exit", "1")));
    wait_for("a way round");
    T(symlink("bin/tool", "link"));
    T(start_all("link", NULL, NULL, WORDS("exit", "2")));
    wait_for("a link");
    T(put("text", "no program\n"));
    T(start_all("text", NULL, NULL, WORDS()));
    T(chmod("text", 0755));
    T(start_all("text", NULL, NULL, WORDS()));
    T(chmod("bin/tool", 0644));
    T(START("exit", "0"));
    T(chmod("bin/tool", 0755));
    T(link("bin/tool", "bin/other"));
    T(start_all("bin/other", NULL, NULL, WORDS("exit", "3")));
    wait_for("another name");
    T(rename("bin/other", "moved"));
    T(start_all("moved", NULL, NULL, WORDS("exit", "4")));
    wait_for("a new name");
    T(unlink("moved"));
    T(start_all("moved", NULL, NULL, WORDS()));

    puts("-- by its name");
    sprintf(text, "%s/none:%s:%s/bin", path, path, path);
    setenv("PATH", text, 1);
    errno = posix_spawnp(&child, "tool", NULL, NULL, WORDS("exit", "5"), environ);
    puts(error());
    wait_for("found");
    T(mkdir("tool", 0755));
    errno = posix_spawnp(&child, "tool", NULL, NULL, WORDS("exit", "6"), environ);
    puts(error());
    wait_for("after a directory");
    T(rmdir("tool"));
    errno = posix_spawnp(&child, "nothing", NULL, NULL, WORDS(), environ);
    puts(error());
    errno = posix_spawnp(&child, "bin/tool", NULL, NULL, WORDS("exit", "7"), environ);
    puts(error());
    wait_for("a path");

    puts("-- scripts");
    script("script", "#!%s one two  \nrest\n", 0755);
    T(start_all("script", NULL, NULL, WORDS("three")));
    wait_for("script");
    script("other", "#! ./script\n", 0755);
    T(start_all("other", NULL, NULL, WORDS("four")));
    wait_for("script of a script");
    script("lost", "#!/none/such\n", 0755);
    T(start_all("lost", NULL, NULL, WORDS()));
    script("round", "#!./round\n", 0755);
    T(start_all("round", NULL, NULL, WORDS()));
    script("empty", "#!\n", 0755);
    T(start_all("empty", NULL, NULL, WORDS()));
    T(chmod("script", 0644));
    T(start_all("script", NULL, NULL, WORDS()));
    char longer[400] = "#!./";
    memset(longer + 4, 'a', 300);
    strcpy(longer + 304, "\n");
    script("cut", longer, 0755);
    T(start_all("cut", NULL, NULL, WORDS()));

    puts("-- descriptors");
    f = open("file", O_CREAT | O_RDWR, 0644);
    T(write(f, "0123456789", 10));
    T(lseek(f, 2, SEEK_SET));
    sprintf(text, "%d", f);
    RUN("read", text, "3");
    T(lseek(f, 0, SEEK_CUR));
    T(dup2(f, 12));
    T(fcntl(f, F_SETFD, FD_CLOEXEC));
    RUN("read", text, "3");
    RUN("read", "12", "3");
    T(lseek(f, 0, SEEK_CUR));
    RUN("has");
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_addclose(&actions, 12);
    posix_spawn_file_actions_adddup2(&actions, f, 9);
    posix_spawn_file_actions_addopen(&actions, 7, "made", O_CREAT | O_WRONLY, 0666);
    posix_spawn_file_actions_adddup2(&actions, 7, 8);
    T(START_WITH(&actions, NULL, "has"));
    wait_for("has");
    posix_spawn_file_actions_addopen(&actions, 1, "made", O_WRONLY, 0);
    T(START_WITH(&actions, NULL, "say", "to a file"));
    wait_for("say");
    puts(get("made"));
    show("made");
    posix_spawn_file_actions_addopen(&actions, 1, "not/there", O_WRONLY, 0);
    T(START_WITH(&actions, NULL, "say", "nothing"));
    posix_spawn_file_actions_destroy(&actions);
    T(close(12));
    T(close(f));

    puts("-- a pipe");
    begin(NULL, WORDS("stay"));
    T(waitpid(child, &status, WNOHANG));
    T(waitpid(-1, &status, WNOHANG));
    T(kill(child, 0));
    close(input[1]);
    wait_for("stay");
    T(kill(child, 0));
    T(pipe2(input, O_CLOEXEC));
    T(pipe2(output, O_CLOEXEC));
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_adddup2(&actions, input[0], 0);
    posix_spawn_file_actions_adddup2(&actions, output[1], 1);
    T(START_WITH(&actions, NULL, "copy"));
    posix_spawn_file_actions_destroy(&actions);
    T(close(input[0]));
    T(close(output[1]));
    T(write(input[1], "through both", 12));
    T(read(output[0], text, 12));
    T(memcmp(text, "through both", 12));
    T(close(input[1]));
    T(read(output[0], text, 12));
    T(close(output[0]));
    wait_for("copy");

    puts("-- where it begins");
    T(mkdir("there", 0755));
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_addchdir_np(&actions, "there");
    umask(027);
    T(START_WITH(&actions, NULL, "place"));
    wait_for("place");
    T(start_all("../bin/tool", &actions, NULL, WORDS("place")));
    wait_for("place");
    posix_spawn_file_actions_addchdir_np(&actions, "none");
    T(START_WITH(&actions, NULL, "place"));
    posix_spawn_file_actions_destroy(&actions);
    umask(022);
    T(strcmp(getcwd(text, sizeof text), path));

    puts("-- who it is");
    RUN("numbers", own);
    posix_spawnattr_init(&attributes);
    posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETPGROUP);
    T(START_WITH(NULL, &attributes, "numbers", own));
    wait_for("a group of its own");
    posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETSID);
    T(START_WITH(NULL, &attributes, "numbers", own));
    wait_for("a session of its own");
    RUN("start", "numbers");
    RUN("start", "exit", "9");

    puts("-- its signals");
    signal(SIGUSR1, SIG_IGN);
    signal(SIGUSR2, SIG_IGN);
    on(SIGHUP, 0);
    sigemptyset(&set);
    sigaddset(&set, SIGINT);
    sigprocmask(SIG_BLOCK, &set, NULL);
    RUN("signals");
    sigaddset(&set, SIGTERM);
    posix_spawnattr_setsigmask(&attributes, &set);
    sigemptyset(&set);
    sigaddset(&set, SIGUSR1);
    posix_spawnattr_setsigdefault(&attributes, &set);
    posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETSIGMASK | POSIX_SPAWN_SETSIGDEF);
    T(START_WITH(NULL, &attributes, "signals"));
    wait_for("signals");
    sigemptyset(&set);
    sigprocmask(SIG_SETMASK, &set, NULL);
    signal(SIGUSR1, SIG_DFL);

    puts("-- signals to it");
    begin(NULL, WORDS("stay"));
    T(kill(child, SIGCHLD));
    T(kill(child, 0));
    T(kill(child, SIGTERM));
    wait_for("terminated");
    close(input[1]);
    begin(NULL, WORDS("stay"));
    T(kill(child, SIGKILL));
    T(waitid(P_PID, child, &news, WEXITED | WNOWAIT));
    printf("%d %d %d\n", news.si_signo, news.si_code, news.si_status);
    T(kill(child, 0));
    wait_for("killed");
    T(kill(child, SIGKILL));
    close(input[1]);
    posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETPGROUP);
    posix_spawnattr_setpgroup(&attributes, 0);
    begin(&attributes, WORDS("stay"));
    T(getpgid(child) == child);
    T(getpgid(0) == child);
    T(killpg(child, 0));
    T(waitpid(0, &status, WNOHANG));
    T(waitpid(-child, &status, WNOHANG));
    T(killpg(child, SIGINT));
    T(waitpid(-child, &status, 0) == child);
    puts(ended(status));
    T(killpg(child, 0));
    close(input[1]);
    T(kill(child, 1000));
    posix_spawnattr_setpgroup(&attributes, child);
    T(START_WITH(NULL, &attributes, "exit", "0"));
    posix_spawnattr_setpgroup(&attributes, 0);
    begin(&attributes, WORDS("exit", "3"));
    close(input[1]);
    pid_t leader = child;
    T(waitid(P_PID, leader, &news, WEXITED | WNOWAIT));
    posix_spawnattr_setpgroup(&attributes, leader);
    T(START_WITH(NULL, &attributes, "exit", "4"));
    T(getpgid(child) == leader);
    wait_for("in a group whose leader has ended");
    child = leader;
    wait_for("the leader");

    puts("-- what tells of its end");
    on(SIGCHLD, 0);
    RUN("exit", "3");
    printf("%d signals, %d %d, %s\n", taken, taken_code, taken_status, taken_process == child ? "the same" : "another");
    on(SIGCHLD, 0);
    RUN("signal", "15");
    printf("%d signals, %d %d, %s\n", taken, taken_code, taken_status, taken_process == child ? "the same" : "another");
    on(SIGCHLD, 0);
    sigemptyset(&set);
    sigaddset(&set, SIGCHLD);
    sigprocmask(SIG_BLOCK, &set, &before);
    begin(NULL, WORDS("stay"));
    close(input[1]);
    T(sigsuspend(&before)); // (pause would miss an end that comes before it)
    sigprocmask(SIG_SETMASK, &before, NULL);
    printf("%d signals\n", taken);
    T(waitpid(-1, &status, WNOHANG) == child);
    puts(ended(status));
    sigemptyset(&set);
    sigaddset(&set, SIGCHLD);
    sigprocmask(SIG_BLOCK, &set, NULL);
    T(START("exit", "4"));
    memset(&news, 0, sizeof news);
    T(sigwaitinfo(&set, &news));
    printf("%d %d %s\n", news.si_code, news.si_status, news.si_pid == child ? "the same" : "another");
    T(waitid(P_ALL, 0, &news, WEXITED | WNOWAIT));
    printf("%d %d %s\n", news.si_code, news.si_status, news.si_pid == child ? "the same" : "another");
    T(waitid(P_ALL, 0, &news, WSTOPPED | WNOHANG));
    printf("%d\n", news.si_pid);
    T(waitid(P_ALL, 0, &news, WEXITED));
    T(waitid(P_ALL, 0, &news, WEXITED));
    sigprocmask(SIG_UNBLOCK, &set, NULL);
    signal(SIGCHLD, SIG_IGN);
    RUN("exit", "5");
    signal(SIGCHLD, SIG_DFL);
    on(SIGALRM, 0);
    begin(NULL, WORDS("stay"));
    alarm(1);
    T(waitpid(child, &status, 0));
    printf("%d signals\n", taken);
    on(SIGALRM, SA_RESTART);
    alarm(1);
    close(input[1]);
    wait_for("stay");
    alarm(0);

    puts("-- locks");
    f = open("file", O_RDWR);
    T(lock(f, F_SETLK, F_WRLCK, 0, 4));
    T(lock(f, F_SETLK, F_RDLCK, 4, 6));
    T(flock(f, LOCK_SH));
    begin(NULL, WORDS("lock", "file", own));
    T(lock(f, F_SETLK, F_WRLCK, 20, 1));
    T(lock(f, F_SETLK, F_WRLCK, 8, 1));
    T(kill(child, SIGKILL));
    wait_for("lock");
    close(input[1]);
    T(lock(f, F_SETLK, F_WRLCK, 0, 0));
    T(lock(f, F_SETLK, F_UNLCK, 0, 0));
    T(lock(f, F_SETLK, F_RDLCK, 4, 6));

    /* by the same open file */
    sprintf(text, "%d", f);
    begin(NULL, WORDS("lock", text, own));
    T(lock(f, F_SETLK, F_UNLCK, 0, 0));
    T(lock(f, F_SETLK, F_WRLCK, 5, 1));
    T(lock(f, F_SETLK, F_WRLCK, 0, 5));
    close(input[1]);
    wait_for("lock");
    T(lock(f, F_SETLK, F_WRLCK, 0, 0));
    T(close(f));

    puts("-- many");
    int ends = 0, sum = 0;
    for (int i = 0; i < 20; i++)
    {
        sprintf(text, "%d", i);
        if (START("exit", text)) puts(error());
    }

    while (wait(&status) > 0) ends++, sum += WEXITSTATUS(status);
    printf("%d ends, %d\n", ends, sum);
    return 0;
}
