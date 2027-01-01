#include <string.h>

/* (strlen.c says why. What it gives is how long the string is) */
size_t __rilica_string_copy(char *restrict, const char *restrict) __asm__("rilica.string.copy");

char *__stpcpy(char *restrict d, const char *restrict s)
{
	return d + __rilica_string_copy(d, s);
}

weak_alias(__stpcpy, stpcpy);
