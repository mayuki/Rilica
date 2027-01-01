#include <string.h>

/* (as in stpncpy.c) */
char *strncat(char *restrict d, const char *restrict s, size_t n)
{
	char *a = d;
	d += strlen(d);
	n = strnlen(s, n);
	memcpy(d, s, n);
	d[n] = 0;
	return a;
}
