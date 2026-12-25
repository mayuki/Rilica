/* A system call is a call of the host. The rest of musl calls the kernel through these seven functions alone. */
#define __SYSCALL_LL_E(x) (x)
#define __SYSCALL_LL_O(x) (x)

long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f);

/* The same for a library that was started (src/thread/__set_thread_area.c). One that was not calls the host with this
 * number, which is no system call's, and does not come back. */
__attribute__((__visibility__("hidden"))) long __rilica_call_host(long n, long a, long b, long c, long d, long e, long f);
#define RILICA_NOT_STARTED (-0x7fffffffffffffffL - 1)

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
