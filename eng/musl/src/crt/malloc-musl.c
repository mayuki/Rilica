/* musl's own malloc for a program with addresses of the host, which has the host's otherwise (src/host): a program that
 * wants it links this object. These are the names of C's; what is behind them is in libc.a, by names of musl's own. */
#include <stdlib.h>

/* (musl has these two by no other name; its glue.h calls malloc, realloc and free by those of its own) */
#include "../malloc/mallocng/aligned_alloc.c"
#include "../malloc/mallocng/malloc_usable_size.c"
#undef malloc
#undef realloc
#undef free

void *malloc(size_t n)
{
	return __libc_malloc(n);
}

void *calloc(size_t m, size_t n)
{
	return __libc_calloc(m, n);
}

void *realloc(void *p, size_t n)
{
	return __libc_realloc(p, n);
}

void free(void *p)
{
	__libc_free(p);
}
