#include "pthread_impl.h"

/* The thread pointer, for a program that reads it itself. The compiler calls this function where C has
 * __builtin_thread_pointer() (LLVM's llvm.thread.pointer) or "mrs %0, tpidr_el0", and the linker takes it from the
 * library for either. What the library itself reads is __get_tp (arch/aarch64/pthread_arch.h). */
hidden void *__rilica_get_tp(void)
{
	return (void *)__get_tp();
}
