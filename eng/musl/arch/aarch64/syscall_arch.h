/* A system call is a call of the host. The rest of musl calls the kernel through these seven functions alone. */
#define __SYSCALL_LL_E(x) (x)
#define __SYSCALL_LL_O(x) (x)

long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f);

/* The same for a thread that the library knows, with the handlers of signals called that there are (this and what follows:
 * src/thread/__set_thread_area.c, src/signal/sigaction.c). What a processor's own system call is compiled to (svc) calls
 * it as well, by its name and this type. */
__attribute__((__visibility__("hidden"))) long __rilica_call_host(long n, long a, long b, long c, long d, long e, long f);

/* What a call gives that was answered with SIGNAL. The place is __cp_begin where the thread can be cancelled at the call,
 * and otherwise 0; it gives SIGNAL if the thread is to be. */
__attribute__((__visibility__("hidden"))) long __rilica_call_handlers(long n, long a, long b, long c, long d, long e, long f, const char *place);
#define RILICA_CANCELLED 2

/* What the library asks of the host that is no system call. NOT_STARTED does not come back: the library was not
 * started (0), or it was for one thread and another one calls it (1). THREAD_AREA is memory of so many bytes, all zero,
 * which the host takes back after the thread that asks for it has ended. STACK_BOUNDS writes where the thread's stack
 * begins and ends to two words, unless the program has its stack in a memory of its own: they stay as they are then.
 * START_THREAD has a new thread call a method (rilica.method.address) with an argument, on a stack of at least so many
 * bytes, and gives its number. FIND_ADDRESSES and FIND_NAME look up the names of machines (src/network). START_PROGRAM
 * starts another program (src/process/posix_spawn.c), and gives its process's.
 *
 * A system call answers SIGNAL when a signal has come whose handler is to be called first (src/signal/sigaction.c).
 * TAKE_SIGNAL tells which, END_SIGNAL that it has returned, and whether there is another. FAULT has one come for an
 * instruction of the program, and says whether there is a handler. LOOK does nothing itself: it is a system call for the
 * signals that have come. The host answers so to who gives CALLS_HANDLERS as the last argument but one of rt_sigaction,
 * and takes no handler from others. The last one is an int that it makes another number when one has come for a thread
 * that may make no system call for long: LOOK answers for which number the thread has looked now. */
#define RILICA_NOT_STARTED (-0x7fffffffffffffffL - 1)
#define RILICA_THREAD_AREA (-0x7fffffffffffffffL)
#define RILICA_STACK_BOUNDS (-0x7fffffffffffffffL + 1)
#define RILICA_START_THREAD (-0x7fffffffffffffffL + 2)
#define RILICA_SIGNAL (-0x7fffffffffffffffL + 3)
#define RILICA_TAKE_SIGNAL (-0x7fffffffffffffffL + 4)
#define RILICA_END_SIGNAL (-0x7fffffffffffffffL + 5)
#define RILICA_FAULT (-0x7fffffffffffffffL + 6)
#define RILICA_LOOK (-0x7fffffffffffffffL + 7)
#define RILICA_FIND_ADDRESSES (-0x7fffffffffffffffL + 15)
#define RILICA_FIND_NAME (-0x7fffffffffffffffL + 16)
#define RILICA_START_PROGRAM (-0x7fffffffffffffffL + 23)
#define RILICA_CALLS_HANDLERS 0x52494c53

/* The last argument but one of rt_sigprocmask, where the library blocks all signals for a few instructions of its own
 * (src/signal/block.c). Those that a program blocks for itself wait for it from then on, whoever sends them. */
#define RILICA_BLOCKS_FOR_ITSELF 0x52494c42

/* These two arguments. __rilica_call_host adds them, also for a program that makes the call itself (syscall, svc). They
 * are 0 in a program without sigaction, which has nothing that calls a handler. */
extern __attribute__((__visibility__("hidden"))) const struct __rilica_handlers {
	long says;
	volatile int *come;
} __rilica_handlers;

/* An entry of the auxiliary vector (Linux has none of this type): threads of the host's call the library as they like,
 * and each of them has a thread pointer of its own */
#define RILICA_AT_THREADS 0x10000

static inline long __syscall0(long n)
{
	return __rilica_call_host(n, 0, 0, 0, 0, 0, 0);
}

static inline long __syscall1(long n, long a)
{
	return __rilica_call_host(n, a, 0, 0, 0, 0, 0);
}

static inline long __syscall2(long n, long a, long b)
{
	return __rilica_call_host(n, a, b, 0, 0, 0, 0);
}

static inline long __syscall3(long n, long a, long b, long c)
{
	return __rilica_call_host(n, a, b, c, 0, 0, 0);
}

static inline long __syscall4(long n, long a, long b, long c, long d)
{
	return __rilica_call_host(n, a, b, c, d, 0, 0);
}

static inline long __syscall5(long n, long a, long b, long c, long d, long e)
{
	return __rilica_call_host(n, a, b, c, d, e, 0);
}

static inline long __syscall6(long n, long a, long b, long c, long d, long e, long f)
{
	return __rilica_call_host(n, a, b, c, d, e, f);
}

/* (No VDSO_USEFUL: there is no vDSO, whose functions would be the processor's code) */

#define IPC_64 0
