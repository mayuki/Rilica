<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# What is supported

What Rilica compiles and what its hosts answer, what they do not, and how one finds out. It is to tell whether a
program can go this way, and what would be worth doing next. How things are made, and why so, is in
[design.md](design.md); this page links there and does not repeat it.

The state is that of `51674b7` (2026-12-28). It was asked of the code and by running it, not taken from memory: [How this
was found](#how-this-was-found) says how, so that it can be done again.

| Word | Meaning |
|---|---|
| **Yes** | Works, with tests |
| **Partly** | Works but for what is named |
| **No** | Is not there. Nothing is decided against it |
| **Not planned** | [Decided against](#decided-against), by the project's owner |

## At a glance

| | | Missing |
|---|---|---|
| C | Yes | Atomic 128 bits; how numbers are rounded ([C, C++ and Rust](#c-c-and-rust)) |
| C++ | Yes, for Linux | Exceptions for WebAssembly |
| Rust | Yes, for Linux | Backtraces, and processes that need `fork` ([C, C++ and Rust](#c-c-and-rust)) |
| Vectors | Yes | Those of the IR whose length a processor decides (SVE), and operations with a mask |
| `arm_neon.h` | Yes | Four small extensions and three kinds of ciphers ([AArch64](#aarch64)) |
| Assembly for AArch64 | Yes | 16-byte atomic operations; what the processor that a program finds does not have |
| Prebuilt static libraries of C | Partly | Those with `setjmp`, constructors or thread-local variables, and more is not planned: 26 of 39 that were tried compile ([Objects of other compilers](#objects-of-other-compilers)) |
| Threads | Partly | Only with addresses of the host |
| Files, memory, sockets, `epoll`, signals | Yes | Small things ([System calls](#system-calls)) |
| Starting programs (`posix_spawn`, `execve`) | Partly | Windows |
| `fork` | Not planned | |
| `dlopen` | No | |
| Settings of a terminal | No | |
| Targets | | Only `wasm32-*`, `wasm64-*` and `aarch64-*-linux-*`: anything else is an error at once |

## How one finds out

What is missing shows in one of these ways, from the earliest to the latest. The tables below name them.

| | What one sees |
|---|---|
| **Error** | `rilica compile` writes no assembly, and lists all that it does not compile with the functions that have it ([What is not compiled](design/compiler-packaging.md#what-is-not-compiled)), or the names that nothing defines. Each function of a file of bitcode counts, whether something calls it or not; of machine code only what something uses |
| **Warning** | It compiles, and names the function that calls what cannot work ([Calls that cannot work](design/compiler-packaging.md#calls-that-cannot-work)). `--unsupported-calls error` makes these errors |
| **`ENOSYS`** | The system call fails, and `the system call N is not supported (ENOSYS)` is written once to the standard error, or to `LinuxSyscallHost.Log` |
| **Refused** | It fails with another error (`ENOTSUP`, `EPERM`, `ENOMEM`), as on a Linux that does not allow it. Mostly nothing is written |
| **Trap** | The program ends with an exception of .NET, in the middle of its run |
| **Silent** | It does something else than natively and says nothing. All that are known are in [Different without a word](#different-without-a-word) |

## The IR

One function was compiled for each instruction, type and intrinsic. What is not named here compiles.

### Instructions and types

| | | On a hit | Where it comes from |
|---|---|---|---|
| `invoke`, `landingpad`, `resume` | For `aarch64-*-linux-*`: [yes](design/compiler-memory-and-calls.md#exceptions-of-the-programs-language). For WebAssembly: no | Error | C++ with exceptions, Rust with `panic=unwind`, C's `cleanup` attribute with `-fexceptions` |
| `catchswitch`, `catchpad`, `catchret`, `cleanuppad`, `cleanupret` | No | Error | C++ for WebAssembly's own exceptions, and for Windows |
| `atomicrmw` with `uinc_wrap`, `udec_wrap`, `usub_cond`, `usub_sat` | No | Error | Hardly anything in C |
| Atomic operations on more than 8 bytes: `cmpxchg`, `atomicrmw`, `load atomic`, `store atomic` | No | Error. The last two compile for a program that one thread runs, and in a function that nothing uses | `_Atomic __int128`, `_Atomic long double`, lists without a lock that keep a counter beside a pointer |
| Integers of more than 128 bits: `udiv`, `sdiv`, `urem`, `srem`, `switch`, conversions from and to floating point, and all intrinsics (`ctpop`, `ctlz`, `bswap`, `abs`, `smax`, `fshl`, `uadd.sat`, `umul.with.overflow` ...) | No | Error | `_BitInt(256)`, which clang allows with `-Xclang -fexperimental-max-bitint-width=256` alone; `--lto` makes such integers, but none of these were met |
| `va_arg` | No | Error | Nothing: clang writes its own code for it, which works |
| `bfloat` | No | Error | `__bf16`, and what of `arm_neon.h` has it |
| Vectors of any length (`<vscale x 4 x i32>`) | No | Error | `arm_sve.h`, `-march=...+sve` |
| `target("aarch64.svcount")` | No | The compiler ends with `LLVM ERROR`, and names no function | `arm_sve.h` with SVE2.1 |
| `x86_fp80`, `ppc_fp128`, `x86_amx` | No | Error | Other targets than those that are read |
| Vectors in memory whose elements are not whole bytes (`<8 x i1>`, `<4 x i4>`, `<3 x i7>`, `<2 x i12>`) | No | Error | Hardly any C: clang writes the integer of all bits. A `_Bool` vector (`ext_vector_type(16)`) that takes the result of `__builtin_convertvector` is one |
| An `ifunc` | No | Error | `__attribute__((ifunc))`, `target_clones` |

Integers up to 128 bits (with division), `half`, `fp128`, vectors of any other type and number of elements, computed
`goto`, `asm goto`, `musttail` and the calling conventions that interpreters use are there.

### Intrinsics

Of 734 combinations of an intrinsic and a type that do not belong to a target, 511 compile. Those that do not are an
error with their name:

| | Which | Where they come from |
|---|---|---|
| Vectors with a mask or a length | `masked.load`, `masked.store`, `masked.gather`, `masked.scatter`, `masked.expandload`, `masked.compressstore`, all `vp.*`, `get.active.lane.mask`, `vscale`, `stepvector` | The vectorizer, for processors that have such instructions; not for plain ARMv8 or WebAssembly |
| Moves of vectors | `vector.reverse`, `vector.splice`, `vector.insert`, `vector.extract`, `vector.interleaveN`, `vector.deinterleaveN`, `vector.compress`, `matrix.*` | The same. For vectors of a known length clang writes `shufflevector`, which is there |
| Integers | `sshl.sat`, `ushl.sat`, `*.fix`, `*.fix.sat`; `*.with.overflow` of vectors | `_Sat`, `_Accum` and `_Fract` of embedded C |
| Floating point | `frexp` (but the function `frexp()` works), `sincospi`; `canonicalize` of vectors; `modf` and `sincos` of `half` and of vectors; **`is.fpclass` of vectors**; `powi` with an exponent of 64 bits | `__builtin_frexp`. The one in bold comes of plain C: a loop with `__builtin_isnormal` or `__builtin_issubnormal`, once it is vectorized. `isnormal` of `<math.h>` works |
| How floating point behaves | `get.rounding`, `set.rounding`, `get.fpenv`, `set.fpenv`, `get.fpmode`, `set.fpmode`, `arithmetic.fence` | `__builtin_flt_rounds`, `FLT_ROUNDS`, `-fprotect-parens` |
| Exceptions | `eh.*`, but `eh.typeid.for` for `aarch64-*-linux-*` | C++ |
| Counters | `readcyclecounter`, `readsteadycounter` | `__builtin_readcyclecounter`. In assembly `cntvct_el0` works |
| Registers and the stack by name | `read_register`, `write_register`, `read_volatile_register`, `sponentry` | `__arm_rsr64`, `register ... asm("sp")`, `__builtin_sponentry` |
| Checks and marks | `type.test`, `type.checked.load`, `annotation`, `ptr.annotation`, `allow.ubsan.check`, `ptrauth.*`, `hwasan.*`, `xray.*` | `-fsanitize=cfi`, `__attribute__((annotate))` in a function, arm64e |
| Code made at run time | `init.trampoline`, `adjust.trampoline` | Nested functions, which clang has not |
| Garbage collectors and other languages | `gcroot`, `experimental.stackmap`, `experimental.guard`, `experimental.deoptimize`, `localescape`, `memcpy.element.unordered.atomic` and its like, `stackguard` | Not C, C++ or Rust |

`coro.*` need not be there: clang makes plain functions of C++20's coroutines first, and they run.

## C, C++ and Rust

| | | On a hit | |
|---|---|---|---|
| C++ without exceptions | Yes | | With LLVM's libc++ as bitcode: `eng/libcxx` builds it for Linux, and wasi-sdk's sysroot has it. Not there are `std::execution::par`, the time zones of `<chrono>`, `std::osyncstream`, `import std`, and with clang 18 and 19 `std::jthread` ([why](design/linux-syscalls.md#the-library-of-c-englibcxx)) |
| **C++ exceptions**, and destructors that run as one passes | Partly | For WebAssembly an error (`landingpad`, `resume`) | [As exceptions of .NET](design/compiler-memory-and-calls.md#exceptions-of-the-programs-language), for Linux on AArch64. One that nothing catches destroys what it passes before `std::terminate` is called. C# gets an `UnwindException` |
| **Rust** with `panic=unwind` (`catch_unwind`) or `panic=abort` | Yes | | On AArch64 Linux, with [`eng/rust`](design/linux-syscalls.md#rust-programs-engrust) as the linker, the standard library built as bitcode (`-Zbuild-std`), and a rustc whose LLVM is not newer than Rilica's (up to 1.98) |
| Rust backtraces (`RUST_BACKTRACE`, `std::backtrace`) | No | Empty, or `unsupported backtrace` | The unwinder reports no frames |
| `std::process::Command` with `uid`, `gid`, `groups`, or `pre_exec`, or with a changed `PATH` for a program named without a path | No | `ENOSYS` | Rust's `std` uses `fork` for these. Other commands work |
| Rust's unstable `carryless_mul` | No | Error (`llvm.clmul`) | |
| `setjmp`, `longjmp` | Yes | | [As exceptions of .NET](design/compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp) |
| Threads, `_Thread_local` | Partly | Warning, then `EAGAIN` | In a program with addresses of the host. One with a memory of its own has one thread |
| Atomic integers, pointers and floating point up to 64 bits | Yes | | With `#pragma omp atomic` |
| `_Atomic __int128` and other values of 16 bytes | No | Error | .NET has nothing that reads or changes 16 bytes in one step ([why no lock](design/compiler-codegen.md#atomic-operations)). For a program that one thread runs loads and stores work |
| `fesetround`, `fetestexcept`, `FLT_ROUNDS` | No | **Silent**; the last is an error | Always to the nearest, and no flags, also with `#pragma STDC FENV_ACCESS ON` and `-ffp-exception-behavior=strict`, which compile |
| `dlopen` | No | Warning, then `NULL` | `dlerror` says `Dynamic loading not supported` |
| A call through a pointer cast to another type | No | Trap | But where only the types of pointers differ. musl's `ftw` is such a call |
| An integer divided by zero, `INT_MIN / -1` | Undefined in C | Trap | A processor for AArch64 gives 0, and `INT_MIN`. Machine code here does so too |
| An atomic operation at an address that is not aligned, as in a `packed` structure | Undefined in C | Trap on Arm64 (`DataMisalignedException`). **Silent** on x64 | On x64 it works within a line of the cache. Across two a load can have a half of each value, which native code did not show. clang 22 writes such a load as any other; clang 18 calls `__atomic_load_8`, a name that nothing defines, where it sees that the field is `packed` |
| The `destructor` attribute | No | Warning by the linker | `atexit` works, and so do the destructors of C++'s static objects |
| `ifunc`, `target_clones` | No | Error. clang 22 ignores the first for musl, with a warning: then it is a name that nothing defines | |
| Nested functions | No | clang refuses them | |
| `__builtin_return_address` | No | **Silent**: 0 | |
| `makecontext`, `swapcontext` | No | Error: a name that nothing defines | musl has none either |
| Inline assembly | Partly | Error with its text | For AArch64, [as machine code](design/aarch64.md#assembly-in-c). For WebAssembly only the reads and writes of a global and empty templates, which kernels have |

## AArch64

### `arm_neon.h` and the other headers

Of the 4,257 functions of clang 18's `arm_neon.h` that it can compile, 3,995 compile. The 262 others are an error:

| Extension | Functions | |
|---|---|---|
| Plain ARMv8, CRC32, RDM, DotProd, I8MM, FP16, AES, SHA-1, SHA-2, SHA-3 | | **Yes** |
| BF16 | `vbfdotq_f32`, `vbfmmlaq_f32`, `vld1_bf16` and all others with `bfloat` | No |
| FCMA | `vcaddq_rot90_f32`, `vcmlaq_f32` | No |
| FHM | `vfmlalq_low_f16`, `vfmlslq_low_f16` | No |
| FRINTTS | `vrnd32xq_f32`, `vrnd64zq_f32` | No |
| SHA-512, SM3, SM4 | `vsha512hq_u64`, `vsm3ss1q_u32`, `vsm4eq_u32` | No |
| SVE, SME | `arm_sve.h`, `arm_sme.h` | No |

Of `arm_acle.h`, `__jcvt`, `__rndr`, `__arm_rsr` and its like, and `__builtin_arm_ldrex` and `strex` are errors.

### Assembly and machine code

`rilica` reads objects for AArch64 and translates them ([Machine code for
AArch64](design/aarch64.md#machine-code-for-aarch64-rilicaaarch64)). Which instructions there are is decided by [the processor
that a program finds](design/aarch64.md#the-processor-that-a-program-finds): ARMv8.0 with CRC32, LSE, RDM, DotProd, I8MM and
FP16, and with AES, PMULL, SHA-1 and SHA-256 where the host has them. Of Arm's 4,485 encodings 1,442 belong to it.

| | | On a hit |
|---|---|---|
| The instructions of that processor that programs may use | Yes, but for the next row | |
| Atomic operations on 16 bytes (`casp` and `ldxp`/`stxp` of two `x` registers) | No | Error: .NET has nothing for it. An object for Armv8.4 or later has plain `ldp` and `stp` in their place, which are [two accesses](#different-without-a-word) |
| Privileged ones (`hvc`, `smc`, `eret`, `msr` of a system's register) | No | Error |
| Those of features that this processor lacks (SVE, SME, SHA-512, SHA-3, SM3, SM4, BF16, FHM, FCMA, JSCVT, FRINTTS, LRCPC, pointer authentication that is no hint, MTE, MOPS, CSSC, `rndr`) | No | Warning, and `SIGILL` when it runs, as on such a processor. Code that asks (`getauxval`) never comes to them |
| How numbers are rounded, small numbers flushed to zero (`msr fpcr`) | No | Error for a constant, else a trap |
| What happened to a result (`mrs fpsr`) | No | **Silent**: always 0 |
| `stxr` without a `ldxr` before it, `msr tpidr_el0` | No | Error |
| The lines of the source | No | Stack traces have the function alone |

SHA-3 works from C (`veor3q_u8`) and not from assembly, since the processor does not say that it has it.

### Objects of other compilers

A static library that gcc or clang has built is translated in the same way (`--machine-code lift`, the default). It is
for libraries without sources: bitcode is smaller and faster.

| | | On a hit |
|---|---|---|
| Calls in both directions, `malloc`, the string functions, variables | Yes | |
| Calls of `printf`, `open` and others with any number of arguments | Yes | |
| `switch` by a table | Yes | Error for two rare forms, where the code does not show which table it is or where it ends. A trap for one that compilers do not write: entries of two bytes that are read at any byte (`ldrh w9, [x10, x0]`) and overlap |
| A function of the program's own named `__stack_chk_fail`, `__cxa_throw`, `__cxa_rethrow` or `_Unwind_Resume` that comes back to machine code | No | Trap: they are taken for functions that never do |
| `setjmp`, thread-local variables (`.tdata`), constructors (`.init_array`), C++ templates (COMDAT) and landing pads | Not planned | Error. Rust's abort-only landing pads (from `extern "C"` functions) are accepted |
| What gcc or clang have in a library of their own: `__int128` division, `long double`, `__clear_cache`, atomic operations out of line | Not planned | Error. The last goes with `-mno-outline-atomics` |
| Functions of glibc alone (`__printf_chk`, which `-D_FORTIFY_SOURCE` makes) | No | Error: a name that nothing defines |

Of 39 static libraries of Alpine 3.22 that were tried, 26 compile with all of their functions. What stops the others:
`setjmp` or `vfork` in libpng, FreeType, Lua, readline, libedit and libarchive; constructors in liblzma, libuv, libxml2
and OpenSSL's libcrypto; thread-local variables in libjpeg; `__clear_cache` in PCRE2; and in Oniguruma a function that
is taken for one that changes the stack.

`--machine-code-missing trap` makes the errors of single functions traps in them, for a library of which one needs only
a part.

## System calls

`Rilica.LinuxSyscalls` has an answer to 159 of the 317 system calls that Linux 6.8 has for AArch64 ([The host of Linux
system calls](design/linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)). The other 158 answer `ENOSYS`; each was
called.

### Answered

| | Calls | But |
|---|---|---|
| Files | `openat`, `close`, `read`, `write`, `readv`, `writev`, `pread64`, `pwrite64`, `preadv`, `pwritev`, `preadv2`, `pwritev2`, `lseek`, `sendfile`, `copy_file_range`, `ftruncate`, `truncate`, `fallocate`, `fsync`, `fdatasync`, `sync_file_range`, `sync`, `syncfs`, `fadvise64`, `readahead`, `memfd_create`, `dup`, `dup3`, `fcntl`, `flock`, `ioctl` | `ioctl` has the size of a terminal and what sockets need, nothing else. `preadv2` and `pwritev2` take no flags (`EOPNOTSUPP`) |
| Paths | `newfstatat`, `fstat`, `faccessat`, `mkdirat`, `unlinkat`, `renameat`, `renameat2`, `linkat`, `symlinkat`, `readlinkat`, `mknodat`, `getdents64`, `getcwd`, `chdir`, `fchdir`, `statfs`, `fstatfs`, `fchmod`, `fchmodat`, `fchmodat2`, `fchown`, `fchownat`, `umask`, `utimensat` | `mknodat` makes pipes (`mkfifo`) and empty files; a device or a socket is `EPERM` |
| Attributes of files | `getxattr` and the 11 others | Always `ENOTSUP`, as from a file system that has none |
| Memory | `mmap`, `munmap`, `mprotect`, `madvise`, `msync`, `brk`, `mremap`, `shmget`, `shmat`, `shmctl`, `shmdt` | `MAP_FIXED` is refused (`ENOTSUP`), and `mremap` always (`ENOMEM`), for which C libraries copy. `mprotect` counts only for mapped files and shared pages |
| Waiting | `epoll_create1`, `epoll_ctl`, `epoll_pwait`, `ppoll`, `pselect6`, `eventfd2`, `signalfd4`, `futex`, `nanosleep`, `clock_nanosleep` | |
| Pipes and sockets | `pipe2`, `socket`, `socketpair`, `bind`, `listen`, `accept`, `accept4`, `connect`, `getsockname`, `getpeername`, `sendto`, `recvfrom`, `sendmsg`, `recvmsg`, `recvmmsg`, `setsockopt`, `getsockopt`, `shutdown` | Descriptors cannot be sent through a socket (`SCM_RIGHTS`). Options that are not known are refused |
| Signals | `rt_sigaction`, `rt_sigprocmask`, `rt_sigpending`, `rt_sigsuspend`, `rt_sigtimedwait`, `rt_sigqueueinfo`, `sigaltstack`, `kill`, `tkill`, `tgkill`, `setitimer`, `getitimer` | [Those that the program sends itself](design/linux-syscalls.md#signals), and in standalone executables [those from other processes](design/linux-syscalls.md#signals-of-other-processes), which depend on the [system](#by-system). `ITIMER_REAL` alone |
| Processes | `execve`, `execveat`, `wait4`, `waitid`, `getpid`, `getppid`, `getpgid`, `getsid`, `exit`, `exit_group`; `posix_spawn` by a number of the host's own | [Not on Windows](design/linux-syscalls.md#other-programs). `execveat` with `AT_EMPTY_PATH` alone |
| Users | `getuid`, `geteuid`, `getgid`, `getegid`, `getresuid`, `getresgid`, `getgroups` | |
| Limits and counts | `prlimit64`, `getrusage`, `times`, `sysinfo` | Of the limits the number of descriptors and the size of core files can be set. The others can be set to what they are, else `EPERM` |
| Scheduling | `getpriority`, `setpriority`, `sched_getscheduler`, `sched_setscheduler`, `sched_getparam`, `sched_setparam`, `sched_get_priority_max`, `sched_get_priority_min`, `sched_rr_get_interval`, `sched_getaffinity`, `getcpu`, `sched_yield`, `membarrier` | [What the system has of it](#by-system). musl uses those of `sched_setscheduler` for threads (`pthread_setschedparam`) and has the functions of their name fail, on Linux too |
| Clocks and the rest | `clock_gettime`, `clock_getres`, `getrandom`, `uname`, `gettid`, `set_tid_address`, `prctl` | `prctl` has the thread's name alone |

### Not there

All are `ENOSYS`. The last column says whether the compiler warns of the C library's function; where it does not, one
learns of it when the program runs. Of the 158 those are named that programs may ask for, and one of each family.

| | Calls | Warned of |
|---|---|---|
| **Copies of the process** (not planned) | `clone`, `clone3` | `fork`, `vfork`, `daemon` |
| **Files** | `splice`, `tee`, `vmsplice`, `name_to_handle_at`, `open_by_handle_at` | Yes |
| | `openat2`, `close_range` | musl has no functions for them |
| | `statx`, `faccessat2`, `sendmmsg` | They need not be: musl goes another way |
| **Events** | `inotify_init1`, `inotify_add_watch`, `inotify_rm_watch`, `fanotify_init`, `fanotify_mark`, `timerfd_create`, `timerfd_settime`, `timerfd_gettime` | Yes |
| | `epoll_pwait2`, `io_uring_*`, `io_*`, `pidfd_*` | musl has no functions for them |
| **Timers and clocks** | `timer_create` and its like, `clock_settime`, `settimeofday`, `adjtimex`, `clock_adjtime` | Yes |
| **Users and sessions** | `setuid`, `setgid`, `setreuid`, `setregid`, `setresuid`, `setresgid`, `setfsuid`, `setfsgid`, `setgroups`, `setsid`, `setpgid` | Yes |
| | `capget`, `capset` | No: no header of musl's has them, and libcap makes the calls itself |
| **Scheduling** | `sched_setaffinity` | Yes |
| | `sched_setattr`, `sched_getattr`, `ioprio_set`, `ioprio_get` | musl has no functions for them |
| **Memory** | `mlock`, `mlock2`, `mlockall`, `mincore`, `remap_file_pages` | Yes |
| | `memfd_secret`, `pkey_*`, `process_madvise` | musl has no functions for them |
| **Between processes** | `semget`, `msgget`, `mq_open` and what goes with them, `process_vm_readv`, `process_vm_writev` | Yes |
| | `get_robust_list`, `futex_waitv` | No. `pthread_mutexattr_setrobust` and `setprotocol` fail |
| **The system** | `mount`, `umount2`, `chroot`, `unshare`, `setns`, `ptrace`, `personality`, `sethostname`, `setdomainname`, `reboot`, `swapon`, `swapoff`, `quotactl`, `acct`, `vhangup`, `syslog` (`klogctl`) | Yes |
| | `pivot_root`, `seccomp`, `bpf`, `perf_event_open`, `init_module`, `landlock_*`, `userfaultfd`, `add_key`, `mbind` and the others for NUMA | musl has no functions for them |

Where a family has a call to begin with (`inotify_init`, `mq_open`), that one is warned of and not the others, which no
program comes to without it. What musl has no function for a program calls by its number (`syscall`), which nothing sees
before it runs.

`eng/musl/unsupported.txt` is the list of what is warned of. `sem_open` is on it too. On Linux it works within the process.
On Windows and macOS it always fails, and so does `shm_open`, of which nothing warns: musl has both as files in
`/dev/shm`, which those systems do not have. (On macOS that was not run.)

### By system

| | Linux x64, Arm64 | macOS Arm64 | macOS x64 | Windows |
|---|---|---|---|---|
| Other programs | Yes | Yes | No | No: `ENOSYS` |
| [Signals from other processes](design/linux-syscalls.md#signals-of-other-processes), in standalone executables | Yes | Yes, except `SIGUSR1` | No | Console events only: Ctrl+C (`SIGINT`), Ctrl+Break (`SIGQUIT`), closing the window (`SIGHUP`), shutdown (`SIGTERM`) |
| Files in memory, locks that other processes see | Yes | Yes | No: SQLite's WAL fails, and every lock is given | Yes; in memory only with addresses of the host |
| Semaphores and shared memory with a name (`sem_open`, `shm_open`) | Yes; the first within the process | No: `ENOENT` | No | No |
| Segments of memory with a key | The system's | Within the process | Within the process | Within the process |
| Sockets, `epoll` | The system's | [By `poll`](design/linux-syscalls.md#where-the-system-is-not-linux) | By `poll` | By `WSAPoll` |
| Interfaces of the network, `AF_NETLINK`, `AF_PACKET`, `cmsg` | Yes, but for a program with a `ProgramNetwork` | No | No | No |
| [A network inside of an application](design/linux-syscalls.md#a-network-inside-of-an-application) | TCP; UDP is the system's | The same | The same, for connections inside alone | The same |
| Modes and owners of files | Yes | Yes | Yes | Only whether a file can be written |
| Pipes with a name (`mkfifo`) | Yes | Yes | Yes | No: `EPERM` |
| The room of a file system (`statfs`) | Yes | Yes | No: `ENOSYS` | Yes, but for the number of files |
| Files without a name in memory (`memfd_create`) | Yes, with seals | A temporary file, without seals (`EINVAL`) | As on Arm64 | The same |
| Copies without the bytes passing the process (`copy_file_range`) | Where the file system can | No: they are copied | No | No |
| Priorities (`nice`, `setpriority`) | A thread's | The process's, of a program that is all of it | No: remembered | The process's, of a program that is all of it, by the five classes of Windows |
| Ways to be scheduled (`pthread_setschedparam`) | What the user may do | Only the ordinary one, else `EPERM` | The same | The same |
| Core files (`RLIMIT_CORE`) | The process's limit, of a program that is all of it | The same | No: remembered | Remembered |
| Memory, load and processes (`sysinfo`) | Yes | Yes | Memory alone | But for the load |
| Symbolic links | Yes | Yes | Yes | Where the user may make them |

### WASI

`Rilica.Wasi` has all 45 functions of `wasi_snapshot_preview1`. `path_link`, `path_symlink`, `proc_raise` and the four
of sockets answer `ENOTSUP`. Threads (`wasm32-wasip1-threads`) are not there: nothing starts one. In objects of
WebAssembly that are not bitcode, vectors (`v128`), exceptions and threads are errors.

## Different without a word

Nothing tells of these, neither when the program is compiled nor when it runs.

| | What happens | |
|---|---|---|
| Machine code for Armv8.4 or later that loads or stores an `_Atomic __int128` | clang writes a plain `ldp` for it, which such a processor does in one step. Here it is two of 8 bytes: with one thread that writes and one that reads, 11,081 of 20,000,000 reads had a half of each value | The instruction is that of any two registers, so that nothing tells it from others. As bitcode, or for an older processor, it is an error |
| `fesetround` | Returns 0, for success, and changes nothing. Round numbers come out as to the nearest | |
| `fetestexcept` | Always 0: no division by zero, no overflow is told | |
| `mprotect` of memory without a file | Returns 0, and the memory stays as it was. A guard page guards nothing | On purpose ([why](design/linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)) |
| A handler for `SIGSEGV` | Is taken and never called: an access near null ends the program with an exception of .NET | |
| A handler for `SIGILL`, `SIGTRAP`, `SIGABRT`, `SIGBUS`, `SIGFPE`, `SIGSEGV`, `SIGPIPE`, `SIGSTKFLT`, real-time signals, or (on macOS) `SIGUSR1`, when another process sends the signal | Is accepted and never called: .NET or the host needs the signal | Handlers do run for these signals when the program sends them to itself. [Signals of other processes](design/linux-syscalls.md#signals-of-other-processes) lists the other differences |
| A handler for `SIGWINCH` on Windows | Is accepted and never called: Windows does not report console resizes | |
| A handler for any signal from another process on Intel macOS | Is accepted and never called: `kill` and Ctrl+C terminate the process | |
| `__builtin_return_address(0)` | 0 | |
| A program that makes machine code (`mmap` with `PROT_EXEC`) | The pages are there, and the first call of what is in them is a trap | A JIT has to be switched off, as PCRE2's |
| A garbage collector that looks through the stack | Misses what is only in a variable of CIL, in a program with a memory of its own. MicroPython loses objects so. With addresses of the host it finds them | |
| A constant that is a signalling NaN (`__builtin_nansf("5")`) of a `float` or a `half` | Is a quiet one, 0x7fc00005 for 0x7f800005, in code and in the program's data. One of a `double` stays as it is | A fault: a constant is a `double` on its way through the compiler |
| `a * b + c` | Is rounded twice, where native code for AArch64 has `fmadd`. `-ffp-contract=off` makes native code do the same | On purpose |
| `expl`, `logl`, `powl` | Have the 53 bits of a `double`. `sinl` and `sqrtl` have all | As in wasi-libc |

## Decided against

By the project's owner. Not to be begun without being asked for:

| | Decided | What was known then |
|---|---|---|
| **`fork`** and what is built on it (`vfork`, `daemon`) | 2026-12-27 | The process is .NET's. A copy of it has one thread of all: those that collect garbage and compile methods are missing, and locks that they held stay held. A trial on Linux worked, but only with a setting of .NET's that is made before the process starts, and by trying until every other thread sleeps; on macOS a copy can start no threads at all. `posix_spawn`, `system`, `popen` and `execve` were made in its place ([Other programs](design/linux-syscalls.md#other-programs)) |
| **More of prebuilt static libraries** than calls with any number of arguments | 2026-12-28 | Those calls alone were chosen of what was missing |

Chosen by the owner as a first stage, and not decided against: [programs inside of an
application](design/linux-syscalls.md#a-program-inside-of-an-application) are run and stopped, and have their streams (2026-12-27).
[A network inside of the application](design/linux-syscalls.md#a-network-inside-of-an-application) was the second (2026-12-28).
Files of a program's own and a limit of its memory are later ones, which wait to be asked for.

Chosen while the thing was made, for the reason given. The owner was not asked, or not for this alone, so each is open
to change:

| | Why |
|---|---|
| Threads only with addresses of the host | In a memory of its own a program has one stack pointer and one set of thread-local variables |
| A call through a pointer of another type is a trap | To allow it cost every call time: `qsort` took 10 to 20% longer |
| `mremap` is always refused | C libraries copy then, and nothing that was tried fails by it |
| No descriptors through sockets, unknown options refused | An error is better than a program that relies on what is not there |
| `setuid`, `setsid` and their like are refused | The process is the application's too |

## What to do next

### What programs ask for

Two counts. The first is of 876 projects: those of Alpine Linux 3.22's `main` for AArch64 (C and C++ mostly, linked
with musl) that have machine code, but for 37 whose packages come to more than 8 MB. It says how many have a program or
a library that **refers to** a function of the group. Whether the program is of use without it is not said: many have
another way. The second is what was found with some 25 large programs that were built with Rilica and run.

| | Projects of 876 | Programs that were tried and stop there |
|---|---|---|
| `fork` (not planned) | 306 (35%) | git's `merge`, `stash`, `repack`; a shell's `a \| b` and `$(a)`; CPython's `subprocess`; PostgreSQL as a server |
| `setuid` and its like | 160 (18%), 143 of them with `fork` | None |
| `setsid`, `setpgid` | 159 (18%), all with `fork` | None |
| Settings of a terminal | 128 (15%) | None tried: editors, shells that are typed into, `less` |
| `dlopen` | 120 (14%) | PostgreSQL's PL/pgSQL, Valkey's Lua (goes when linked into it), extension modules of CPython |
| `setrlimit`, of which the descriptors and core files are there | 77 (9%) | CPython's tests |
| `inotify` | 33 (4%) | libuv's tests |
| `mlock` | 28 (3%) | None |
| `sched_setaffinity` | 19 (2%) | libuv's tests |
| `timerfd` | 15 (2%) | None |
| `timer_create` | 13 (1%) | None |
| `splice`, `tee` | 12 (1%) | None |
| `sched_setscheduler`, `sched_setparam`, which musl itself refuses | 12 (1%) | None |
| `fetestexcept` and its like; `fesetround` | 3; 0 | None |

459 of the 876 (52%) refer to nothing of all this. (384 of the 876, 44%, install signal handlers. These are supported,
so the table does not list them.) Of the others, some need one thing alone: 31 `dlopen`, 21 the settings of a
terminal, and 20 something among the small system calls (those from `setrlimit` on, and those for the administration
of a system). Before `statfs`, `mkfifo`, `getpriority`, `fchdir`, `sysinfo` and the others beside them were there, 394
referred to nothing that was missing, and before the exceptions of C++, which 98 (11%) have, 412.

Alpine's `community` has more C++ than its `main`: 1,523 of 4,425 projects with machine code (34%) need libstdc++, by
what their packages depend on.

### A proposal

Nothing of this is decided. It goes by the counts above, and by what the work is taken to be.

1. **C++ exceptions and Rust's unwinding.** The largest gap without a workaround. Both work now
   ([how](design/compiler-memory-and-calls.md#exceptions-of-the-programs-language)). Where nothing throws, they cost no
   measurable time in realistic programs, and up to 9% (JIT) or 35% (Native AOT) in small loops around a call that may
   throw.
2. **Settings of a terminal** (`tcgetattr`, `tcsetattr`), without which no program reads keys as they are pressed. On
   Windows the console has them in another shape.
3. **`dlopen` of what was compiled with the program**: a module that is in the same assembly, found by its name. It
   would do for PostgreSQL's and Valkey's modules. A module compiled by itself is a larger question: its functions, its
   memory and the symbols that it shares with the program.
4. **Small things**: `is.fpclass` of vectors, which plain C comes to; `sem_open` and `shm_open` on Windows and macOS.
5. **`inotify` and `timerfd`**, other programs on Windows, and the rest of `arm_neon.h`: each when a program asks for
   it.

## How this was found

- **The IR**: a file of LLVM's textual IR with one function for each instruction, type or intrinsic, each compiled
  alone by `rilica compile`, so that one error hides no other. `rilica compile` says all that a program lacks, so a
  program of one's own is asked in the same way.
- **`arm_neon.h`**: a C function that calls each function of the header with its own types, by clang 18.1.3 with all
  extensions for which it makes code.
- **Machine code**: three words for each encoding of `src/Rilica.AArch64/A64Encodings.g.cs` for the processor that
  programs find, given to `rilica` in a function of their own.
- **System calls**: the numbers of Linux 6.8's `asm/unistd.h` for AArch64 without those of the `switch` in
  `src/Rilica.LinuxSyscalls/LinuxSyscallHost.SystemCalls.cs`; then a program that makes each of those by `syscall`. The
  table of what is warned of is `eng/musl/unsupported.txt`, against a program that calls the others.
- **What is silent**: small programs, run by Rilica and by `qemu-aarch64-static`, and their output compared.
- **The counts of projects**: `nm -D --undefined-only` of all files for AArch64 in Alpine's packages, put together by
  the project that a package is of (`APKINDEX`, `o:`).

A change that adds something of this, or takes it away, changes its row here.
