/* musl's, but that the host is told that it is the library that blocks the signals. The process is set up to have a signal
 * of another process wait once the program blocks it itself, which most programs never do. */
#include "pthread_impl.h"
#include "syscall.h"
#include <signal.h>

static const unsigned long all_mask[] = { -1UL };

/* (without the three of the library's own) */
static const unsigned long app_mask[] = { 0xfffffffc7fffffff };

void __block_all_sigs(void *set)
{
	__syscall(SYS_rt_sigprocmask, SIG_BLOCK, &all_mask, set, _NSIG/8, RILICA_BLOCKS_FOR_ITSELF);
}

void __block_app_sigs(void *set)
{
	__syscall(SYS_rt_sigprocmask, SIG_BLOCK, &app_mask, set, _NSIG/8, RILICA_BLOCKS_FOR_ITSELF);
}

void __restore_sigs(void *set)
{
	__syscall(SYS_rt_sigprocmask, SIG_SETMASK, set, 0, _NSIG/8);
}
