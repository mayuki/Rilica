#include "pthread_impl.h"
#include "syscall.h"

hidden uintptr_t __rilica_thread_pointer;

int __set_thread_area(void *p)
{
	__rilica_thread_pointer = (uintptr_t)p;
	return 0;
}

/* The library is used and its start was not called: the host says so, with an exception that ends the call. Without
 * this, errno would be somewhere at the end of the memory, and malloc would ask for pages of no size. */
hidden _Noreturn void __rilica_not_started(void)
{
	__rilica_syscall(RILICA_NOT_STARTED, 0, 0, 0, 0, 0, 0);
	a_crash();
	for (;;);
}

hidden long __rilica_call_host(long n, long a, long b, long c, long d, long e, long f)
{
	if (!__rilica_thread_pointer) __rilica_not_started();
	return __rilica_syscall(n, a, b, c, d, e, f);
}
