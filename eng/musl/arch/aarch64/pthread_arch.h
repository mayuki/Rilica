/* The thread pointer is a variable in place of the register tpidr_el0: a program has one thread. */
extern hidden uintptr_t __rilica_thread_pointer;

/* (src/thread/__set_thread_area.c) */
hidden _Noreturn void __rilica_not_started(void);

static inline uintptr_t __get_tp()
{
	if (!__rilica_thread_pointer) __rilica_not_started();
	return __rilica_thread_pointer;
}

#define TLS_ABOVE_TP
#define GAP_ABOVE_TP 16

#define MC_PC pc
