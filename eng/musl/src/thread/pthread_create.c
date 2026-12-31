/* How a thread begins and ends: musl's src/thread/pthread_create.c without what a kernel is asked for there. A thread is
 * one of the host's, which gives it its stack, so what the library allocates for one is what it keeps for it itself
 * (struct pthread, the values of its keys), and it ends by a return, or by a system call that takes its functions off its
 * stack (SYS_exit). */
#define _GNU_SOURCE
#include "pthread_impl.h"
#include "stdio_impl.h"
#include "libc.h"
#include "lock.h"
#include <sched.h>
#include <sys/mman.h>
#include <string.h>
#include <stddef.h>

static void dummy_0()
{
}
weak_alias(dummy_0, __acquire_ptc);
weak_alias(dummy_0, __release_ptc);
weak_alias(dummy_0, __pthread_tsd_run_dtors);
weak_alias(dummy_0, __do_orphaned_stdio_locks);
weak_alias(dummy_0, __dl_thread_cleanup);
weak_alias(dummy_0, __membarrier_init);

static int tl_lock_count;
static int tl_lock_waiters;

void __tl_lock(void)
{
	int tid = __pthread_self()->tid;
	int val = __thread_list_lock;
	if (val == tid) {
		tl_lock_count++;
		return;
	}
	while ((val = a_cas(&__thread_list_lock, 0, tid)))
		__wait(&__thread_list_lock, &tl_lock_waiters, val, 0);
}

void __tl_unlock(void)
{
	if (tl_lock_count) {
		tl_lock_count--;
		return;
	}
	a_store(&__thread_list_lock, 0);
	if (tl_lock_waiters) __wake(&__thread_list_lock, 1, 0);
}

void __tl_sync(pthread_t td)
{
	a_barrier();
	int val = __thread_list_lock;
	if (!val) return;
	__wait(&__thread_list_lock, &tl_lock_waiters, val, 0);
	if (tl_lock_waiters) __wake(&__thread_list_lock, 1, 0);
}

/* Everything that is to be done when a thread ends but to end it. What the thread has of the library's is gone after
 * it, so that no function of the library may be called that asks for it. */
static void finish(void *result)
{
	pthread_t self = __pthread_self();
	sigset_t set;

	self->canceldisable = 1;
	self->cancelasync = 0;
	self->result = result;

	while (self->cancelbuf) {
		void (*f)(void *) = self->cancelbuf->__f;
		void *x = self->cancelbuf->__x;
		self->cancelbuf = self->cancelbuf->__next;
		__rilica_call_by_registers(f, x);
	}

	__pthread_tsd_run_dtors();

	/* A thread of a library's caller is on no list, nobody joins it, and it may go on: only its own caller knows */
	if (__rilica_library_thread && !self->map_base) {
		self->canceldisable = 0;
		return;
	}

	/* No handler may run while the locks are held that follow, since it may ask for them */
	__block_app_sigs(&set);

	/* This atomic potentially competes with a concurrent pthread_detach
	 * call; the loser is responsible for freeing thread resources. */
	int state = a_cas(&self->detach_state, DT_JOINABLE, DT_EXITING);

	/* (as munmap does, for a barrier whose last thread is still leaving it) */
	if (state==DT_DETACHED && self->map_base) __vm_wait();

	/* What asks for a thread by its number (pthread_kill) holds this */
	LOCK(self->killlock);
	__tl_lock();

	/* The last thread of a program ends the program */
	if (self->next == self) {
		__tl_unlock();
		UNLOCK(self->killlock);
		self->detach_state = state;
		__restore_sigs(&set);
		exit(0);
	}

	self->tid = 0;
	UNLOCK(self->killlock);

	/* Whoever waits for a robust mutex that the thread has is told that its owner died */
	__vm_lock();
	volatile void *volatile *rp;
	while ((rp=self->robust_list.head) && rp != &self->robust_list.head) {
		pthread_mutex_t *m = (void *)((char *)rp
			- offsetof(pthread_mutex_t, _m_next));
		int waiters = m->_m_waiters;
		int priv = (m->_m_type & 128) ^ 128;
		self->robust_list.pending = rp;
		self->robust_list.head = *rp;
		int cont = a_swap(&m->_m_lock, 0x40000000);
		self->robust_list.pending = 0;
		if (cont < 0 || waiters)
			__wake(&m->_m_lock, 1, priv);
	}
	__vm_unlock();

	__do_orphaned_stdio_locks();
	__dl_thread_cleanup();

	if (!--libc.threads_minus_1) libc.need_locks = -1;
	self->next->prev = self->prev;
	self->prev->next = self->next;
	self->prev = self->next = self;

	/* From here on the memory is the joiner's, or nobody's: a joiner waits for the lock of the list before it gives it
	 * back (__tl_sync). The library's own handlers would look into it */
	__block_all_sigs(0);
	if (state==DT_DETACHED && self->map_base) {
		__syscall(SYS_munmap, self->map_base, self->map_size);
	} else {
		a_store(&self->detach_state, DT_EXITED);
		__wake(&self->detach_state, 1, 1);
	}
	__tl_unlock();
}

_Noreturn void __pthread_exit(void *result)
{
	finish(result);
	for (;;) __syscall(SYS_exit, 0);
}

void __do_cleanup_push(struct __ptcb *cb)
{
	struct pthread *self = __pthread_self();
	cb->__next = self->cancelbuf;
	self->cancelbuf = cb;
}

void __do_cleanup_pop(struct __ptcb *cb)
{
	__pthread_self()->cancelbuf = cb->__next;
}

