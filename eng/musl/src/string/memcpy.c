#include <string.h>

/* musl has this in assembly for AArch64, and its C is for whoever has none. Here it is .NET's copy of a block, as it is
 * wherever clang knows the function in a program: the library itself is compiled without that. So are memmove and memset */
void *memcpy(void *restrict dest, const void *restrict src, size_t n)
{
	__builtin_memcpy(dest, src, n);
	return dest;
}
