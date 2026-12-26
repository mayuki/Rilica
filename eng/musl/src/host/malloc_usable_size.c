#include "host_malloc.h"

size_t malloc_usable_size(void *p)
{
	return p ? __rilica_malloc_usable_size(p) : 0;
}
