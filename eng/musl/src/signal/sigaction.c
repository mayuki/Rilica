/* musl's, and how a handler is called. The host has no way to call one. It notes a signal that comes, and answers a
 * system call with RILICA_SIGNAL (syscall_arch.h) when the thread is to call a handler: before the call is made, as it
 * waits, or when it is done. So a handler runs where the program makes a system call, and where it reads a variable that
 * a handler may have written (__rilica_look_for_signals).
 *
 * All of this is one object with sigaction: a program without it has no handler, and needs none of it. */
#define _GNU_SOURCE
#include <signal.h>
#include <errno.h>
#include <string.h>
#include "syscall.h"
#include "pthread_impl.h"
#include "libc.h"
#include "lock.h"
#include "ksigaction.h"

static int unmask_done;
static unsigned long handler_set[_NSIG/(8*sizeof(long))];

void __get_handler_set(sigset_t *set)
{
	memcpy(set, handler_set, sizeof handler_set);
}

volatile int __eintr_valid_flag;

/* Another number whenever a signal has come for a thread that may only compute, and 0 once none of them has one to take.
 * The host alone writes it. */
static volatile int signals_come;

const struct __rilica_handlers __rilica_handlers = { RILICA_CALLS_HANDLERS, &signals_come };

/* The number for which this thread has looked last. The signal of a thread that makes no system call for long stays for
 * as long: the other threads are not to ask the host at each read. */
static _Thread_local int signals_seen;

static __attribute__((__noinline__, __cold__)) void take_signals(int come)
{
	/* (a thread of the host's that is new to the library has no signal to take before its first system call. That call makes
	 * it known here, and reads such a variable as it does: it would come back to this place without an end) */
	if (come != signals_seen && __rilica_thread_pointer) signals_seen = __syscall(RILICA_LOOK);
}

/* The compiler has this called before each read of a variable that is volatile or atomic, by its name, in a program that
 * has it. A loop that waits for what a handler writes there makes no system call. */
hidden void __rilica_look_for_signals(void)
{
	int come = signals_come;
	if (__builtin_expect(come, 0)) take_signals(come);
}

int __libc_sigaction(int sig, const struct sigaction *restrict sa, struct sigaction *restrict old)
{
	struct k_sigaction ksa, ksa_old;
	if (sa) {
		if ((uintptr_t)sa->sa_handler > 1UL) {
			a_or_l(handler_set+(sig-1)/(8*sizeof(long)),
				1UL<<(sig-1)%(8*sizeof(long)));

			/* If pthread_create has not yet been called,
			 * implementation-internal signals might not
			 * yet have been unblocked. They must be
			 * unblocked before any signal handler is
			 * installed, so that an application cannot
			 * receive an illegal sigset_t (with them
			 * blocked) as part of the ucontext_t passed
			 * to the signal handler. */
			if (!libc.threaded && !unmask_done) {
				__syscall(SYS_rt_sigprocmask, SIG_UNBLOCK,
					SIGPT_SET, 0, _NSIG/8);
				unmask_done = 1;
			}

			if (!(sa->sa_flags & SA_RESTART)) {
				a_store(&__eintr_valid_flag, 1);
			}
		}
		ksa.handler = sa->sa_handler;
		ksa.flags = sa->sa_flags;
#ifdef SA_RESTORER
		ksa.flags |= SA_RESTORER;
		ksa.restorer = (sa->sa_flags & SA_SIGINFO) ? __restore_rt : __restore;
#endif
		memcpy(&ksa.mask, &sa->sa_mask, _NSIG/8);
	}
	int r = __syscall(SYS_rt_sigaction, sig, sa?&ksa:0, old?&ksa_old:0, _NSIG/8);
	/* (this call is what the function is in the program for) */
	__rilica_look_for_signals();
	if (old && !r) {
		old->sa_handler = ksa_old.handler;
		old->sa_flags = ksa_old.flags;
		memcpy(&old->sa_mask, &ksa_old.mask, _NSIG/8);
	}
	return __syscall_ret(r);
}

int __sigaction(int sig, const struct sigaction *restrict sa, struct sigaction *restrict old)
{
	unsigned long set[_NSIG/(8*sizeof(long))];

	if (sig-32U < 3 || sig-1U >= _NSIG-1) {
		errno = EINVAL;
		return -1;
	}

	/* Doing anything with the disposition of SIGABRT requires a lock,
	 * so that it cannot be changed while abort is terminating the
	 * process and so any change made by abort can't be observed. */
	if (sig == SIGABRT) {
		__block_all_sigs(&set);
		LOCK(__abort_lock);
	}
	int r = __libc_sigaction(sig, sa, old);
	if (sig == SIGABRT) {
		UNLOCK(__abort_lock);
		__restore_sigs(&set);
	}
	return r;
}

weak_alias(__sigaction, sigaction);

/* What is called is of any type: many a program has a handler that takes nothing, and the kernel gives all three
 * arguments to one that has not asked for them (rilica.call.by.registers, as in pthread_arch.h). */
void __rilica_call_handler(void (*)(int), long, siginfo_t *, void *) __asm__("rilica.call.by.registers");

/* Calls the handlers that there are for now: whether the system call is to be made again then, or RILICA_CANCELLED. What
 * the call gave is said with the first of them. The place is that of a call at which the thread can be cancelled, or 0. */
static int call_handlers(long *result, const char *place)
{
	int then = 0;
	for (int first = 1; ; first = 0) {
		/* (the host writes the words, and of the context the mask. The registers of a method are not known: they are 0) */
		struct {
			long signal;
			void (*handler)(int);
			long result, again;
		} call;
		siginfo_t info;
		ucontext_t context = { 0 };
		__rilica_syscall(RILICA_TAKE_SIGNAL, (long)&call, (long)&info, (long)&context.uc_sigmask, 0, 0, 0);
		if (first) {
			*result = call.result;
			then = call.again;
			/* (a call that has given something is done, and whoever made it is to have that: one who cancels the thread finds
			 * it past the call, and not at it) */
			if (*result != -EINTR) place = 0;
		}
		context.uc_mcontext.MC_PC = (uintptr_t)place;
		__rilica_call_handler(call.handler, call.signal, &info, &context);
		if (place && context.uc_mcontext.MC_PC != (uintptr_t)place) then = RILICA_CANCELLED;
		/* (it may have changed the mask that the thread is to have now. One that jumps away does not come here) */
		if (!__rilica_syscall(RILICA_END_SIGNAL, (long)&context.uc_sigmask, 0, 0, 0, 0, 0)) return then;
	}
}

/* What a system call gives that was answered with RILICA_SIGNAL */
hidden long __rilica_call_handlers(long n, long a, long b, long c, long d, long e, long f, const char *place)
{
	long r;
	int then;
	while ((then = call_handlers(&r, place))) {
		if (then == RILICA_CANCELLED) return RILICA_SIGNAL;
		r = __rilica_syscall(n, a, b, c, d, e, f);
		if (r != RILICA_SIGNAL) break;
	}
	return r;
}

/* An instruction of the program has failed, as one does that the processor does not have (SIGILL, ILL_ILLOPC): the
 * handler is called here and now. One that returns would have the instruction run again, which fails as before: whoever
 * calls this ends the program then, as it does without a handler. */
void __rilica_fault(int signal, int code)
{
	long r;
	__pthread_self();
	if (__rilica_syscall(RILICA_FAULT, signal, code, 0, 0, 0, 0)) call_handlers(&r, 0);
}
