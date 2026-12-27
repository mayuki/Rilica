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
            signal(SIGHUP, SIG_DFL); /* (nohup has what it starts ignore it, which may be the tests) */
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
            signal(SIGUSR2, SIG_IGN); /* (not SIGUSR1, which .NET needs on macOS) */
            run("ignored", "kill -TERM $$; kill -USR2 $$; echo lives");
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
            int status = 0x55, gate[2], is_linux = access("/proc/version", F_OK) == 0;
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
            printf("%d %d %d\n", usage.ru_maxrss > 100 && (is_linux || usage.ru_maxrss < 1000000), usage.ru_utime.tv_sec, usage.ru_utime.tv_usec >= 0 && usage.ru_utime.tv_usec < 1000000);
            say("over", waitpid(child, &status, 0), errno);
            say("over", kill(child, 0), errno);
            say("bad", waitpid(-1, &status, 0x40), errno);
            say("bad", waitid(P_ALL, 0, &info, WNOHANG), errno);
            say("bad", kill(child, 65), errno);

            /* Stopped, and going on. (On macOS a wait is seldom, but now and then, never told of a child that has only just
               begun, or been stopped, when the signal comes. That is so for a program of its own as well.) */
            child = start("while :; do sleep 1; done");
            if (!is_linux) usleep(20000);
            say("stop", kill(child, SIGSTOP), 0);
            say("stopped", waitpid(child, &status, WUNTRACED) == child, status);
            printf("%d %d\n", WIFSTOPPED(status), WSTOPSIG(status) == SIGSTOP);
            say("stopped", waitpid(child, &status, WNOHANG), 0);
            if (!is_linux) usleep(20000);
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

    /// <summary>
    /// Puts another program in its place (<c>execve</c>), in the way that its argument names. (For <c>children</c> the ones
    /// after it are the command by which it is run again, with the argument <c>wait</c>.)
    /// </summary>
    public const string Replacements =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <pthread.h>
        #include <signal.h>
        #include <spawn.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <sys/wait.h>
        #include <unistd.h>

        extern char **environ;
        static char *which;
        static int is(const char *name) { return !strcmp(which, name); }
        static void *writes(void *to) { for (;;) write(*(int *)to, "x", 1); return 0; }
        static void *reads(void *from) { char byte; for (;;) read(*(int *)from, &byte, 1); return 0; }
        static void *wakes(void *thread) { for (;;) pthread_kill(*(pthread_t *)thread, SIGUSR1); return 0; }
        static void nothing(int signal) { }
        static int make(const char *name, const char *text, int mode)
        {
            int file = open(name, O_RDWR | O_CREAT | O_TRUNC, mode);
            write(file, text, strlen(text));
            lseek(file, 0, SEEK_SET);
            return file;
        }

        #define FAILS(call) (errno = 0, result = (call), error = errno, printf("%s: %d %d\n", #call, result, error))

        int main(int argc, char **argv)
        {
            int result, error;
            char number[20];
            which = argv[1];
            setvbuf(stdout, 0, _IONBF, 0);
            sprintf(number, "%d", getpid());
            if (is("arguments"))
            {
                printf("before\n");
                execl("/bin/sh", "another name", "-c", "echo \"$0,$1,$2,$#\"; test $$ = $3 && echo the same process; exit 7", "zero", "a b", "", number, (char *)0);
            }
            else if (is("environment"))
            {
                char *arguments[] = { "env", 0 }, *variables[] = { "A=1", "B=ä and more", 0 };
                execve("/usr/bin/env", arguments, variables);
            }
            else if (is("path"))
            {
                mkdir("bin", 0755);
                close(make("bin/mine", "#!/bin/sh\necho \"$0\" \"$@\"\numask\n", 0755));
                umask(027);
                setenv("PATH", "/nowhere:bin:/usr/bin:/bin", 1);
                execlp("mine", "unused", "x", (char *)0);
            }
            else if (is("directory"))
            {
                mkdir("inner", 0755);
                close(make("inner/here", "#!/bin/sh\necho \"$0\"; pwd | sed 's,.*/,,'\n", 0755));
                chdir("inner");
                FAILS(execl("./bin/mine", "", (char *)0));
                execl("./here", "", (char *)0);
            }
            else if (is("descriptors"))
            {
                int a = make("a", "of a\n", 0644), b = make("b", "of b\n", 0644), c = dup(a), of[2];
                dup2(b, a);
                dup2(c, b);
                close(c);
                pipe2(of, O_CLOEXEC);
                dup2(of[0], 8);
                write(of[1], "of the pipe\n", 12);
                printf("%d %d %d\n", a, b, of[1]);
                execlp("sh", "sh", "-c",
                    "cat <&3; cat <&4; read line <&8; echo $line; read line; echo $line;"
                    "for i in 5 6 7 8 9; do (: <&$i) 2>/dev/null && echo $i; done; exit 0", (char *)0);
            }
            else if (is("no input"))
            {
                close(0);
                execlp("sh", "sh", "-c", "read line 2>/dev/null || echo nothing to read", (char *)0);
            }
            else if (is("signals"))
            {
                sigset_t set;
                sigemptyset(&set);
                sigaddset(&set, SIGUSR1);
                sigprocmask(SIG_BLOCK, &set, 0);
                signal(SIGUSR2, SIG_IGN);
                execl("/bin/sh", "sh", "-c", "kill -USR1 $$; kill -USR2 $$; echo lives; kill -TERM $$; echo no", (char *)0);
            }
            else if (is("a closed pipe"))
            {
                execl("/bin/sh", "sh", "-c", "kill -PIPE $$; echo no", (char *)0);
            }
            else if (is("errors"))
            {
                char *none[] = { 0 }, *one[] = { "x", 0 };
                struct stat here, there;
                struct flock lock = { .l_type = F_WRLCK, .l_whence = SEEK_SET };
                int kept = make("kept", "", 0644), other = make("other", "", 0644), again = open("kept", O_RDWR), before = dup(0);
                close(before);
                fcntl(kept, F_SETLK, &lock);
                close(make("text", "no program\n", 0755));
                close(make("plain", "#!/bin/sh\n", 0644));
                mkdir("inner", 0755);
                chdir("inner");
                FAILS(execv("/no/such", one));
                FAILS(execve(0, one, none));
                FAILS(execv("../text", one));
                FAILS(execv("..", one));
                FAILS(execv("../text/x", one));
                FAILS(execv("", one));
                FAILS(execvp("no-such-program", one));
                FAILS(fexecve(99, one, none));
                for (int i = 0; i < 50; i++) execv("../text", one);

                /* All is as it was */
                write(kept, "kept\n", 5);
                write(other, "other\n", 6);
                stat(".", &here);
                stat("../inner", &there);
                printf("%d", here.st_ino == there.st_ino);
                printf(" %d", dup(0) - before);
                printf(" %d", fcntl(again, F_OFD_GETLK, &lock));
                printf(" %d\n", lock.l_type == F_WRLCK);
                printf("%d\n", system("cat ../kept ../other; exit 5"));
                execlp("sh", "sh", "-c", "cat ../kept; echo over", (char *)0);
            }
            else if (is("opened"))
            {
                char *arguments[] = { "x", "one", 0 }, *variables[] = { 0 };
                close(make("script", "#!/bin/sh\necho script $1\n", 0755));
                FAILS(fexecve(open("script", O_RDONLY | O_CLOEXEC), arguments, variables));
                fexecve(open("script", O_RDONLY), arguments, variables);
            }
            else if (is("threads"))
            {
                static int of[2];
                pthread_t threads[4];
                pipe2(of, O_CLOEXEC);
                for (int i = 0; i < 4; i++) pthread_create(threads + i, 0, writes, of + 1);
                read(of[0], number, 1);
                for (int i = 0; i < 10; i++) execl("/no/such", "x", (char *)0);
                execlp("echo", "echo", "alone", (char *)0);
            }
            else if (is("threads and signals"))
            {
                /* Two write to nobody, and one waits for what nobody writes and is woken by another one's signals */
                static int of[2], empty[2];
                static pthread_t waits;
                pthread_t threads[3];
                struct sigaction action = { .sa_handler = nothing };
                sigaction(SIGPIPE, &action, 0);
                sigaction(SIGUSR1, &action, 0);
                pipe2(empty, O_CLOEXEC);
                pipe2(of, O_CLOEXEC);
                close(of[0]);
                pthread_create(&waits, 0, reads, empty);
                pthread_create(threads + 2, 0, wakes, &waits);
                close(make("text", "no program\n", 0755));
                for (int i = 0; i < 2; i++) pthread_create(threads + i, 0, writes, of + 1);
                for (int i = 0; i < 100; i++) execl("./text", "x", (char *)0);
                execlp("sh", "sh", "-c", "echo lives; kill -PIPE $$; echo no", (char *)0);
            }
            else if (is("children"))
            {
                char *arguments[] = { "sh", "-c", "sleep 0.1; exit 3", 0 };
                pid_t child;
                posix_spawnp(&child, "sh", 0, 0, arguments, environ);
                setenv("PROCESS", number, 1);
                execvp(argv[2], argv + 2);
            }
            else if (is("wait"))
            {
                int status = 0;
                printf("%d", getpid() == atoi(getenv("PROCESS")));
                printf(" %d", wait(&status) > 0);
                printf(" %x\n", status);
                return 0;
            }

            printf("%s: %s\n", which, strerror(errno));
            return 1;
        }
        """;

    /// <summary>What each of <see cref="Replacements"/> writes, and its exit code, with a line of input (<c>typed</c>).</summary>
    public const string OutputOfReplacements =
        """
        -- arguments
        before
        zero,a b,,3
        the same process
        = 7
        -- environment
        A=1
        B=ä and more
        = 0
        -- path
        bin/mine x
        0027
        = 0
        -- directory
        execl("./bin/mine", "", (char *)0): -1 2
        ./here
        inner
        = 0
        -- descriptors
        3 4 6
        of b
        of a
        of the pipe
        typed
        8
        = 0
        -- no input
        nothing to read
        = 0
        -- signals
        lives
        = 143
        -- a closed pipe
        = 141
        -- errors
        execv("/no/such", one): -1 2
        execve(0, one, none): -1 14
        execv("../text", one): -1 8
        execv("..", one): -1 13
        execv("../text/x", one): -1 20
        execv("", one): -1 2
        execvp("no-such-program", one): -1 2
        fexecve(99, one, none): -1 9
        1 0 0 1
        kept
        other
        1280
        kept
        over
        = 0
        -- opened
        fexecve(open("script", O_RDONLY | O_CLOEXEC), arguments, variables): -1 2
        script one
        = 0
        -- threads
        alone
        = 0
        -- threads and signals
        lives
        = 141
        -- children
        1 1 300
        = 0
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
