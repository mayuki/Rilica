#include <string.h>

/* (strlen.c says why) */
int __rilica_string_compare(const char *, const char *, size_t) __asm__("rilica.string.compare");

int strcmp(const char *l, const char *r)
{
	return __rilica_string_compare(l, r, -1);
}
