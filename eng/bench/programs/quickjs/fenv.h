/*
 * What QuickJS takes for <fenv.h> in eng/bench/programs.sh. WebAssembly rounds to the nearest alone, and WASI's C library has no
 * names for the other ways. QuickJS asks for them to write a number with a given count of digits, which no program of quickjs.c
 * does. It does not look for malloc_usable_size there either.
 */
#include_next <fenv.h>
#ifdef __wasm__
#include <malloc.h>
#define FE_DOWNWARD FE_TONEAREST
#define FE_UPWARD FE_TONEAREST
#endif