/* What the host is to call a function by, on whichever thread: the compiler knows the name. To the program a pointer to
 * a function is a number of its own. It gives 0 where only one thread can run the program, as in a memory of its own. */
long __rilica_method_address(void (*)(void *)) __asm__("rilica.method.address");

struct start_args {
	struct pthread *self;
	void *(*start_func)(void *);
	void *start_arg;
	unsigned long sig_mask[_NSIG/8/sizeof(long)];
};

/* The first function of a thread, which the host calls on it */
static void start(void *p)
{
	struct start_args *args = p;
	struct pthread *self = args->self;
	uintptr_t bounds[2];

	/* (The creator writes the number as well, but the thread needs it from its first lock on. Where the host does not
	 * know the bounds of the stack they are as if it had no size: pthread_getattr_np.c) */
	__rilica_thread_pointer = (uintptr_t)TP_ADJ(self);
	self->tid = __syscall(SYS_gettid);
	if (__syscall(RILICA_STACK_BOUNDS, bounds)) bounds[0] = bounds[1] = (uintptr_t)self;
	self->stack_size = bounds[1] - bounds[0];
	a_barrier();
	self->stack = (void *)bounds[1];

	/* (it began with the mask of the thread that created it, which blocks all of the program's while it does that) */
	__syscall(SYS_rt_sigprocmask, SIG_SETMASK, &args->sig_mask, 0, _NSIG/8);
	finish(__rilica_call_by_registers((void (*)(void *))args->start_func, args->start_arg));
}

#define ROUND(x) (((x)+PAGE_SIZE-1)&-PAGE_SIZE)

/* pthread_key_create.c overrides this */
static volatile size_t dummy = 0;
weak_alias(dummy, __pthread_tsd_size);
static void *dummy_tsd[1] = { 0 };
weak_alias(dummy_tsd, __pthread_tsd_main);

static FILE *volatile dummy_file = 0;
weak_alias(dummy_file, __stdin_used);
weak_alias(dummy_file, __stdout_used);
weak_alias(dummy_file, __stderr_used);

static void init_file_lock(FILE *f)
{
	if (f && f->lock<0) f->lock = 0;
}

int __pthread_create(pthread_t *restrict res, const pthread_attr_t *restrict attrp, void *(*entry)(void *), void *restrict arg)
{
	int c11 = (attrp == __ATTRP_C11_THREAD);
	long method = __rilica_method_address(start), tid;
	struct pthread *self, *new, *list;
	pthread_attr_t attr = { 0 };
	sigset_t set;

	if (!method || !libc.can_do_threads) return EAGAIN;
	self = __pthread_self();
	if (!libc.threaded) {
		for (FILE *f=*__ofl_lock(); f; f=f->next)
			init_file_lock(f);
		__ofl_unlock();
		init_file_lock(__stdin_used);
		init_file_lock(__stdout_used);
		init_file_lock(__stderr_used);
		self->tsd = (void **)__pthread_tsd_main;
		__membarrier_init();
		libc.threaded = 1;
	}
	if (attrp && !c11) attr = *attrp;
	else attr._a_stacksize = __default_stacksize;

	/* The one way of scheduling that needs no right is what all threads have */
	if (attr._a_sched && attr._a_policy != SCHED_OTHER) return EPERM;

	/* A stack of the program's own (pthread_attr_setstack) says no more than how large it is: the host has one for each
	 * of its threads, and no thread of its can run on another */
	size_t size = ROUND(libc.tls_size + __pthread_tsd_size + sizeof(struct start_args));
	unsigned char *map = __mmap(0, size, PROT_READ|PROT_WRITE, MAP_PRIVATE|MAP_ANON, -1, 0);
	if (map == MAP_FAILED) return EAGAIN;

	new = __copy_tls(map);
	new->map_base = map;
	new->map_size = size;
	new->self = new;
	new->tsd = (void *)(map + libc.tls_size);
	new->locale = &libc.global_locale;
	new->detach_state = attr._a_detach ? DT_DETACHED : DT_JOINABLE;
	new->robust_list.head = &new->robust_list.head;
	new->canary = self->canary;
	new->sysinfo = self->sysinfo;

	struct start_args *args = (void *)(map + libc.tls_size + __pthread_tsd_size);
	args->self = new;
	args->start_func = entry;
	args->start_arg = arg;

	__acquire_ptc();

	/* No handler may run while the lock of the list is held. The new thread has the mask of this one, but for the
	 * signal by which it can be cancelled */
	__block_app_sigs(&set);
	memcpy(&args->sig_mask, &set, sizeof args->sig_mask);
	args->sig_mask[(SIGCANCEL-1)/8/sizeof(long)] &=
		~(1UL<<((SIGCANCEL-1)%(8*sizeof(long))));

	__tl_lock();
	if (!libc.threads_minus_1++) libc.need_locks = 1;
	tid = __syscall(RILICA_START_THREAD, method, args, attr._a_stacksize);
	if (tid >= 0) {
		/* (a thread that calls a library may end without a word, and is no place in a list) */
		list = __rilica_library_thread ? __rilica_library_thread : self;
		new->tid = tid;
		new->next = list->next;
		new->prev = list;
		new->next->prev = new;
		new->prev->next = new;
	} else {
		if (!--libc.threads_minus_1) libc.need_locks = 0;
	}
	__tl_unlock();
	__restore_sigs(&set);
	__release_ptc();

	if (tid < 0) {
		__munmap(map, size);
		return EAGAIN;
	}

	*res = new;
	return 0;
}

weak_alias(__pthread_exit, pthread_exit);
weak_alias(__pthread_create, pthread_create);
