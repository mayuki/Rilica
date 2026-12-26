#include "host_malloc.h"

void free(void *p)
{
	__rilica_free(p);
}
