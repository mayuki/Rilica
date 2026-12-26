/* The start of a library, which has no main: what __libc_start_main does before it calls main, and no more. The
 * host calls _initialize once, with the address that _start_c takes, and then the library's own functions. An object
 * of its own beside crt1.o, as wasi-libc has it, since crt1.o refers to main. */
#include "start.h"
#include "stdio_impl.h"
#include "pthread_impl.h"

/* pthread_key_create.c and the files of the standard streams override these */
static void *dummy_tsd[1] = { 0 };
weak_alias(dummy_tsd, __pthread_tsd_main);
static FILE *volatile dummy_file = 0;
weak_alias(dummy_file, __stdin_used);
weak_alias(dummy_file, __stdout_used);
weak_alias(dummy_file, __stderr_used);

static void init_file_lock(FILE *f)
{
	if (f && f->lock<0) f->lock = 0;
}

/* Makes the library's locks real: what pthread_create does before the first thread it starts. (No other file is open
 * yet, and one that is opened from here on has a lock.) The count of threads is not one of those there are: it is what
 * keeps the locks when pthread_create fails, and when the last thread has ended that it started. */
static void expect_threads(void)
{
	init_file_lock(__stdin_used);
	init_file_lock(__stdout_used);
	init_file_lock(__stderr_used);
	__rilica_library_thread = __pthread_self();
	__rilica_library_thread->tsd = (void **)__pthread_tsd_main;
	libc.threaded = 1;
	libc.threads_minus_1 = 1;
	libc.need_locks = 1;
}

void _initialize(long *p)
{
	static int is_initialized;
	int argc = p[0];
	char **argv = (void *)(p+1);

	if (is_initialized) return;
	is_initialized = 1;
	__init_libc(argv+argc+1, argv[0]);
	for (size_t *aux = libc.auxv; aux[0]; aux += 2)
		if (aux[0] == RILICA_AT_THREADS) expect_threads();
	__libc_start_init();
}
