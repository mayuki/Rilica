#include <string.h>
#include "host_malloc.h"

static const int replaced = 1;
weak_alias(replaced, __rilica_malloc_replaced);

void *calloc(size_t m, size_t n)
{
	if (__builtin_mul_overflow(m, n, &n)) return or_no_memory(0);
	if (!__rilica_malloc_replaced) return or_no_memory(__rilica_calloc(n));

	/* (the block goes to the program's own free) */
	void *p = malloc(n);
	return p ? memset(p, 0, n) : p;
}
