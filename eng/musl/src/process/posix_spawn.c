/* How another program is started. musl has a process that shares this one's memory do what is asked for, one system call
 * after the other, until it calls execve. Here the process is .NET's, of which there can be no such second one: the host
 * is given all that is asked for at once, and starts the program (LinuxSyscallHost.Processes.cs).
 *
 * system, popen and posix_spawnp are musl's own, and come here. */
#define _GNU_SOURCE
#include <spawn.h>
#include <stddef.h>
#include <stdlib.h>
#include "syscall.h"
#include "../process/fdop.h"

/* What the host reads, and it follows the list of actions too: from the one that was asked for first, by `prev` */
struct program {
	const char *path, *directories;
	char *const *argv, *const *envp;
	const struct fdop *actions;
	const sigset_t *mask, *defaults;
	long flags, group;
};

_Static_assert(offsetof(struct fdop, prev) == 8 && offsetof(struct fdop, cmd) == 16 && offsetof(struct fdop, path) == 36,
	"LinuxSyscallHost.Processes.cs knows where these are");

int posix_spawn(pid_t *restrict res, const char *restrict path,
	const posix_spawn_file_actions_t *fa,
	const posix_spawnattr_t *restrict attr,
	char *const argv[restrict], char *const envp[restrict])
{
	struct program program = { .path = path, .argv = argv, .envp = envp };
	long pid;

	if (fa) {
		struct fdop *action = fa->__actions;
		while (action && action->next) action = action->next;
		program.actions = action;
	}

	if (attr) {
		program.flags = attr->__flags;
		program.group = attr->__pgrp;
		program.mask = &attr->__mask;
		program.defaults = &attr->__def;

		/* (posix_spawnp has set what is to look for the program: __execvpe) */
		if (attr->__fn) {
			program.directories = getenv("PATH");
			if (!program.directories) program.directories = "/usr/local/bin:/bin:/usr/bin";
		}
	}

	pid = __syscall(RILICA_START_PROGRAM, &program);
	if (pid < 0) return -pid;
	if (res) *res = pid;
	return 0;
}
