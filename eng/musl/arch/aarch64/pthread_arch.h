/* The thread pointer is a variable in place of the register tpidr_el0. The compiler knows it by its name: where the
 * pointers of a program are addresses of the host each thread has one, and it is 0 on a thread that is new to the
 * library. Otherwise it is a variable as any other, and the program has one thread. */
extern hidden uintptr_t __rilica_thread_pointer;

/* (src/thread/__set_thread_area.c) */
hidden uintptr_t __rilica_join_thread(void);

static inline uintptr_t __get_tp()
{
	uintptr_t tp = __rilica_thread_pointer;
	return tp ? tp : __rilica_join_thread();
}

#define TLS_ABOVE_TP
#define GAP_ABOVE_TP 16

#define MC_PC pc
