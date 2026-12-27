namespace Rilica.TestSupport;

/// <summary>
/// C programs that start other programs of the system's, and what each writes when it is built for the system itself: a
/// run of it here writes the same. (They were run on Linux on x64, by glibc.) None of them sends a signal to a process that it has not started.
/// </summary>
public static class ProcessPrograms
{
    /// <summary>What <see cref="Commands"/> reads.</summary>
    public const string InputOfCommands = "typed\nrest\n";

    /// <summary>Commands of the shell (<c>system</c>, <c>popen</c>), and what they have in common with the program.</summary>
    public const string Commands =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <signal.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <sys/wait.h>
        #include <unistd.h>

        static void say(const char *what, long value) { printf("%s %ld\n", what, value); fflush(stdout); }

        int main(void)
        {
            say("shell", system(NULL) != 0);
            say("exit", system("echo from the shell; exit 3"));
            say("signal", system("kill -TERM $$") & 0x7f);
            say("error", system("echo told >&2"));

            /* What is typed to end the command does not end the program that waits for it */
            say("interrupted", system("kill -INT $PPID; kill -QUIT $PPID; sleep 0.1"));

            /* The standard input is the same one, and at the same place */
            system("read line; echo \"got $line\"");
            char rest[100] = "";
            say("rest", read(0, rest, sizeof rest - 1));
            fputs(rest, stdout);

            char line[100];
            FILE *one = popen("echo first; echo second; exit 5", "r"), *other = popen("cat; echo end", "w");
            while (fgets(line, sizeof line, one)) printf("read %s", line);
            fflush(stdout);
            fputs("written\n", other);
            say("pclose", pclose(one));
            say("pclose", pclose(other));

            FILE *many = popen("i=0; while [ $i -lt 20000 ]; do echo 0123456789; i=$((i+1)); done", "r");
            long count = 0;
            for (int c; (c = getc(many)) != EOF;) count += c == '\n' ? 1 : 0;
            say("lines", count);
            pclose(many);

            /* What the process has, others have too: its variables, its directory, its mask for new files, its number */
            setenv("MINE", "a b", 1);
            system("echo \"$MINE\"");
            mkdir("inner", 0755);
            chdir("inner");
            system("basename \"$PWD\"; basename \"$(pwd -P)\"");
            chdir("..");
            umask(027);
            system("umask; : > made");
            struct stat status;
            stat("made", &status);
            say("mode", status.st_mode & 0777);
            close(open("own", O_CREAT | O_WRONLY, 0666));
            stat("own", &status);
            say("mode", status.st_mode & 0777);
            snprintf(line, sizeof line, "[ $PPID = %d ] && echo parent", getpid());
            system(line);
            say("getppid", getppid() > 0);

            /* A file has one place for all that have it open */
            int file = open("shared", O_CREAT | O_TRUNC | O_RDWR, 0666);
            fcntl(file, F_SETFD, 0);
            write(file, "1\n", 2);
            snprintf(line, sizeof line, "echo 2 >&%d", file);
            system(line);
            write(file, "3\n", 2);
            system("tr '\\n' ' ' < shared; echo");
            lseek(file, 0, SEEK_SET);
            snprintf(line, sizeof line, "read x <&%d; echo \"x=$x\"", file);
            system(line);
            say("place", lseek(file, 0, SEEK_CUR));

            /* What is not to be handed on is not */
            fcntl(file, F_SETFD, FD_CLOEXEC);
            snprintf(line, sizeof line, "( : <&%d ) 2>/dev/null && echo given || echo kept", file);
            system(line);
            close(0);
            system("( : 5<&0 ) 2>/dev/null && echo open || echo closed");
            return 0;
        }
        """;

    /// <summary>What <see cref="Commands"/> writes.</summary>
    public const string OutputOfCommands =
        """
        shell 1
        from the shell
        exit 768
        signal 15
        error 0
        interrupted 0
        got typed
        rest 5
        rest
        read first
        read second
        pclose 1280
        written
        end
        pclose 0
        lines 20000
        a b
        inner
        inner
        0027
        mode 416
        mode 416
        parent
        getppid 1
        1 2 3 
        x=1
        place 2
        kept
        closed
        """;

    /// <summary>Programs that are to begin with other descriptors, in another directory, with other signals (<c>posix_spawn</c>).</summary>
    public const string Attributes =
        """
        #define _GNU_SOURCE
        #include <dirent.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <signal.h>
        #include <spawn.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <sys/wait.h>
        #include <unistd.h>

