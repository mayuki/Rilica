#include <errno.h>
#include "pthread_impl.h"
#include "syscall.h"

hidden uintptr_t __rilica_thread_pointer;
hidden struct __pthread *__rilica_library_thread;

int __set_thread_area(void *p)
{
	__rilica_thread_pointer = (uintptr_t)p;
	return 0;
}

/* pthread_key_create.c overrides this */
static volatile size_t dummy = 0;
weak_alias(dummy, __pthread_tsd_size);

/* A thread that has no thread pointer uses the library. Where the library was started for calls of the host's threads
 * (src/crt/crt1-reactor.c), it is new to it, and gets here what pthread_create gives a thread: a struct pthread and
 * the values of its keys. (There are no thread-local variables of the thread's: the compiler has one for all threads.)
 * It is not on the list of threads, which has those that pthread_create started, and nothing tells the library of its
 * end: the host takes the memory back then, and no destructor of a key is called.
 *
 * Otherwise the library was not started at all, or it is part of a program with main, whose threads are those that it
 * starts itself. The host says so, with an exception that ends the call. (Without this, errno would be somewhere at
 * the end of the memory, and malloc would ask for pages of no size.) */
hidden uintptr_t __rilica_join_thread(void)
{
	if (!__rilica_library_thread) {
		__rilica_syscall(RILICA_NOT_STARTED, libc.can_do_threads, 0, 0, 0, 0, 0);
		a_crash();
	}

	unsigned char *area = (void *)__rilica_syscall(RILICA_THREAD_AREA, libc.tls_size + __pthread_tsd_size, 0, 0, 0, 0, 0);
	pthread_t self = __copy_tls(area);
	self->self = self->prev = self->next = self;
	self->tid = __rilica_syscall(SYS_gettid, 0, 0, 0, 0, 0, 0);
	self->detach_state = DT_DETACHED;
	self->tsd = (void *)(area + libc.tls_size);
	self->locale = &libc.global_locale;
	self->robust_list.head = &self->robust_list.head;
	self->sysinfo = __sysinfo;
	return __rilica_thread_pointer = (uintptr_t)TP_ADJ(self);
}

/* sigaction.c overrides this: a program that never sets a handler has none to call */
static long no_handlers(long n, long a, long b, long c, long d, long e, long f, const char *place)
{
	return -ENOSYS;
}
weak_alias(no_handlers, __rilica_call_handlers);

hidden long __rilica_call_host(long n, long a, long b, long c, long d, long e, long f)
{
	if (!__rilica_thread_pointer) __rilica_join_thread();
	long r = __rilica_syscall(n, a, b, c, d, e, f);
	return __builtin_expect(r != RILICA_SIGNAL, 1) ? r : __rilica_call_handlers(n, a, b, c, d, e, f, 0);
}
