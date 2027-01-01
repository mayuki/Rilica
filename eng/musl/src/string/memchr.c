#include <string.h>

/* (strlen.c says why. What it gives is how far the byte is, or -1) */
long __rilica_memory_find(const void *, int, size_t) __asm__("rilica.memory.find");

void *memchr(const void *src, int c, size_t n)
{
	long at = __rilica_memory_find(src, c, n);
	return at < 0 ? 0 : (char *)src + at;
}
