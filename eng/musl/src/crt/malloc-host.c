/* malloc and its kin as the memory of the host's own allocator (.NET's NativeMemory), in place of musl's: a program
 * links this object before libc.a. The functions of the library that allocate (strdup, getline, fopen) call these then,
 * as musl has it for a program that brings its own; what musl allocates for itself alone (atexit) is still from its own.
 *
 * It is for a program with addresses of the host, whose pointers the host's may be. Its blocks are the host's to free as
 * well (NativeMemory.Free), and the other way round, but for those that are aligned to more than malloc's are: the host
 * has another way to free such a block, and only free here knows which one a block takes. */
#define _GNU_SOURCE
#include <stdlib.h>
#include <malloc.h>
#include <errno.h>

/* What malloc aligns to: the most that any type of C needs */
#define ALIGNMENT 16

/* Each answers a null pointer where there is no memory */
void *__rilica_malloc(size_t);
void *__rilica_calloc(size_t);
void *__rilica_realloc(void *, size_t);
void *__rilica_aligned_alloc(size_t, size_t);
void __rilica_free(void *);

/* These do not come back where they have nothing to say */
void __rilica_malloc_start(void);
size_t __rilica_malloc_usable_size(void *);

/* (before the constructors of the program, which may allocate) */
__attribute__((__constructor__(0))) static void start(void)
{
	__rilica_malloc_start();
}

static inline void *or_no_memory(void *p)
{
	if (__builtin_expect(!p, 0)) errno = ENOMEM;
	return p;
}

void *malloc(size_t n)
{
	return or_no_memory(__rilica_malloc(n));
}

void *calloc(size_t m, size_t n)
{
	return or_no_memory(__builtin_mul_overflow(m, n, &n) ? 0 : __rilica_calloc(n));
}

void *realloc(void *p, size_t n)
{
	return or_no_memory(__rilica_realloc(p, n));
}

void *reallocarray(void *p, size_t m, size_t n)
{
	return or_no_memory(__builtin_mul_overflow(m, n, &n) ? 0 : __rilica_realloc(p, n));
}

void free(void *p)
{
	__rilica_free(p);
}

void *aligned_alloc(size_t align, size_t n)
{
	if (!align || align & align-1) {
		errno = EINVAL;
		return 0;
	}
	return align <= ALIGNMENT ? malloc(n) : or_no_memory(__rilica_aligned_alloc(align, n));
}

void *memalign(size_t align, size_t n)
{
	return aligned_alloc(align, n);
}

int posix_memalign(void **result, size_t align, size_t n)
{
	int before = errno;
	if (align < sizeof(void *)) return EINVAL;
	void *p = aligned_alloc(align, n);
	if (!p) {
		int error = errno;
		errno = before;
		return error;
	}
	*result = p;
	return 0;
}

/* (musl's would read what musl's malloc has before a block) */
size_t malloc_usable_size(void *p)
{
	return p ? __rilica_malloc_usable_size(p) : 0;
}