        extern char **environ;
        static posix_spawn_file_actions_t actions;
        static posix_spawnattr_t attributes;

        static void begin(void)
        {
            posix_spawn_file_actions_destroy(&actions);
            posix_spawn_file_actions_init(&actions);
            posix_spawnattr_init(&attributes);
        }

        static int end(pid_t process)
        {
            int status;
            if (process <= 1) abort();
            if (waitpid(process, &status, 0) != process) return -1;
            return WIFEXITED(status) ? WEXITSTATUS(status) : 1000 + WTERMSIG(status);
        }

        static void run(const char *name, const char *script)
        {
            char *arguments[] = { "sh", "-c", (char *)script, "zero", 0 };
            pid_t process = -5;
            printf("%s: ", name);
            fflush(stdout);
            int error = posix_spawn(&process, "/bin/sh", &actions, &attributes, arguments, environ);
            int code = error ? 0 : end(process);
            printf("%d %d\n", error, error ? process : code);
            fflush(stdout);
            begin();
        }

        static int made(const char *path, const char *text, int mode)
        {
            int file = open(path, O_CREAT | O_TRUNC | O_RDWR | O_CLOEXEC, 0644);
            write(file, text, strlen(text));
            lseek(file, 0, SEEK_SET);
            fchmod(file, mode);
            return file;
        }

