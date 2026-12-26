/* Has every thread of the process call a function, for what Linux keeps for each thread and POSIX has for all of them (the
 * user, a limit): by a signal, whose handler they call it in. Here the host keeps such things for the whole program,
 * and one call is enough. */
#include "libc.h"

void __synccall(void (*func)(void *), void *ctx)
{
	func(ctx);
}
