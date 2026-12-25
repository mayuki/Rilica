/* The start of a library, which has no main: what __libc_start_main does before it calls main, and no more. The
 * host calls _initialize once, with the address that _start_c takes, and then the library's own functions. An object
 * of its own beside crt1.o, as wasi-libc has it, since crt1.o refers to main. */
#include "start.h"

void _initialize(long *p)
{
	static int is_initialized;
	int argc = p[0];
	char **argv = (void *)(p+1);

	if (is_initialized) return;
	is_initialized = 1;
	__init_libc(argv+argc+1, argv[0]);
	__libc_start_init();
}
