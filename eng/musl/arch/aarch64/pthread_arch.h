/* The thread pointer is a variable in place of the register tpidr_el0. The compiler knows it by its name: where the
 * pointers of a program are addresses of the host each thread has one, and it is 0 on a thread that is new to the
 * library. Otherwise it is a variable as any other, and the program has one thread. */
extern hidden uintptr_t __rilica_thread_pointer;

/* (src/thread/__set_thread_area.c) */
hidden uintptr_t __rilica_join_thread(void);

/* The first thread of a library, which threads of the host's call as they like: what the library keeps for it is never
 * freed, whether the thread has ended or not, so the list of the threads that the library starts begins there. It is 0
 * in a program with main, whose own threads are all that there are, and all of them on the list. */
extern hidden struct __pthread *__rilica_library_thread;

/* Calls a function as a machine does, whatever its type is: the compiler knows the name. An ordinary call through a
 * pointer of another type traps, and programs give a thread functions that return nothing, that take nothing, or that
 * return an int (as C11 has it), and leave pthread_mutex_unlock to be called when it ends. */
void *__rilica_call_by_registers(void (*)(void *), void *) __asm__("rilica.call.by.registers");

static inline uintptr_t __get_tp()
{
	uintptr_t tp = __rilica_thread_pointer;
	return tp ? tp : __rilica_join_thread();
}

#define TLS_ABOVE_TP
#define GAP_ABOVE_TP 16

#define MC_PC pc
