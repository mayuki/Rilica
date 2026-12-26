#define _GNU_SOURCE
#include "pthread_impl.h"
#include "syscall.h"
#include <sched.h>

/* What the linker's layout calls the stack of a program that has one in its own memory */
extern weak hidden const char __stack_low[], __stack_high[];

/* musl finds how far the first thread's stack reaches by asking mremap for the pages below it one by one, until it gets
 * another error than ENOMEM, which it never does here. A program whose pointers are addresses of the host runs on the
 * stack of the host's thread. The host knows that one's bounds, and tells them of the thread that asks only. A thread
 * that the program has started asks for its own when it begins (pthread_create.c). */
int pthread_getattr_np(pthread_t t, pthread_attr_t *a)
{
	uintptr_t bounds[2] = { (uintptr_t)__stack_low, (uintptr_t)__stack_high };
	if (t->map_base) {
		while (!*(void *volatile *)&t->stack) sched_yield();
		a_barrier();
		bounds[0] = (uintptr_t)t->stack - t->stack_size;
		bounds[1] = (uintptr_t)t->stack;
	} else if (t != __pthread_self() || __syscall(RILICA_STACK_BOUNDS, bounds)) {
		return ENOTSUP;
	}
	if (bounds[0] >= bounds[1]) return ENOTSUP;

	*a = (pthread_attr_t){0};
	a->_a_detach = t->detach_state >= DT_DETACHED;
	a->_a_guardsize = t->guard_size;
	a->_a_stackaddr = bounds[1];
	a->_a_stacksize = bounds[1] - bounds[0];
	return 0;
}
