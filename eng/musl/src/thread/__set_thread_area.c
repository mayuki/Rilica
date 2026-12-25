#include "pthread_impl.h"

hidden uintptr_t __rilica_thread_pointer;

int __set_thread_area(void *p)
{
	__rilica_thread_pointer = (uintptr_t)p;
	return 0;
}
