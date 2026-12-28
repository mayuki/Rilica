// The one header of the kernel's that a source of libc++ includes (atomic.cpp), with what it uses of it: the numbers of the
// system call by which std::atomic waits.
#ifndef _RILICA_LINUX_FUTEX_H
#define _RILICA_LINUX_FUTEX_H

#define FUTEX_WAIT 0
#define FUTEX_WAKE 1
#define FUTEX_PRIVATE_FLAG 128
#define FUTEX_WAIT_PRIVATE (FUTEX_WAIT | FUTEX_PRIVATE_FLAG)
#define FUTEX_WAKE_PRIVATE (FUTEX_WAKE | FUTEX_PRIVATE_FLAG)

#endif
