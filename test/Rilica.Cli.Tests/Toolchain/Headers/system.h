/* Types of the C library, of which a description has those that the library uses. */
#include <signal.h>
#include <stdio.h>
#include <sys/time.h>

/* (musl has fields that are macros too: sa_handler, si_pid) */
int act(const struct sigaction *action, siginfo_t *info);
int wait_until(struct timeval *time, FILE *log);
struct timer { struct timespec due; fd_set files; };