        int main(void)
        {
            begin();
            mkdir("inner", 0755);

            /* Two descriptors each in the other's place, neither of which others have by itself */
            int a = made("a", "of a\n", 0644), b = made("b", "of b\n", 0644);
            posix_spawn_file_actions_adddup2(&actions, a, 20);
            posix_spawn_file_actions_adddup2(&actions, b, a);
            posix_spawn_file_actions_adddup2(&actions, 20, b);
            posix_spawn_file_actions_addclose(&actions, 20);
            char script[200];
            snprintf(script, sizeof script, "cat <&%d; cat <&%d; ( : <&20 ) 2>/dev/null || echo closed", a, b);
            run("swapped", script);

            /* One that stays where it is, and one that would have been handed on */
            lseek(a, 0, SEEK_SET);
            posix_spawn_file_actions_adddup2(&actions, a, a);
            snprintf(script, sizeof script, "cat <&%d; ( : <&%d ) 2>/dev/null || echo closed", a, b);
            run("itself", script);
            fcntl(b, F_SETFD, 0);
            posix_spawn_file_actions_addclose(&actions, b);
            snprintf(script, sizeof script, "( : <&%d ) 2>/dev/null || echo closed", b);
            run("closed", script);
            posix_spawn_file_actions_addclose(&actions, 1);
            run("no output", "echo lost 2>/dev/null");

            /* Files, by paths from the directory that the program is in by then */
            posix_spawn_file_actions_addopen(&actions, 1, "out", O_CREAT | O_WRONLY | O_TRUNC, 0600);
            posix_spawn_file_actions_adddup2(&actions, 1, 2);
            run("to a file", "echo one; echo two >&2");
            posix_spawn_file_actions_addchdir_np(&actions, "inner");
            posix_spawn_file_actions_addopen(&actions, 0, "../out", O_RDONLY, 0);
            posix_spawn_file_actions_addopen(&actions, 1, "out", O_CREAT | O_WRONLY | O_APPEND, 0644);
            run("elsewhere", "basename \"$PWD\"; cat");
            system("cat inner/out");
            int directory = open("inner", O_RDONLY | O_DIRECTORY | O_CLOEXEC);
            posix_spawn_file_actions_addfchdir_np(&actions, directory);
            run("by descriptor", "ls");

            /* What goes wrong starts nothing */
            posix_spawn_file_actions_adddup2(&actions, 77, 1);
            run("no such descriptor", "echo no");
            posix_spawn_file_actions_addopen(&actions, 1, "nowhere/out", O_CREAT | O_WRONLY, 0644);
            run("no such file", "echo no");
            posix_spawn_file_actions_addchdir_np(&actions, "nowhere");
            run("no such directory", "echo no");
            posix_spawn_file_actions_addfchdir_np(&actions, a);
            run("no directory", "echo no");
            char *none[] = { "none", 0 };
            pid_t process = -5;
            printf("%d %d\n", posix_spawn(&process, "nowhere", 0, 0, none, environ), process);
            printf("%d %d\n", posix_spawn(&process, "inner", 0, 0, none, environ), process);
            printf("%d %d\n", posix_spawn(&process, "a", 0, 0, none, environ), process);
            printf("%d %d\n", posix_spawn(&process, "a/b", 0, 0, none, environ), process);
            printf("%d %d\n", posix_spawnp(&process, "nowhere-at-all", 0, 0, none, environ), process);
            printf("%d", waitpid(-1, 0, 0));
            printf(" %d\n", errno);
            fflush(stdout);

            /* By name, in the directories that the program says */
            mkdir("bin", 0755);
            mkdir("bin/late", 0755);
            close(made("bin/mine", "no program\n", 0644));
            close(made("bin/late/mine", "#!/bin/sh\necho \"$0 $# $1 $2 $A\"\n", 0755));
            setenv("PATH", "nowhere:a:bin:bin/late:/usr/bin:/bin", 1);
            char *arguments[] = { "zeroth", "one \" two", "\303\244", 0 }, *variables[] = { "A=b c", 0 };
            int error = posix_spawnp(&process, "mine", 0, 0, arguments, variables), code = end(process);
            printf("%d %d\n", error, code);
            setenv("PATH", "bin", 1);
            printf("%d\n", posix_spawnp(&process, "mine", 0, 0, arguments, variables));
            setenv("PATH", "/usr/bin:/bin", 1);
            fflush(stdout);

            /* Its group, its session, its signals */
            begin();
            posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETPGROUP);
            char *sleeps[] = { "sleep", "100", 0 };
            printf("%d", posix_spawnp(&process, "sleep", 0, &attributes, sleeps, environ));
            printf(" %d %d", getpgid(process) == process, getpgid(getppid()) != getpgid(process));
            printf(" %d", kill(-process, 0));
            printf(" %d", kill(-process, SIGTERM));
            printf(" %d\n", end(process));
            posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETSID);
            printf("%d", posix_spawnp(&process, "sleep", 0, &attributes, sleeps, environ));
            printf(" %d %d", getsid(process) == process, getsid(0) != getsid(process));
            printf(" %d", kill(-process, SIGKILL));
            printf(" %d\n", end(process));
            fflush(stdout);

            sigset_t set;
            sigemptyset(&set);
            sigaddset(&set, SIGTERM);
            sigaddset(&set, SIGUSR1);
            begin();
            posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETSIGMASK);
            posix_spawnattr_setsigmask(&attributes, &set);
            run("masked", "kill -TERM $$; kill -USR1 $$; echo lives; kill -USR2 $$");
            sigset_t before;
            sigprocmask(SIG_BLOCK, &set, &before);
            run("masked as the thread", "kill -TERM $$; echo lives; kill -HUP $$");
            sigprocmask(SIG_SETMASK, &before, 0);
            run("not masked", "kill -USR1 $$; echo no");
            signal(SIGTERM, SIG_IGN);
            signal(SIGUSR1, SIG_IGN);
            run("ignored", "kill -TERM $$; kill -USR1 $$; echo lives");
            posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETSIGDEF);
            posix_spawnattr_setsigdefault(&attributes, &set);
            run("not ignored", "kill -TERM $$; echo no");
            signal(SIGTERM, SIG_DFL);
            run("no more ignored", "kill -TERM $$; echo no");

            /* The signal of a pipe that nobody reads */
            int ends[2];
            pipe2(ends, O_CLOEXEC);
            posix_spawn_file_actions_adddup2(&actions, ends[1], 1);
            char *writes[] = { "sh", "-c", "while echo y; do :; done 2>/dev/null; exit 9", 0 };
            posix_spawn(&process, "/bin/sh", &actions, 0, writes, environ);
            close(ends[0]);
            printf("%d\n", end(process));
            signal(SIGPIPE, SIG_IGN);
            posix_spawn(&process, "/bin/sh", &actions, 0, writes, environ);
            close(ends[1]);
            printf("%d\n", end(process));
            return 0;
        }
        """;

    /// <summary>What <see cref="Attributes"/> writes.</summary>
    public const string OutputOfAttributes =
        """
        swapped: of b
        of a
        closed
        0 0
        itself: of a
        closed
        0 0
        closed: closed
        0 0
        no output: 0 1
        to a file: 0 0
        elsewhere: 0 0
        inner
        one
        two
        by descriptor: out
        0 0
        no such descriptor: 9 -5
        no such file: 2 -5
        no such directory: 2 -5
        no directory: 20 -5
        2 -5
        13 -5
        13 -5
        20 -5
        2 -5
        -1 10
        bin/late/mine 2 one " two ä b c
        0 0
        13
        0 1 1 0 0 1015
        0 1 1 0 1009
        masked: lives
        0 1012
        masked as the thread: lives
        0 1001
        not masked: 0 1010
        ignored: lives
        0 0
        not ignored: 0 1015
        no more ignored: 0 1015
        1013
        9
        """;

    /// <summary>What a program is told of those that it has started, and signals to them.</summary>
    public const string Waits =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <signal.h>
        #include <spawn.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/resource.h>
        #include <sys/wait.h>
        #include <unistd.h>

        extern char **environ;

        static pid_t start(const char *script)
        {
            char *arguments[] = { "sh", "-c", (char *)script, 0 };
            pid_t process;
            if (posix_spawn(&process, "/bin/sh", 0, 0, arguments, environ) != 0 || process <= 1) abort();
            return process;
        }

        #define say(what, result, status) do { long result_ = (result); printf("%s %ld %x\n", what, result_, (int)(status)); fflush(stdout); } while (0)

        int main(void)
        {
            int status = 0x55, gate[2];
            errno = 0;
            say("none", wait(&status), status);
            say("errno", errno, 0);

            /* One that lives until it is told to end */
            pipe(gate);
            fcntl(gate[1], F_SETFD, FD_CLOEXEC);
            char script[100];
            snprintf(script, sizeof script, "read x <&%d; exit 7", gate[0]);
            pid_t child = start(script);
            status = 0x55;
            say("lives", waitpid(child, &status, WNOHANG), status);
            say("lives", waitpid(-1, &status, WNOHANG), status);
            say("lives", waitpid(0, &status, WNOHANG), status);
            siginfo_t info;
            memset(&info, 0x11, sizeof info);
            say("waitid", waitid(P_ALL, 0, &info, WEXITED | WNOHANG), info.si_pid);
            say("kill 0", kill(child, 0), 0);

            /* Neither is it of the group 1, nor a thread, and to ask for these changes nothing for it */
            errno = 0;
            say("group 1", getpgrp() == 1 ? -1 : waitid(P_PGID, 1, &info, WEXITED | WNOHANG), getpgrp() == 1 ? ECHILD : errno);
            errno = 0;
            say("clone", waitpid(-1, &status, __WCLONE | WNOHANG), errno);
            write(gate[1], "x\n", 2);

            /* What became of it is told as often as it is asked for, until it is taken */
            for (int i = 0; i < 2; i++)
            {
                memset(&info, 0x11, sizeof info);
                say("waitid", waitid(P_PID, child, &info, WEXITED | WNOWAIT), info.si_status);
                printf("%d %d %d %d\n", info.si_signo == SIGCHLD, info.si_code == CLD_EXITED, info.si_pid == child, info.si_uid == getuid());
            }

            struct rusage usage = { .ru_maxrss = -1 };
            say("wait4", wait4(-1, &status, 0, &usage) == child, status);
            /* (in KB. macOS counts bytes. Linux counts what the parent has in memory, too, as its child begins in that) */
            int counts_parent = access("/proc/version", F_OK) == 0;
            printf("%d %d %d\n", usage.ru_maxrss > 100 && (counts_parent || usage.ru_maxrss < 1000000), usage.ru_utime.tv_sec, usage.ru_utime.tv_usec >= 0 && usage.ru_utime.tv_usec < 1000000);
            say("over", waitpid(child, &status, 0), errno);
            say("over", kill(child, 0), errno);
            say("bad", waitpid(-1, &status, 0x40), errno);
            say("bad", waitid(P_ALL, 0, &info, WNOHANG), errno);
            say("bad", kill(child, 65), errno);

            /* Stopped, and going on */
            child = start("while :; do sleep 1; done");
            say("stop", kill(child, SIGSTOP), 0);
            say("stopped", waitpid(child, &status, WUNTRACED) == child, status);
            printf("%d %d\n", WIFSTOPPED(status), WSTOPSIG(status) == SIGSTOP);
            say("stopped", waitpid(child, &status, WNOHANG), 0);
            say("continue", kill(child, SIGCONT), 0);
            say("continued", waitpid(child, &status, WCONTINUED) == child, status);
            printf("%d\n", WIFCONTINUED(status));
            say("end", kill(child, SIGUSR1), 0);
            say("waitid", waitid(P_PID, child, &info, WEXITED), info.si_status);
            printf("%d\n", info.si_code == CLD_KILLED);

            /* Several, each once */
            pid_t children[8];
            int sum = 0;
            for (int i = 0; i < 8; i++)
            {
                snprintf(script, sizeof script, "exit %d", 1 << i);
                children[i] = start(script);
            }

            say("one", waitpid(children[5], &status, 0) == children[5], WEXITSTATUS(status));
            for (int i = 0; i < 7; i++) if (wait(&status) > 0) sum += WEXITSTATUS(status);
            say("sum", sum, 0);
            say("none", wait(&status), errno);

            /* Those of the program's group are sent what it sends to all of them */
            snprintf(script, sizeof script, "trap 'exit 3' TERM; echo ready >&%d; while :; do sleep 0.05; done", gate[1]);
            fcntl(gate[1], F_SETFD, 0);
            child = start(script);
            say("ready", read(gate[0], script, 6), 0);
            signal(SIGTERM, SIG_IGN);
            say("group", getpgid(child) == getpgrp(), 0);
            say("group", kill(0, SIGTERM), 0);
            say("trapped", waitpid(child, &status, 0) == child, status);
            signal(SIGTERM, SIG_DFL);

            /* No descriptor is left behind */
            int before = dup(0);
            close(before);
            for (int i = 0; i < 100; i++) system(":");
            for (int i = 0; i < 20; i++) pclose(popen(":", "r"));
            int after = dup(0);
            say("descriptors", after - before, 0);
            return 0;
        }
        """;

    /// <summary>What <see cref="Waits"/> writes.</summary>
    public const string OutputOfWaits =
        """
        none -1 55
        errno 10 0
        lives 0 55
        lives 0 55
        lives 0 55
        waitid 0 0
        kill 0 0 0
        group 1 -1 a
        clone -1 a
        waitid 0 7
        1 1 1 1
        waitid 0 7
        1 1 1 1
        wait4 1 700
        1 0 1
        over -1 a
        over -1 3
        bad -1 16
        bad -1 16
        bad -1 3
        stop 0 0
        stopped 1 137f
        1 1
        stopped 0 0
        continue 0 0
        continued 1 ffff
        1
        end 0 0
        waitid 0 a
        1
        one 1 20
        sum 223 0
        none -1 a
        ready 6 0
        group 1 0
        group 0 0
        trapped 1 300
        descriptors 0 0
        """;

    /// <summary>Signals that come while a program waits for another one.</summary>
    public const string Signals =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <signal.h>
        #include <spawn.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <sys/time.h>
        #include <sys/wait.h>
        #include <unistd.h>

        extern char **environ;
        static volatile int count, told = -1;

        static void note(int signal)
        {
            count++;
            if (told >= 0) write(told, "\n", 1);
        }

        static void handle(int signal, int flags)
        {
            struct sigaction action = { .sa_handler = note, .sa_flags = flags };
            sigaction(signal, &action, 0);
        }

        static pid_t start(const char *script)
        {
            char *arguments[] = { "sh", "-c", (char *)script, 0 };
            pid_t process;
            if (posix_spawn(&process, "/bin/sh", 0, 0, arguments, environ) != 0 || process <= 1) abort();
            return process;
        }

        /* Again and again: on a busy machine the first can come before the wait that it is to end */
        static void ring(int microseconds)
        {
            struct itimerval time = { { 0, microseconds }, { 0, microseconds } };
            if (microseconds) count = 0;
            setitimer(ITIMER_REAL, &time, 0);
        }

        #define say(what, result, status) do { long result_ = (result); int status_ = (status); ring(0); printf("%s %ld %x %d\n", what, result_, status_, count > 0); fflush(stdout); } while (0)

        int main(void)
        {
            int status = 0x55, gate[2];
            siginfo_t info;

            /* A handler for the end of one does not have it ignored */
            handle(SIGCHLD, 0);
            for (int i = 1; i < 4; i++)
            {
                char script[] = "exit 0";
                script[5] += i;
                pid_t child = start(script);
                pid_t found;
                while ((found = waitpid(child, &status, 0)) == -1 && errno == EINTR) { }
                printf("%d %x\n", found == child, status);
            }

            signal(SIGCHLD, SIG_DFL);

            pipe(gate);
            fcntl(gate[1], F_SETFD, FD_CLOEXEC);
            char script[100];
            snprintf(script, sizeof script, "read x <&%d; exit 7", gate[0]);
            pid_t child = start(script);
            handle(SIGALRM, 0);
            ring(50000);
            errno = 0;
            say("one", waitpid(child, &status, 0), errno);

            /* What the host wakes a thread by stays the host's, whatever the program says of it */
            signal(SIGSTKFLT, SIG_IGN);
            ring(50000);
            errno = 0;
            say("any", wait(&status), errno);
            ring(50000);
            errno = 0;
            say("news", waitid(P_ALL, 0, &info, WEXITED), errno);

            /* A wait that a handler lets go on, for one that ends after the handler was called */
            int next[2];
            pipe(next);
            fcntl(next[1], F_SETFD, FD_CLOEXEC);
            snprintf(script, sizeof script, "read x <&%d; exit 3", next[0]);
            pid_t other = start(script);
            handle(SIGALRM, SA_RESTART);
            told = next[1];
            ring(50000);
            say("again", waitpid(other, &status, 0) == other, status);
            told = -1;
            write(gate[1], "x\n", 2);
            say("one", waitpid(child, &status, 0) == child, status);

            /* Nobody writes to it */
            char path[] = "/tmp/rilica-pipe-XXXXXX";
            close(mkstemp(path));
            unlink(path);
            snprintf(script, sizeof script, "mkfifo %s", path);
            system(script);
            int both = open(path, O_RDWR);
            unlink(path);
            handle(SIGALRM, 0);
            ring(50000);
            errno = 0;
            say("pipe", read(both, script, 1), errno);
            return 0;
        }
        """;

    /// <summary>What <see cref="Signals"/> writes.</summary>
    public const string OutputOfSignals =
        """
        1 100
        1 200
        1 300
        one -1 4 1
        any -1 4 1
        news -1 4 1
        again 1 300 1
        one 1 700 1
        pipe -1 4 1
        """;
}
