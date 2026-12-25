/* What the start of a program (crt1.c) and that of a library (crt1-reactor.c) share */
#include <features.h>
#include "libc.h"

weak void _init();

/* The linker's: it calls what the program's modules list as constructors */
void __wasm_call_ctors(void);

/* musl's own is weak and walks .init_array, which only a linker of machine code makes */
hidden void __libc_start_init(void)
{
	_init();
	__wasm_call_ctors();
}
