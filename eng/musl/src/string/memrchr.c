#include <string.h>

/* (memchr.c says what it gives) */
long __rilica_memory_find_last(const void *, int, size_t) __asm__("rilica.memory.find.last");

void *__memrchr(const void *m, int c, size_t n)
{
	long at = __rilica_memory_find_last(m, c, n);
	return at < 0 ? 0 : (char *)m + at;
}

weak_alias(__memrchr, memrchr);
