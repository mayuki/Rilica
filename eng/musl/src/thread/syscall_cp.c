/* A system call at which a thread can be cancelled. The original is assembly, whose addresses a signal's handler
 * compares with where it interrupted the thread. There are no signals here, so the call is a plain one. */
#include "pthread_impl.h"
#include "syscall.h"

extern hidden const char __cp_begin[1], __cp_end[1], __cp_cancel[1];
const char __cp_begin[1], __cp_end[1], __cp_cancel[1];

hidden long __syscall_cp_asm(volatile void *cancel, syscall_arg_t nr,
                             syscall_arg_t u, syscall_arg_t v, syscall_arg_t w,
                             syscall_arg_t x, syscall_arg_t y, syscall_arg_t z)
{
	return __syscall(nr, u, v, w, x, y, z);
}
