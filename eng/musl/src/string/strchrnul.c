#include <string.h>

/* (strlen.c says why) */
size_t __rilica_string_find(const char *, int) __asm__("rilica.string.find");

char *__strchrnul(const char *s, int c)
{
	return (char *)s + __rilica_string_find(s, c);
}

weak_alias(__strchrnul, strchrnul);
