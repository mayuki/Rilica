/* The start of a program (musl's crt/crt1.c without the assembly before it). The host calls _start_c with the
 * address of what a kernel leaves on a new process's stack: argc, argv, the environment, the auxiliary vector. */
#include "start.h"

int main();
weak void _fini();
int __libc_start_main(int (*)(), int, char **,
	void (*)(), void(*)(), void(*)());

/* main has none, two or three parameters, and a call through a pointer must be of the function's own type: here it
 * is called by its name, which passes what it takes */
static int call_main(int argc, char **argv, char **envp)
{
	return main(argc, argv, envp);
}

void _start_c(long *p)
{
	int argc = p[0];
	char **argv = (void *)(p+1);
	__libc_start_main(call_main, argc, argv, _init, _fini, 0);
}
