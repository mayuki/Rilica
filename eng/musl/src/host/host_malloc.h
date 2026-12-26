/* What the members of this directory have in common: malloc and its kin as the memory of the host's own allocator (.NET's
 * NativeMemory), in place of musl's. Its blocks are the host's to free as well (NativeMemory.Free), and the other way
 * round, but for those that are aligned to more than malloc's are: the host has another way to free such a block, and
 * only free here knows which one a block takes.
 *
 * Each function is a member of its own. A program may bring some of them itself, and is not linked with ours then; what
 * the library allocates for the program (strdup, getline, fopen) comes from whichever there are. What musl allocates
 * for itself alone (atexit) is from its own by another name. */
#define _GNU_SOURCE
#include <stdlib.h>
#include <malloc.h>
#include <errno.h>
#include "features.h"

/* The host's memory is of use to a program whose pointers are addresses of the host. rilica's linker leaves a member with
 * this line out of any other program, and in such a one takes it before those of the library that have no such line. */
__asm__(".ident \"rilica.address-model=host\"");

/* What malloc aligns to: the most that any type of C needs */
#define ALIGNMENT 16

/* Whether the program has a malloc of its own: 1 in the members that have to know, and 0 in the one of malloc here */
hidden extern const int __rilica_malloc_replaced;

/* The host's. Each answers a null pointer where there is no memory */
void *__rilica_malloc(size_t);
void *__rilica_calloc(size_t);
void *__rilica_realloc(void *, size_t);
void *__rilica_aligned_alloc(size_t, size_t);
void __rilica_free(void *);

/* (This one does not come back where the system has no answer) */
size_t __rilica_malloc_usable_size(void *);

static inline void *or_no_memory(void *p)
{
	if (__builtin_expect(!p, 0)) errno = ENOMEM;
	return p;
}
