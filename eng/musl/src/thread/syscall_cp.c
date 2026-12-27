/* A system call at which a thread can be cancelled. The original is assembly, whose addresses a signal's handler compares
 * with where it interrupted the thread, to have it go on elsewhere. Here the handler is called by the library (sigaction.c),
 * which is told that this is such a call: the handler finds __cp_begin as the place, and changes it to __cp_cancel
 * (pthread_cancel.c). */
#include "pthread_impl.h"
#include "syscall.h"

extern hidden const char __cp_begin[1], __cp_cancel[1];
const char __cp_begin[1], __cp_cancel[1];

hidden long __cancel();

hidden long __syscall_cp_asm(volatile void *cancel, syscall_arg_t nr,
                             syscall_arg_t u, syscall_arg_t v, syscall_arg_t w,
                             syscall_arg_t x, syscall_arg_t y, syscall_arg_t z)
{
	if (*(volatile int *)cancel) return __cancel();
	/* (the thread is known: it is it that has the word) */
	long r = __rilica_syscall(nr, u, v, w, x, y, z);
	if (r == RILICA_SIGNAL) r = __rilica_call_handlers(nr, u, v, w, x, y, z, __cp_begin);
	return r == RILICA_SIGNAL ? __cancel() : r;
}
