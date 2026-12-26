#include "host_malloc.h"

const int __rilica_malloc_replaced = 0;

void *malloc(size_t n)
{
	return or_no_memory(__rilica_malloc(n));
}
