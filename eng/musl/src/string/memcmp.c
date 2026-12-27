#include <string.h>

/* The compiler knows this function, and has .NET's comparison of vectors for it. musl's C compares byte by byte */
int __rilica_memory_compare(const void *, const void *, size_t) __asm__("rilica.memory.compare");

int memcmp(const void *vl, const void *vr, size_t n)
{
	return __rilica_memory_compare(vl, vr, n);
}
