#include "host_malloc.h"

static const int replaced = 1;
weak_alias(replaced, __rilica_malloc_replaced);

void *realloc(void *p, size_t n)
{
	if (!__rilica_malloc_replaced) return or_no_memory(__rilica_realloc(p, n));

	/* A program with a malloc and no realloc of its own: how large its block is nobody knows here, and musl's realloc
	 * ends the program for it as well */
	if (p) __builtin_trap();
	return malloc(n);
}
