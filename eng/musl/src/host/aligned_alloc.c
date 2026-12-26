#include "host_malloc.h"

static const int replaced = 1;
weak_alias(replaced, __rilica_malloc_replaced);

/* (memalign and posix_memalign are musl's, which call this one) */
void *aligned_alloc(size_t align, size_t n)
{
	if (!align || align & align-1) {
		errno = EINVAL;
		return 0;
	}
	if (align <= ALIGNMENT) return malloc(n);

	/* (none that the program's own free would not know, as musl has it) */
	return or_no_memory(__rilica_malloc_replaced ? 0 : __rilica_aligned_alloc(align, n));
}
