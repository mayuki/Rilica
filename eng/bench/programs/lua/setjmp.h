/*
 * What Lua takes for <setjmp.h> in eng/bench/programs.sh. The programs of lua.c raise no error, so on WASI, whose C library
 * has these functions only with the exceptions of WebAssembly, an error ends the program.
 */
#ifdef __wasm__
#include <stdlib.h>
#define luai_jmpbuf int
#define LUAI_THROW(state, buffer) abort()
#define LUAI_TRY(state, buffer, code) { code }
#else
#include_next <setjmp.h>
#endif
