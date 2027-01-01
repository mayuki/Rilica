#include <string.h>

/* The compiler knows this function, and has a search by vectors for it in the runtime, as for those of the other files
 * here. musl's C looks at 8 bytes at once where it can, and compares strings byte by byte */
size_t __rilica_string_length(const char *) __asm__("rilica.string.length");

size_t strlen(const char *s)
{
	return __rilica_string_length(s);
}
