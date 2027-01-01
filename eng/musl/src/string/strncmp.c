#include <string.h>

/* (strlen.c says why) */
int __rilica_string_compare(const char *, const char *, size_t) __asm__("rilica.string.compare");

int strncmp(const char *l, const char *r, size_t n)
{
	return __rilica_string_compare(l, r, n);
}
