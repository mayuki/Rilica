/* A system call is a call of the host. The rest of musl calls the kernel through these seven functions alone. */
#define __SYSCALL_LL_E(x) (x)
#define __SYSCALL_LL_O(x) (x)

long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f);

/* The same for a thread that the library knows (src/thread/__set_thread_area.c) */
__attribute__((__visibility__("hidden"))) long __rilica_call_host(long n, long a, long b, long c, long d, long e, long f);

/* What the library asks of the host that is no system call. NOT_STARTED does not come back: the library was not
 * started (0), or it was for one thread and another one calls it (1). THREAD_AREA is memory of so many bytes, all zero,
 * which the host takes back after the thread that asks for it has ended. STACK_BOUNDS writes where the thread's stack
 * begins and ends to two words, unless the program has its stack in a memory of its own: they stay as they are then.
 * START_THREAD has a new thread call a method (rilica.method.address) with an argument, on a stack of at least so many
 * bytes, and gives its number. FIND_ADDRESSES and FIND_NAME look up the names of machines (src/network). */
#define RILICA_NOT_STARTED (-0x7fffffffffffffffL - 1)
#define RILICA_THREAD_AREA (-0x7fffffffffffffffL)
#define RILICA_STACK_BOUNDS (-0x7fffffffffffffffL + 1)
#define RILICA_START_THREAD (-0x7fffffffffffffffL + 2)
#define RILICA_FIND_ADDRESSES (-0x7fffffffffffffffL + 15)
#define RILICA_FIND_NAME (-0x7fffffffffffffffL + 16)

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
