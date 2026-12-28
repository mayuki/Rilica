# musl and the host of Linux system calls (`eng/musl`, `Rilica.LinuxSyscalls`)

*Part of the [Rilica design documentation](../design.md).*

## musl for Linux on AArch64 (`eng/musl`)

A program that knows nothing of WebAssembly, and most know Linux on AArch64, is compiled for
`aarch64-unknown-linux-musl` and linked with musl. `eng/musl/build.sh` makes the sysroot: the headers, `crt1.o` (and
`crt1-reactor.o`, for a library), and `libc.a` as an archive of bitcode, one member for each C file of musl 1.2.5. The
sources are fetched, checked against a hash that the script has, and not kept in the repository. musl's own `configure`
and `Makefile` are not run: what they do for the C files is to make three headers and to name the directories to
include.

What musl has in assembly for AArch64, the files under `eng/musl/arch` and `eng/musl/src` have in C, and they take
the place of musl's files of the same name:

- **A system call** (`syscall_arch.h`) is a call of `__rilica_syscall(n, a, b, c, d, e, f)`, a function that is not
  defined and so is imported: the one thing the library asks of its host, unless its `malloc` is the host's (below).
  Everything of the library goes through `__rilica_call_host` before that, by whose name and type lifted machine code may
  call it as well: it has a thread that is new to the library join it, and the handlers of [signals](#signals) called.
- **Signals** (`sigaction.c`, `pthread_cancel.c`, `syscall_cp.c`) are musl's but for who calls a handler: the library
  does, when the host has answered a system call so.
- **The atomic operations** (`atomic_arch.h`) are the compiler's; `a_crash` is a trap, since address 0, which musl
  writes to, is memory here. **The thread pointer** (`pthread_arch.h`) is a variable, `__rilica_thread_pointer`, of
  which each thread has its own where the pointers of a program are addresses of the host. A program that reads the
  register itself gets the same of a function that is here for it (`__rilica_get_tp.c`).
- **The start** (`crt1.c`): the host calls `_start_c` with the address of what Linux leaves on the stack of a new
  process. The constructors are those the linker lists (`__wasm_call_ctors`), since `.init_array` is something that
  only a linker of machine code makes. `main` is called by its name, because a call through a pointer of another
  type is a trap here.
- **The start of a library** (`crt1-reactor.c`), a program without `main`: `_initialize` takes the same address, does
  what `__libc_start_main` does before it calls `main` (`__init_libc`, the constructors) and returns; another call of
  it does nothing. It is an object of its own beside `crt1.o` and no member of `libc.a`, as in wasi-libc: `crt1.o`
  refers to `main`, each of the two has the one function that runs the constructors, and which of them is linked says
  what the program is.
- **The threads that call a library.** The host says in the auxiliary vector (`RILICA_AT_THREADS`, a type that Linux
  does not have) that any thread may call. `_initialize` then does what `pthread_create` does before the first thread
  that it starts: it makes the locks of the standard streams, and tells the library that there are threads
  (`libc.need_locks`), before a constructor runs. The thread pointer is looked at where it is read and before each
  system call, and a thread that has none joins the library there (`__rilica_join_thread`, `__set_thread_area.c`): it
  gets a `struct pthread` with a number of the host's (`gettid`) and room for the values of its keys, in memory that the
  host is asked for with a number that is no system call's (`RILICA_THREAD_AREA`). musl's own list of threads is for
  those that it starts, and the caller's are not on it. What goes through that list reaches none of them:
  `pthread_key_delete` leaves the values that other threads have for the key, which a key that is made after it, and has
  the same number, begins with there.
- **A library that was not started** says so. Without its start there is no thread's structure for `errno` to be in and
  no size of a page, and `errno` would be a word somewhere at the end of the memory. So where a thread has no thread
  pointer and the library expects no other thread, the host is asked with another such number (`RILICA_NOT_STARTED`),
  which it answers with an exception: that `Initialize` was not called, or that a program is one thread's. A function
  that needs neither (`strlen`, and [the host's `malloc`](#a-malloc-that-is-nets)) works without the start, and so
  what a constructor would have set is not missed there.
- **The threads that a program starts** (`pthread_create.c`) are described in a section of their own
  ([Threads that the program starts](compiler-memory-and-calls.md#threads-that-the-program-starts)).
- **How another program is started** (`posix_spawn.c`), on which `system` and `popen` are built: one more number that is
  no system call of Linux's (`RILICA_START_PROGRAM`) tells the host all of it at once ([Other
  programs](#other-programs)).
- **Where the stack is** (`pthread_getattr_np`), which a program asks that ends a recursion itself (CPython) or looks for
  pointers in its stack. musl asks `mremap` for the pages below the first thread's stack one by one until it gets
  another error than "no memory", which it never does here. A program with a memory of its own has the bounds from the
  linker's layout (`__stack_low`, `__stack_high`). One whose pointers are addresses of the host runs on the stack of
  the host's thread, and asks the host for them, with a third number of that kind (`RILICA_STACK_BOUNDS`). The system
  tells them of the thread that asks. A thread that the program has started asks when it begins, and what it learns is
  kept for the others; of any other thread than the one that asks the answer is `ENOTSUP`.
- **The names of machines** (`network/lookup_name.c`, `network/getnameinfo.c`) are musl's files with one question more: the
  host is asked before a server is ([Sockets, and what waits for them](#sockets-and-what-waits-for-them)).
- **Multiplying and dividing complex numbers** (`__muldc3`, `__divdc3` and those of `float` and `long double`),
  which a compiler takes from its own library and musl does not have.

**What does not work** on the host is marked in the headers of the sysroot, so that a call of it is told when the
program is compiled ([Calls that cannot work](compiler-packaging.md#calls-that-cannot-work)). `eng/musl/unsupported.txt` is the list: what
the host does not serve, as warnings: a copy of the process, timers, another user, the administration of the system, and
starting a thread where one runs the program (an `error:` line of the list is for what the library does not define; it
has none now). `build.sh`
puts the attribute in front of the declaration where it stands in the header it installs, so a function is marked under
the conditions (`_GNU_SOURCE`) under which it is declared; the library is compiled with the headers as they were. clang
takes such an attribute on a function's first declaration only: a declaration after the header's would not do, a function
that two headers declare (`setgroups`) is on the list with each, or a program with both would not be compiled, a
program that declares a listed function by itself before it includes the header is not compiled by clang, and `vfork`,
which clang for C declares itself, is declared under another name with the symbol's (`__asm__`) and a macro. What the
host learns goes from the list: a test calls every function of it and says which works.

Where musl has a function in C as well as in assembly (`sqrt`, `fma`), it is the C that is compiled, but for `memcpy`,
`memmove`, `memset` and `memcmp`: the first three are .NET's, as clang makes them of a call in a program (Blocks,
above). The library is compiled without clang knowing its functions, so `fwrite` and the others call its own; the C of
`memcpy` takes about 38 instructions for a few bytes, in jumps that a processor guesses wrong. `memcmp`, whose C
compares byte by byte, calls `rilica.memory.compare`, a name that the compiler has a method of the runtime for
(`Ops.CompareBlocks`): the first byte is compared where the call is, then up to 15 at once without a jump on what they
are or how many, since those of a sort are predicted as badly as their order is, then 16 at a time, and .NET's vectors
compare 64 or more. So a program that is linked with this library needs a Rilica that knows the name. All of the
library is compiled without a report; what stays undefined in it is `setjmp` and `longjmp`, which musl has in assembly
and [the linker makes](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp). A `long double` has 128 bits, and musl's `printf` and
`strtod` compute every number as one, in software (Values, above): writing a `double` takes 0.2 microseconds and
reading one 0.6 to 1, against 0.15 and 0.06 to 0.08 with glibc's on the same x64 processor.
Its `sinl` and `sqrtl` compute all 113 bits; its `expl`, `logl` and `powl` are the functions of a `double`, as in
wasi-libc.

### A `malloc` that is .NET's

A program whose pointers are addresses of the host (`--address-model host`) has its memory from .NET's `NativeMemory`,
which is the allocator of the process's own C library, in place of musl's. Nothing is said for it but the model:

```sh
rilica compile library.bc sysroot/lib/crt1-reactor.o sysroot/lib/libc.a \
  --address-model host --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls ...
```

`libc.a` has these functions twice: musl's, and in `eng/musl/src/host` those that are the host's (`malloc`, `calloc`,
`realloc`, `free`, `aligned_alloc`, `malloc_usable_size`; musl's `reallocarray`, `memalign` and `posix_memalign` call
them). The second ones say that they are for programs with addresses of the host ([The
linker](ir-and-linker.md#the-linker-rilicalinker)), so the linker finds them first in such a program, and knows no function's name for
that. They also take the place of what musl defines weakly: its `malloc` is such, in a file that its other functions
need. In a program with a memory of its own nothing of them is there, and musl's `malloc` is what it was: a block of
the process's would have no address in that memory.

musl is made for a program that brings a `malloc`: what the library allocates for the program (`strdup`, `getline`,
`fopen`) comes from the same functions, and the members of `libc.a` with its own are not linked. What musl allocates
for itself alone (`atexit`, a time zone) it takes by names of its own, `__libc_malloc` among them, and a program that
needs those has musl's allocator beside. The functions are calls of `Rilica.LinuxSyscalls` but for the rules that are
C's: a product that is too large, an alignment that is none, `errno`. They take no lock of the host's and no part in
its system calls.

**Another `malloc` than that.** A program with functions of its own of these names has those, each by itself, and the
library allocates with them. One that has `malloc` and `free` and not the others keeps its blocks to itself, as with
musl's: `calloc` clears a block of its `malloc`, `aligned_alloc` for more than 16 bytes finds no memory, and `realloc`
of a block ends the program, since how large the block is only the program knows. (A program with a `malloc` and
without a `free` of its own, which gives its blocks back all the same, gives them to the host's `free`, which natively
is a crash as well.) With `sysroot/lib/malloc-musl.o` as one more object of the link, the functions are musl's own.

| ns for a `malloc` of 100 bytes and its `free`, on each thread | 1 thread | 2 threads | 4 threads |
|---|---|---|---|
| musl's | 180 | 830 | 1,730 |
| .NET's | 19 | 19 | 21 |
| .NET's, aligned to 64 | 70 | 210 | 440 |
| The same C compiled for the host (glibc) | 9 | 11 | 11 |

(The least of three runs, on 4 processors of a virtual machine.) On an Apple M4, macOS's `malloc` in the place of
glibc's, by the least of five runs:

| ns for the same on macOS | 1 thread | 2 threads | 4 threads |
|---|---|---|---|
| musl's | 101 | 512 | 1,347 |
| .NET's | 17 | 19 | 19 |
| .NET's, aligned to 64 | 46 | 168 | 347 |
| The same C compiled for the host | 14 | 13 | 14 |

On the virtual machine zstd's `ZSTD_compress` for 1 KB, which allocates a context in each call, takes 142 µs on each of
four threads with musl's and 8 with .NET's; SQLite, which allocates less, takes the same with both.

**Whose a block is.** A block that `malloc`, `calloc` or `realloc` gave, or a function that uses them (`strdup`), is one
of `NativeMemory.Alloc`: .NET code may give it back with `NativeMemory.Free` or have it made larger with
`NativeMemory.Realloc`, and what it allocated with `NativeMemory.Alloc` a function of the library may free. That is not
so for **aligned blocks**, those of `aligned_alloc`, `memalign` and `posix_memalign` for more than 16 bytes:
`NativeMemory` has a function of its own to free such a block (`AlignedFree`), and what it documents is that the two
kinds are not to be mixed. C's `free` and `realloc` tell them apart and take both, so an aligned block of the library's
goes back to the library's `free` (`--export free`), and a block of `NativeMemory.AlignedAlloc` is not to be given to
the library. A block of the library's that musl allocated for itself is nobody else's either way.

**How `free` tells them apart** (`HostAllocator`): the aligned blocks are in a table. Nothing is written before a block
to say what it is, as allocators that align do: what is before a block of `NativeMemory.Alloc` is not the library's to
read. An aligned block is allocated at a multiple of 64 at least, so three of four other blocks are none by their
address, and until a program has asked for a first aligned block, no block is looked up. The table is why an aligned
block costs more, on several threads above all.

**How large a block is** (`malloc_usable_size`) is what the allocator below .NET says: `NativeMemory` is the C library's
`malloc`. The function to ask is `malloc_usable_size` on Linux and `malloc_size` on macOS, which .NET asks itself where it
makes an aligned block larger, and `_msize` of `ucrtbase.dll` on Windows. On Linux and macOS the name is looked up in the
process as a whole, so an allocator that is preloaded in the place of the library's answers for its own blocks. Of an
aligned block it is the size asked for, which the table has. Where the system has no such function the call throws a
`NotSupportedException`. (Tried on Linux, with glibc and with musl, and on macOS.) A program that counts its memory asks at each
`malloc` and `free`, as QuickJS does, and on Linux the answer takes less time than to tell the garbage collector that the thread is away and
back: glibc's function and musl's read a few words and take no lock, so they are called without that (`SuppressGCTransition`). QuickJS takes a tenth
less time to put strings together. Windows' `_msize` and, for a large block, macOS' `malloc_size` take a lock of the heap, and are called in the ordinary way.
The two calls are in methods of their own, since the JIT prepares the frame for an ordinary one when a method is entered, whether it is made or not.

**One heap for C and .NET.** The process has these blocks among its own, .NET's among them. An error of the C code's
with them (a block that is freed twice or was never allocated, a write past its end) damages the heap that .NET itself
allocates from, as with a native library: the process ends at once, or goes wrong later and elsewhere. musl's own
checks more of its blocks at each `free` and ends the program there, and in a memory of the program's own (without
`--address-model host`) such an error stays in that memory: a library that is not trusted with the process belongs
there.

## The host of Linux system calls (`Rilica.LinuxSyscalls`)

`Rilica.LinuxSyscalls` answers `__rilica_syscall` as the kernel answers a process that makes no copy of itself. It is
named after what it receives, as `Rilica.Wasi` is, and has nothing to do with the Linux kernels that this toolkit
compiles.
It has the shape of the host of WASI: a static method that the program is compiled to call (`--import
env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls`) and that finds its `LinuxSyscallHost` by the thread, and
a `LinuxSyscallHost.Run` that returns the exit code.

- **Numbers and structures** are those of AArch64, which are Linux's generic ones (`LinuxSyscallHost.SystemCalls.cs` is the
  table). An error is the negative of its number, also one of the host's own work. A system call that is not there
  answers `ENOSYS`, and is told once to `LinuxSyscallHost.Log` with its number.
- **The start.** `Run` writes the arguments, the environment and the auxiliary vector (the page's size, 16 random
  bytes, the user, [what the processor has](aarch64.md#the-processor-that-a-program-finds)) into pages of the program's memory and calls the start with their address. There is no `AT_PHDR`
  and no vDSO: the program has no headers in memory.
- **A library** has no end. `LinuxSyscallHost.Initialize` calls its `_initialize` with the same block, once, and its
  caller then calls what it exports inside `LinuxSyscallHost.Enter` (or on any thread, one at a time, where the host
  is `LinuxSyscallHost.Default`). What it prints stays in the buffer of its `stdout` until that is full, since nothing
  calls `exit`: the library calls `fflush(NULL)` in a function of its own, or its caller ends it by calling musl's
  `exit`, which is always linked and has only to be exported (`--export exit`): `linux.Run(_ => Exports.exit(0))` runs
  what was registered with `atexit`, writes the buffers, and returns the code. Nothing of the library is to be called
  after that. A function that calls `exit` or `abort` itself throws `LinuxExitException` to its caller.
- **A library that starts itself** (`--address-model host --start
  Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls`) needs none of this from its caller. `LibraryStart` makes
  one host for all such libraries of the process, puts it into `LinuxSyscallHost.Default`, where a system call of any
  thread finds it, and calls the library's `_initialize`. The library is then a part of the process as a native
  library is: it sees the process's environment variables, its standard streams, and its files, whose paths are the
  process's own (`RootDirectory` is `LinuxSyscallHost.FileSystemRoot`, which is `/` but on Windows, and
  `CurrentDirectory` the process's as it was at the start). A caller that wants less, or another output, sets
  `LinuxSyscallHost.Default` before the first call: that host is used as it is. (A library that has its host in its own
  assembly has it for itself: [One assembly with all that it uses](compiler-packaging.md#one-assembly-with-all-that-it-uses).) The host of a thread (`Run`, `Enter`)
  goes before `Default`, so a library that is called from a function that a program running there calls is to be given
  its own (`LinuxSyscallHost.Default.Enter()`) for the time.
- **Memory** is behind `ProgramMemory`, one class for each address model. For a program with a memory of its own it is
  that `LinearMemory` after what the linker laid out (`Module.MemoryMinimum`), which grows up to its `Maximum`. The break
  has 1 MiB to grow in, and pages (`mmap`) come after it: the first run of free ones that is long enough, cleared, or
  new ones at the end. For programs with addresses of the host (`new LinuxSyscallHost()`) pages are the operating
  system's, which gets back what it gave for a request when the program has unmapped all of it; what is unmapped of it
  before that is only noted, since Windows takes no part back and a page of the system may be larger than the 4 KiB the
  program is told. There is no break: it would be one for all the libraries of the host, and each one's C library would
  take it for its own. musl's allocator maps pages where it is refused. In both there are pages of the program's alone and
  shared ones, and none at an address the program names, nor huge ones (`MAP_HUGETLB`: `ENOMEM`, as from a system that
  has none set aside). `mprotect` counts for pages that are the system's own mapping, of a file or shared; for all others,
  and on Windows for shared ones without a file, it says yes and changes nothing. With addresses of the host it finds a
  hole in a range (`ENOMEM`) only where it is in what the host gave at once. `mremap` says that it has no memory, for which
  musl copies.
- **Shared pages without a file** (`mmap` with `MAP_SHARED | MAP_ANONYMOUS`) are for a program and the processes that it
  makes, and are the system's own such pages on Linux (x64 and Arm64) and on macOS with Apple silicon, so that a process
  made of this one has them in common with it. A program with a memory of its own has them in it: the system puts them in
  place of the memory's own pages (`MAP_FIXED`), and those are there again when the program has given back all that it asked
  for at once. A page of the system's may be several of the program's (16 KiB on macOS), and is shared as a whole, so
  such a range begins and ends with one. Windows makes no process of another, so there they are pages as any others, and
  nobody else has them. What the program does not need for now (`MADV_DONTNEED`) stays in them, as on Linux, since
  another process may read it yet. The host knows which addresses are shared (`ProgramMemory.IsShared`); a futex at one of
  them is still for the threads of this process alone.
- **Segments of memory with a key** (`shmget`, `shmat`, `shmctl`, `shmdt`) are the system's on Linux for a program that
  has what is around its process (one that starts by itself, a library that does): any process that knows the key and
  may do so has them too, `ipcs` lists them, and one that is not removed (`IPC_RMID`) is there after the program's end.
  PostgreSQL relies on just that to find out whether another server still uses its directory. Where a program unmaps the
  middle of one, Linux counts what is left as attached twice (`shm_nattch`), and here the part stays until all of it is
  given back. For any other program, which is to know nothing of other processes, and on Windows and macOS (which has 4
  MB of them in all as it is delivered) the host keeps them itself (`OwnSegments`), and they end with it. A segment that
  such a program asks for twice is at one address, where Linux has it at two, and is given back as often as it was asked
  for, by `shmdt` or by `munmap` of all of it. What `mprotect` said of its pages is over when it is asked for the next
  time. Its mode is asked as Linux does, but one that the program asks for only to read it (`SHM_RDONLY`) can be written
  to. In neither can the program say where it is to be (`EINVAL`), and `SHM_EXEC` changes nothing.
- **A file in memory** (`mmap` of a descriptor) is there on Linux, on macOS with Apple silicon and, for programs with
  addresses of the host, on Windows: the operating system's own mapping, shared (`MAP_SHARED`) or private. A program with a
  memory of its own has it in that, in place of the memory's own pages, as it has shared pages. What the program
  writes to a shared one is in the file and in every process that maps it at once, as with a native program, which
  SQLite's write-ahead log is built on. It may go beyond the file's end, and what is there can be used when the file
  has grown (`ftruncate`); an access before that, after the last of the system's pages that the file has a part of, ends the
  process (`SIGBUS`), as it ends a native one. `msync`, `mprotect` and `madvise` of its pages are the system's; where those are
  larger than the program's, `MADV_DONTNEED` of a part of one in a private mapping is refused (`EINVAL`), for the system
  would drop what was written beside it too. A place in the file that is no multiple of 4 KiB is refused
  (`EINVAL`), as is one to be written of a file that was opened to be read (`EACCES`). `mremap` stays refused: SQLite
  then goes on with reads and writes where `PRAGMA mmap_size` is set and the file grows. Any other program is refused
  (`ENODEV`): on Windows one with a memory of its own, since a file is put there only into room that was set aside for just
  that, at multiples of 64 KiB, and anywhere one whose memory is not guarded, which is no matter of pages.
- **What macOS does otherwise with such a file**, and what becomes of it here. Its pages are of 16 KiB and the program's
  of 4: a page of the system's allows what any of the program's pages in it is to allow (`SystemPages`), so a write to a
  page that `mprotect` made one to be read only goes through where one beside it may be written. To read a file into a page that maps
  the same place of it, or to write it from there, never returns there, and the process cannot be ended any more: a
  transfer to or from mapped pages goes through a buffer. And `madvise` with `MADV_DONTNEED` does not drop what the
  program changed in a private mapping, as it does on Linux, so it is refused there (`EINVAL`).
- **What Windows does otherwise with such a file.** It maps a file from multiples of 64 KiB only, so what is before a
  place that the program asks for is mapped with it. Pages for what the file does not have yet are a matter of the
  kernel's own calls (`NtCreateSection`, `NtMapViewOfSection`), and become the file's when these are told that it has
  grown (`NtExtendSection`): the host does so when the program writes to the file or sets its length, and when it asks
  for its length (`fstat`), as a program does that expects another process to have made the file longer. An access
  before that ends the process there too. What `mprotect` says of such pages the host keeps for each until they are the
  file's, for Windows takes it of no page before that. A mapping may begin after the file's end: Windows has none from
  there, so all from the last place on that it can map the file from is mapped with it. Three things cannot be had: a
  mapping that is private, or of a file that was opened to be read, reaches no further than the file does at the time, and
  is refused (`EINVAL`) where it begins after that; so is any of an empty file; and a file cannot be made shorter while
  any process has it mapped (`EBUSY`).
- **Where a range of a file is kept** is asked of Linux alone. `fallocate` gives a range its place there, so that a later
  write finds one; elsewhere the file is made as long, which is all that a program sees of it until the disk is full, and
  what else can be asked for (`FALLOC_FL_PUNCH_HOLE` and so on) is refused (`EOPNOTSUPP`), as by a file system that has
  none of it. `sync_file_range` has a range begin to be written there; elsewhere it does nothing, but for one who
  waits for the end of it, for whom all of the file is written.
- **A wrong pointer** given to a system call answers `EFAULT` where it leaves the program's memory. With addresses of the
  host only one near null can be told (below 64 KiB), and with a read or a write any that the system finds; any other is
  read and written as the program's own access would. In both the host knows which of the pages that are the system's own
  mapping the program may not write to, or not read either (`mmap`, `mprotect`): what it does there itself would end the
  process, so each call says whether it reads (`ProgramMemory.GetSpan`) or writes (`GetWritableSpan`), and answers `EFAULT`
  for those. A call that transfers as much as it can does so up to such a page (`CountAccessible`), and so does each that
  reads, of a pipe or a socket too, where Linux may say `EFAULT` and keep what there is to read. It does not know which
  pages are after a mapped file's end: what the host does there itself ends the process, where Linux says `EFAULT`.
- **Several threads** may make system calls of one host, since libraries share it and each is called on whichever
  thread, and since a program starts some. The host answers one at a time what is about its own state: which descriptors
  there are, mappings. What may have to wait is answered beside the others: a sleep, `sched_yield`, a futex, a lock
  on a file, all reads and writes, and all that is done with a socket or a pipe
  ([Sockets, and what waits for them](#sockets-and-what-waits-for-them)). So are the clocks, which threads ask often,
  and all that the system is asked about files and their paths (`stat`, `open`, `close`, `unlink`, `fsync`). That
  takes Windows long, and .NET does not have a lock go to whoever waited longest for it: threads that asked for files
  again and again kept the host's to themselves so, and `getppid` beside six of them took up to 1.8 s there.
  Only a call whose path is of a descriptor (`/dev/fd/5`) keeps the lock to its end, but for an `open` that waits,
  since the number may be another's otherwise.
- **Threads that change the same name** (`mkdir`, `unlink`, `rename`, `link`, `symlink`) do so one after the other, in
  all programs that the process runs, and one of them is told that it did. Linux and macOS see to that themselves.
  Windows opens a file and renames or deletes what it has opened, so that two threads can both have done it: other
  processes there may still be told so. What does not change a name does not wait for it.
- **A name that is replaced** (`rename`) is there all the time for the programs that the process runs. Windows has
  moments without either file, some of 15 ms, also where one takes the place of another in one step, and puts no
  directory in the place of another at all, which are two steps then. So a call there that finds nothing while a thread
  renames, whatever that is, asks once more when none does, for which it waits for what is under way, and only other
  renames wait for it. Other processes may still find nothing for a moment.
- **The place in an open file**, and whether it is written behind its end (`O_APPEND`), are the operating system's: the
  host reads and writes by calls that use them, and counts none of its own. So they are common to all that have the same
  open file, among them other processes, as a shell's commands have that share one output (`{ a; b; } > file`). Windows
  has such a place too, but nothing that a file is opened with says to write behind the end and to read anywhere: there
  the host keeps that, and asks for it with each write. A read or a write at a place of the call's own (`pread`,
  `pwrite`) moves the file's place there, and the host puts it back: threads of the process never see that, another
  process that has the same open file may. A `pwrite` to a file of `O_APPEND` writes behind the end, whatever place it
  names, as on Linux. Windows and macOS would write where it says, so there the host writes as `write` does and puts
  the place back. On macOS another thread that uses that very file's place meanwhile may meet that: a `read` finds it
  moved, and what a `read`, a `write` or an `lseek` makes of it may be undone. A pipe among the files (`mkfifo`) is one
  of the system's as well, with `O_NONBLOCK`. Its `open` waits for the other end, which another thread of the program
  may open meanwhile.
- **A standard stream that is a file** (`program < file > other`) is a file for the program, with its length, its number
  and its place (`lseek`), and can be mapped and locked. It is so where the process's own stream is one; a stream that
  the caller sets (`StandardInput` and the like) is only read or written, one byte after the other. The process's own
  stays open when the program closes it. Output and errors that go to one open file (`> out 2>&1`) have its place and
  `O_APPEND` in common, on Windows too, where the host asks whether they are one. Of a terminal or a pipe `fstat` tells
  what the system does; on Windows it says no more than which of the two it is.
- **Several descriptors of one open file** (`dup`, `dup2`, `dup3`, `fcntl` with `F_DUPFD`) are several numbers of one
  thing of the host's: they have the place in the file and `O_APPEND` in common, the system knows one descriptor of
  them, and that is closed with the last. The standard streams are such things too, so a program can put a file in the
  place of its standard output and take that back, as a shell does. The close of one of several ends the locks that the
  process has on the file, as POSIX has it. Those that are to be closed for another program (`FD_CLOEXEC`) are not given
  to one that the program starts ([Other programs](#other-programs)). A program has as many descriptors as Linux gives a
  process at most, and may set itself a limit (`RLIMIT_NOFILE`).
- **What is written to a descriptor from a file** (`sendfile`) goes through a buffer of the host's, to whatever kind of
  descriptor it is. It is here for the programs that know no other way (nginx, as its own configuration has it), and
  saves them a call, but no copy. A copy from one file to another (`copy_file_range`) is Linux's own where that can do
  it with the two, since some file systems let both have the same blocks; else it goes the same way.
- **A file without a name** (`memfd_create`) is the system's on Linux, with its seals. Elsewhere it is a temporary one
  that has lost its name, and what would seal it is refused (`EINVAL`), as by Linux for a file that is not in memory:
  nothing would keep others from it. Flags that came later than those two (`MFD_EXEC`) are refused there too, which
  programs know from older kernels.
- **The room of a file system** (`statfs`, and `statvfs` and `df` by it) is what the system says of it. What kind it is
  Linux tells by a number and the others by a name, so it gets the number that Linux has for that name, or 0. Windows is
  asked by the kernel's own call (`NtQueryVolumeInformationFile`), since those above it want the path of a volume or do
  not know a share; it does not say how many files there can be, which is 0 then as for some of Linux's. A pipe, a
  socket and what only the host has are on file systems without room, as on Linux.
- **A futex** is what musl's locks wait on: `FUTEX_WAIT` returns when another thread wakes the address, when its time is
  over, or at once where the word is not what the thread saw there, and between that look and the wait no wake is missed
  (`AtomicWaiters`, which has the threads that wait by the address, and is the wait of WebAssembly's threads as well). A
  thread that is to be moved to another address (`FUTEX_REQUEUE`, for `pthread_cond_broadcast`) is woken instead, looks
  at what it waits for and waits there. In a program with a memory of its own a wake wakes nobody, and a wait without a
  time would never end, and is an exception instead.
- **What a library has for a thread** (`RILICA_THREAD_AREA`) is native memory: 240 bytes, and 1 KiB more in a library
  that makes keys (`pthread_key_create`). Nothing says that a thread of .NET's ended; its thread-static variables are
  then nobody's, and one of them holds an object whose finalizer frees the memory. So it is given back at a collection
  after the end, and 50,000 threads one after the other leave the process as large as 20,000 did.
- **Files** are under one directory of the host (`RootDirectory`), which is the program's `/`; without it there are
  none. A path is followed by its text, and one that leaves the root is refused (`EACCES`), also where Linux would
  stay at the root (`/..`). Only where the system's own root is the program's (`FileSystemRoot`) does it stay there as
  on Linux. As with WASI a symbolic link of the host is followed wherever it leads: this is no
  sandbox against a directory that has links out of it. A descriptor of a directory is its path as well: where the
  directory is given another name, or a link is put in its place, what is opened by the descriptor (`openat`) is what
  has the path then.
- **A path that ends in a slash** (`file/`, or `file/.`) is that of a directory, and the answer for anything else is an
  error (`ENOTDIR`), as POSIX has it. The system is given paths without that end, so the host looks for itself. A
  symbolic link at the end is followed then, also by a call that takes the link itself otherwise (`lstat`). Only a
  directory can be made (`mkdir`) or be renamed to what is not there by such a path.
- **Links that the program makes** (`symlink`, `link`) are the file system's, and `unlink` and `rename` treat a
  symbolic link as what it is, whatever it leads to. The host's system follows a link by its own paths, and by names
  that change as directories are renamed. So where the root is one directory, a link that is given from the root on
  (`/etc`) or has a `..` is refused (`EPERM`, which programs know from file systems without links): the program could
  make itself a way out of the root by it, and no look at the text could tell. With `FileSystemRoot` there is nothing
  to leave, and every link is made. Windows lets only some users make symbolic links (`EACCES`), and has other ones for
  directories than for files: what the link leads to when it is made decides. One that is made before the directory is
  there is a file's for good, and does not lead into the directory: `stat` answers `EACCES`, and `opendir` and `chdir`
  `ENOTDIR`.
- **The mode of a file** is the system's on Linux and macOS: that of what is made (`open`, `mkdir`), and `chmod`. The
  mask of the program's `umask` is the process's where the program is all of it, so that the programs that it starts have
  it too. Elsewhere it is the program's own, since that of the process is every other thread's too, and .NET's: the
  process's holds until the program sets one, and then a new file gets what that takes from its mode by a `chmod` after
  it. Windows keeps of a mode whether anyone may write the file (its attribute "read-only"), where `chmod` says so and
  not where the file is made; and such a file can be renamed, replaced and removed here, as on Linux. `access` answers
  what the system does, on Windows by that attribute alone. Extended attributes there are none (`ENOTSUP`).
- **Users.** A program that has the process's surroundings (one that starts by itself, a library that does) is of the
  process's user on Linux and macOS: `getuid`, `getgroups`, `stat` and `chown` say and do what the system does, and
  `getpid` tells the process's number, on Windows too. For any other, and on Windows, there is one user (1000), who
  may not do everything and whose is all that there is: `chown` to that one works, and to another is refused
  (`EPERM`). The number of its process is 1. No program changes its user (`setuid` fails).
- **How much the program leaves to others** (`nice`, `setpriority`) and how it is scheduled (`pthread_setschedparam`).
  On Linux both are a thread's, whatever the documents say of the process, so the system is asked for every program and
  library that has the process's surroundings, with the number that it has for the thread: the program knows its threads
  by .NET's numbers, and each notes the system's as it begins. macOS has a priority for the whole process, whose lowest
  is 20 and is 19 to the program. So it is asked there for a program that is all of it, and for a library the host only
  remembers what was said: other code in the process has not asked to be slower. Windows has six classes of priority and
  no numbers. A program that is all of the process gets the one next to its number, but for the highest, which keeps the
  user from the machine, and is told the number that it has said. There, and on macOS, only the ordinary way to be
  scheduled is there, and a program that asks for one in real time is told that it may not (`EPERM`), as an ordinary
  user is on Linux. `sched_setscheduler` and the three beside it fail in musl itself (`ENOSYS`), since they would be a
  thread's, and are marked.
- **The memory of the machine** (`sysinfo`, and `sysconf(_SC_PHYS_PAGES)` by it) is the system's, also in a container,
  as Linux itself tells it. A program with a memory of its own is told of no more than that may grow to: programs take a
  part of what there is for their buffers. One that has not the process's surroundings is not told what else the machine
  does, its load and its processes.
- **What is left of a program that a signal ends** (`RLIMIT_CORE`). Servers and keepers of secrets (`ssh-agent`,
  `gpg-agent`) set the limit to 0 as they start, and some end where that is refused. For a program that is all of its
  process it is the system's limit, which the programs that it starts get too; the host remembers it for any other. The
  other limits (of the memory, of the processor's time) would be .NET's as well, and are refused (`EPERM`) but where
  they are set to what they are.
- **A barrier for all threads** (`membarrier`) is .NET's (`Interlocked.MemoryBarrierProcessWide`). musl has another way
  where there is none: it sends every thread a signal and waits until all have taken it, which here a thread that
  computes does only at its next system call.
- **The machine's name** (`gethostname`, `uname`) is the system's to such a program as well, and `rilica` to any other.
  Nobody else knows a machine by that name, but servers look for the address of their own as they start; so the host
  answers it itself, with 127.0.0.1 (`::1` where only IPv6 is asked for), also to a program without the network.
- **The times of a file** (`utimensat`, and `utimes` and `touch` by it) are set as finely as the file system keeps them,
  100 nanoseconds on Windows.
- **The files of Windows** are in no one directory, so a program that is to have all of them, as a library that starts
  itself has, is given `LinuxSyscallHost.FileSystemRoot` for a root. Its `/` then holds the drives, and `C:\Users\x` is
  `/C:/Users/x`, which is how `getcwd`, `realpath` and `readlink` tell it. `/UNC/server/share` is a share of another
  machine, `/tmp`, which C libraries know by that name, the directory for temporary files (`TMP`, as it was when it was first
  asked for), and `/dev` has what programs are told to write to; there is nothing else (`/etc/passwd` is not found). Upper
  and lower case are the file system's matter. Under a directory that is given as a root nothing of this holds.
- **`/dev` on Windows** has `null`, which takes what is written to it, and `stdin`, `stdout` and `stderr`, also as
  `fd/0` to `fd/2`. To open one of the three is to have one more descriptor of the same (`dup`), as on macOS: what
  `access_log /dev/stdout` writes comes behind what the program has written there, and how the file is opened
  (`O_TRUNC`, `O_APPEND`, `O_NONBLOCK`) changes nothing for the descriptor that there is. Linux opens a file anew by
  such a name, and writes over it from its beginning. `stat` tells what `fstat` does, and none of these can be made,
  renamed or taken away. Other descriptors have no name: one may be somebody's connection, which nobody is to have by a
  path. Nor is there a `/dev/tty`, a `/dev/urandom` (there is `getrandom`) or a `/proc` (but for one file, see below).
- **`/dev` on Linux and macOS** is the system's, but the numbers in it are the process's and not the program's: the
  system's `/dev/fd/5` may be a file of .NET's own. So `/dev/stdin`, `/dev/stdout`, `/dev/stderr` and `/dev/fd/N`, and
  on Linux `/proc/self/fd/N`, lead to what the program has by that number, also after a `dup2` and where C# code has
  put a stream in its place (`FindDescriptor`). They are opened as the system opens its own: a file on Linux anew,
  with a place of its own in it, and on macOS as a `dup`. What only the host has is a `dup` everywhere. A directory of
  a number (`/proc/self/fd/5/name`) is known by its own names from there on, since another one may have the number
  later, that directory itself among them. `readlink` tells the path of what is open, as Linux does, also on macOS,
  which has no links there, and of `/dev/stdout`, which on Linux leads to `/proc/self/fd/1`. Where the root is another
  directory than the system's, there is nothing of this but what is in it.
    - A link to one of these (`FollowToDescriptor`) leads there for every call that follows links: images of containers
      have a server's `access.log` lead to `/dev/stdout`. The system would follow it to what the process has by the
      number, and a `truncate` would cut off a file of .NET's or the memory of its compiled code. That is one more
      question to the system for each path of such a call (a `stat` takes 1.6 times as long: 0.9 µs for 0.6). A link that
      cannot be followed to its end is an error (`ELOOP` after 40), and never left to the system.
    - So does a link to their directory (`ln -s /proc/self/fd here`, `here/5`; `/proc/self/root/proc/self/fd/5`,
      `TakeDescriptorBehindLink`). Only a name of digits can be one of them, so other paths need not be asked about:
      with one it takes another question, which is whether the directory before it is in `/proc` at all.
    - By a link to a directory's number with a name behind it (`ln -s /proc/self/fd/5 here`, `here/name`) the system
      still finds the process's own, which is hardly ever a directory (`ENOTDIR`). Every name in the middle of every
      path would have to be asked about. `openat` and `chdir` of `here` work. So is all else in `/proc/self` the
      process's (`cwd`, `exe`).
    - What a program has started with `posix_spawn` opens by such a path is what the program itself has by the number,
      not what an action before has put there (`adddup2`).
    - On macOS the host asks for what is open by its number and not by the path (`HostKernel.DescriptorAt`). All
      processes have one node of a number there: while two ask for `/dev/fd/1` at once, each for its own, `stat` tells
      one of them now and then of the other's kind, or that there is nothing (3 to 5 of 100 times with 12 processes).
      What it tells is then also the mode of the file, as on Linux, and not only what the descriptor is open for. And
      `truncate`, which macOS refuses there, works where the descriptor is open to write.
- **`/proc/self/auxv`** is the auxiliary vector that the program was started with, the same that `getauxval` reads, on
  every system and also where the root is a directory without it. Libraries look there for what the processor has
  (libdeflate, for its CRC-32 and Adler-32), and Linux's own file would tell them of the host's: the bits of x64's
  `cpuid`, taken for AArch64's, or an Arm processor with instructions that Rilica does not compile. It is opened by this
  name, by those of the process's and the thread's number, and by links to these or to their directory (on Linux: elsewhere
  such a link leads nowhere); `stat` and a list of the directory know nothing of it. Beneath is a file without a name (`memfd_create`, elsewhere a temporary one that is deleted at once),
  which is the program's to read alone.
- **A path as Windows writes it** (`C:\data`, `..\x`) is what a user has, and who calls a library. But the same text
  may come from anybody: a server puts what it is asked for behind the name of its directory, once it has seen that no
  `..` leaves that, and `tar` does so with the names in an archive. To a program for Linux `C:` and `..\x` are names
  like any other. So a path is read as Windows reads it only where it is known who wrote it, and otherwise these are
  names here too, which no file has: nothing is found by them (`ENOENT`), and nothing can be made (`EINVAL`).
  - **A program** (`LinuxSyscallHost.Run`, `--executable`) knows what its user wrote by its arguments (`WindowsUser`).
    But who starts a server with `--key ..\tls\key.pem` does not mean that anybody may have `/..\tls\key.pem`. So as
    much as can be is given to the program as Linux has it, and the host need not know it any more.
    - This is done with an argument that is a path, with the value of an option (`--file=C:\x`, `-oC:\x`) and with what
      is behind an `@`. A whole path is one wherever it leads: `/C:/data` for `C:\data`, `/UNC/server/share` for
      `\\server\share`; the program knows it by that for a whole one. `echo C:\x` writes `/C:/x`. An environment
      variable is given so too.
    - A path from a directory (`..\x`) looks like an expression (`.\d`), so there has to be something: a file or a
      directory of that name (`../x`), or the directory for a new one that has an extension (`hls\a.m3u8`,
      `frames\%03d.png`), be it from a directory that another argument names (`-p C:\www -c conf\my.conf`; the first
      few such arguments are tried).
    - Any other argument stays as it is, for nobody can tell what the program does with it: it may take a path out of it
      (`if=C:\x`), or send it to somebody. Where the program opens something by just that text, it is read as on
      Windows. If it is all of the argument, or of the value of an option, and does not leave the directory by a `..`,
      a program may also make other names of it: `sub\x-journal`, or `sub\new/x` once there is such a directory.
    - One that leaves the directory by a `..` and was not there at the start is known by just its text, or a client could
      have names beside it that nobody meant for them. So a program can make `..\out`, but finds no `..\out/x` in it
      (`EINVAL`), and SQLite makes `..\newdb`, but not the `..\newdb-journal` that it needs to write. With a `/`
      (`../out`) all of that is as on Linux.
    - That is so only as long as the program is in the directory that it was started in, and has not gone to any
      (`chdir`), be it the same: a server does that before it opens what it is asked for. It may put the name of that
      directory before the text (`/C:/Users/x/..\data`), as SQLite does with all that does not begin with a `/`.
    - No path is what names nothing (`\`, `C:`, `..\`), nor what begins with one `\`, which is mostly what is quoted.
    - What is left: **a server that never goes to a directory, and serves the one that it is started in**, gives what
      its user named with a `\` in the middle of an argument (`key=..\x`), or before it was there, if it is asked for
      just that. A server's arguments are best written with `/`: the host then has nothing to know of
      them.
    - What the program reads somewhere else, in a file with settings or as something typed, is not known for its
      user's. `/C:/data` is understood everywhere.
    - It asks no other servers for a share than those in its arguments and variables, and that of the directory that it
      was started in: Windows tells a server who the user is, and proves it.
    - What a web server starts for a client (CGI, known by `GATEWAY_INTERFACE`) has that one's words in its arguments
      and variables. So only whole paths are written as on Linux there, nothing is looked for, and no server is taken
      from them. (The same will hold for a program that a program of this host starts, which may have looked through the
      arguments as on Linux. Windows has no such calls here yet.)
  - **A library** has C# code for a caller, which joins paths by `\` (`Path.Combine("data/db", "x.db")`). So `\` parts
    names everywhere in its paths, but for a `..\` behind a `/`, and a path of its caller's may be behind the current
    directory. Whoever gives such a library names that others have written looks through them first, as with any C#
    code, or gives it a `RootDirectory`.
  - **A link** (`symlink`) leads to what is written with a `/`: Windows would follow the `..\..` of an archive.

  (`readlink` of a path that is written as on Windows tells the path as the program has it, as if it were a link to
  there: `realpath` goes from `/` to `/`, and would take all of it for one name.)
- **Names that Windows has no files by** are refused in the same way, whoever wrote them: a stream of a file
  (`file.txt:stream`), a path from a drive's own directory (`C:file.txt`), a drive that is not in the root, what has
  one of `<>"|?*` or a control character in it, and what consists of dots and spaces.
- **Other names of a file.** Windows finds `x` by `x.` and `x `, and `long directory` by `LONGDI~1`, and takes `con` for
  a device (before Windows 11 in every directory). A server that refuses `/deny` to everybody does not know `/deny.` for
  the same. So the host's paths are such that Windows takes them as they are (`\\?\C:\data`), and a file has one name,
  but for upper and lower case, which are the file system's matter. What the user of a program has in its arguments, or
  C# code calls a library with, may have short names: they are given to the program as the long ones, or taken for
  them (`REPORT~1.TXT` may be a file's own name, too, and is that where the first directory has it). So are those in
  what a link leads to. In anything else a short name finds nothing (`ENOENT`). Nothing is made by a name that Windows
  would take for another one (`EINVAL` for `x.`, and for `con` where that is a device), since other programs could not
  even delete that. Windows says itself which names these are (`Path.GetFullPath`), as it differs by its version:
  Windows 11 has files `con` and `con.txt` like any others, but not `nul`. `nul` is `/dev/null` where a user or C#
  code writes just that.
- **What a file is** (`stat`). On Linux `stat` says of a file what the system does (`statx`), but for its owner, who
  is the program's user: the device and the number of a file are its own, so that a program finds that two paths are
  of one file, and `lstat` tells a link. So it is on macOS with Apple silicon (`stat`) and on Windows
  (`GetFileInformationByHandleEx`). Elsewhere, and with a glibc before 2.28, the number is made of the path and a link
  is not told.
- **Locks on files** (`fcntl` with `F_SETLK`, `F_SETLKW`, `F_GETLK`, and the three of an open file, `F_OFD_SETLK` and
  so on) are the operating system's on Linux (x64 and Arm64), on macOS (Arm64) and on Windows, against every other
  process that has the file open, in both address models. A SQLite database can so be written at the same time by a
  program here, by another and by native SQLite, with a rollback journal and with a write-ahead log. A thread that
  waits for a lock does not have the others wait: one of them may have to give it up. The locks are as POSIX has them.
  All threads of the process have them together, so that two copies of SQLite in one process (one of them native, or
  two libraries that each have their own) do not keep each other from a file. And they end when any descriptor of the
  file is closed in the process: SQLite knows that of its own, and the host opens no file besides, but C# code that
  opens and closes the database's file while it is in use (`File.ReadAllBytes`) ends SQLite's locks, as it would those
  of a native one. On other systems every lock is given and none is found held, which is right only while no other
  process writes the file. Of the programs that an application runs each has locks of its own ([A program inside of an
  application](#a-program-inside-of-an-application)).
- **Locks of a whole file** (`flock`) are of the open file and so of all its descriptors together, and have nothing to
  do with those of `fcntl`. On Linux and macOS they are the system's; and on macOS the two kinds are in each other's way,
  so that a program which takes both on one file is refused the second by its own first (`EAGAIN`). Windows has none:
  programs of this host have them among each other, in all processes, as a lock on one byte that no file reaches (at
  2<sup>63</sup>), and one for reading that is to be one for writing is given back for a moment, as on Linux.
- **What the locks of Windows do otherwise.** They are taken at the very places of the file that the program names, so
  that a program of Windows' own sees them, and SQLite locks the same ones on both systems. But a lock is a handle's
  there and not the process's, and is given back only as it was taken; so the host keeps what the process has locked,
  and changes that as POSIX says. What is left of the difference: to read or to write a range that another process has
  locked for writing is refused (`EBUSY`), and to write one that is locked for reading; a lock for reading that is to
  be one for writing, or one for writing of which a part is given back, is not held for a moment, and where another
  process is faster then, the call returns only when that one has given it back (other threads go on with their locks
  meanwhile, and one that asks for the same range is refused it, `EAGAIN`); and of a lock that
  another process has `F_GETLK` tells that there is one, of the range that was asked for and nobody's (`l_pid` is -1).
  A wait is the host asking again, a millisecond apart after the first few times. And within the process, what opens
  the file without the host, C# code or a native SQLite, is one like another process: it is kept out, and ends no lock.
- **To give a file the name of one that is open** (`rename`), as programs do that write a file anew, works on Windows
  too: whoever has the old file open keeps it. .NET's `File.Move` refuses it, so the host asks for it itself.
- **To give a directory another name** (`rename`) puts it in the place of an empty one too, which .NET's `Directory.Move`
  refuses. On Linux and macOS it is the system's call. On Windows the host gives the empty one a name of its
  own first and takes it away when the other has its place (`HostDirectory`), and has to know before that it is not the very directory that is renamed, nor in it: `inner` and
  `INNER` are mostly one, and so are a name and its short form, or two ways through a link. Names do not tell, so what is
  compared is the number that the file system has for each (`GetFileInformationByHandleEx`), and names, in upper or lower
  case, only where it has none. A directory that is given its own name written otherwise is then called that, whatever is
  in it. Where Windows refuses the change, as it does while a file in the directory is open, the empty one gets its name
  back. A link whose name another link or a file is given goes the same way.
- **.NET's own lock on a file.** .NET takes one with `flock` on each file that it opens: a file that the program only
  has open would be locked by that for every program that uses `flock`, and one that another process has locked could
  not be opened. So the host opens files itself on Linux and macOS (`HostKernel.Open`). C# code that has a file open at
  the same time, with any `FileShare`, is in the way of the program's `flock(LOCK_EX)`, whichever process it is in, and
  fails to open one that is so locked. On macOS that is so for the locks of `fcntl` too, which Linux keeps apart from
  them: C# code that opens a database's file while it is in use is in the way of it there.
- **Signals** are those that the program sends itself and that its timer has come: [Signals](#signals). Other processes
  can be sent any ([Other programs](#other-programs)).
- **A console of Windows** is text of UTF-16, and its bytes are of a code page that is seldom that of UTF-8. The host
  reads and writes the text (`ConsoleStream`), so that a program's UTF-8 is shown and typed whichever code page there
  is, and a line ends with a line feed as a terminal's does. To set the code page would be less to write, but it is the
  console's: every program in the same window has it, also when this one has ended or was killed. The same is so
  for [WASI](runtime-and-wasi.md#the-host-of-wasi-rilicawasi).
- **Escape sequences in a console of Windows** (`ESC [1m` and the others that every terminal of Linux knows) are shown as
  characters until the console is told to take them, and that is a setting of the console's too
  (`ENABLE_VIRTUAL_TERMINAL_PROCESSING`). A program that [starts by itself](compiler-packaging.md#a-program-that-starts-by-itself) sets it, but
  as little as it can (`ConsoleEscapes`): with the first text that has the escape character, so that a program without such
  sequences leaves the console alone, and until it ends, by itself, by a .NET exception that nobody catches or by Ctrl+C.
  Whether it is still set is looked at with each text that has one, because the program of a pipe that ends first
  (`a | b`) puts back what the other needs yet; a sequence that the other has written in two parts is shown as characters
  where that comes in between. What another program has changed of the console meanwhile stays. A process that is killed, or
  that .NET ends at once (`Environment.FailFast`, an access violation), leaves the console as it is then. In a process that is
  not the program's, a library's host or one that a caller makes, the console is the caller's, and nothing would tell when
  to put it back: there the caller sets it. A host of one's own (`--main`) that keeps the process alive at Ctrl+C registers
  its handler where `ProgramStart` gives it the host. One from before that is called when the console was put back
  already, and sequences are characters from then on. Consoles before Windows 10 do not know the setting, and show the characters.
- **The standard streams, the clocks, the random bytes and how to sleep** are the process's until they are set. A
  standard stream is a terminal to the program where it is one of the process's, so that musl writes line by line, and
  has the terminal's size (`TIOCGWINSZ`); nothing else of a terminal can be asked or set. What is written to a pipe
  that nobody reads any more is refused (`EPIPE`), or ends a program that [starts by
  itself](compiler-packaging.md#a-program-that-starts-by-itself). The standard input is read as the program asks for it, without .NET's
  `Console` between, which would wait for a whole line and keep what the program did not take: one that waits for the
  next character (`poll`) would not be told of it. How much there is to read of it is not told (`FIONREAD`: `ENOTTY`).
  The time that processors have worked (`CLOCK_PROCESS_CPUTIME_ID`, on which `clock` is built, that of a thread,
  `getrusage` and `times`) is the system's count for the process, with all that .NET and other code in it did, and so
  are the memory and the rest that `getrusage` tells. Windows counts of that only the most memory and the pages that
  were not there, which are the process's for a thread too, and nothing of children. On macOS all the time of a thread
  is that of its own code. Where a `TimeProvider` is set, the time is that of it instead and the rest is 0, so that a
  run can be repeated.

### Signals

A program has its handlers called for what it sends itself (`raise`, `kill`, `pthread_kill`, `sigqueue`), for its timer
(`setitimer`, `alarm`) and for a pipe that nobody reads (`SIGPIPE`), and can block signals, wait for them (`sigsuspend`,
`sigtimedwait`), read them from a descriptor (`signalfd`) and be ended by them. It is so in both address models, and on
Windows as on Linux: a signal here is the host's own thing, and none of the system's. What the process is sent from
outside goes to .NET as before.

**A handler runs where the program makes a system call**: before the call is made, while it waits, or when it is done.
Nothing can interrupt a method of .NET's in its middle and have it call another. A signal that comes is noted
(`LinuxSyscallHost.Raise`), a thread that waits is woken, and one that computes finds it at its next system call.

**And where it reads what a handler may have written.** A loop that computes until a handler says stop (`while (!stop)
step();`, a database's check for a time limit) makes no system call. C has a handler write to variables that are
`volatile sig_atomic_t` or atomic, and to no others that the program reads elsewhere. So the compiler puts a call
before each read of a volatile or atomic variable, whatever its type (`SignalLooks`; not of the function's own, unless
its address goes elsewhere), of `__rilica_look_for_signals` in `sigaction.c`: that looks at a variable of the
library's, whose address the host got with the first handler and to which it gives another number whenever a signal
has come that another thread than the one that sent it may take. Only then it makes a system call, one that does
nothing. Without `sigaction` in the program nothing is put anywhere. With it, that variable is looked at in place, a
load and a jump that is not taken, and the function is called only where it is another number than 0: PostgreSQL's
queries take the time that they took without. (The function is small enough for the JIT to put it in line, but in a
large function the JIT does that only until its budget is spent. Lua reads such a variable at each call of a function
and each return, and an eighth of what `fib` ran were these calls.) There is no look in every loop: it would cost the
short ones, and what a handler writes for a loop to see is volatile or atomic by C's rules. (So a loop that reads
nothing of the kind and calls nothing, `for (;;) { }`, does not end where a handler would end the program itself.)

Machine code does not say what is volatile. There it is before the loads by which a loop waits
([Other threads and the system in machine code](aarch64.md#other-threads-and-the-system-in-machine-code)).

The library has one such variable for all threads, and the one that sees it first may not be the one that the signal
is for. So the number stays until no thread has a signal to take, and each thread keeps the one for which it has
looked last (`signals_seen`). A signal may stay for long, where its thread makes no system call and reads no such
variable: until then a read costs the others 2 to 5 ns more, and not a system call each time (150 ns). When the
program ends the number stays too, so that every thread that computes ends where it looks next. A thread of the host's
that is new to a library does not look before its first system call: it has no signal to take until then.

**The library calls it.** The host cannot: the address of a handler is a number of the program's, and the types of the
functions behind such numbers are known to the compiler alone. So the host answers the system call with a number that is
no answer (`RILICA_SIGNAL`), and musl's side (`eng/musl/src/signal/sigaction.c`) asks which handler it is, calls it with
`rilica.call.by.registers`, says that it has returned, and then answers what the system call gave, or makes it once more.
A program that never names `sigaction` has nothing of this but two comparisons in each system call. The library says in
`rt_sigaction` that it can do this (a fifth argument), also where a program makes that call itself (`syscall`, `svc`), so
its handler is called as well. The host takes a handler from nobody else (`ENOSYS`): a program without musl never gets that
answer, and one that has musl but not `sigaction` has nothing that would call the handler. Naming `sigaction` anywhere is
enough for that. It is not put into every program with `syscall`, since each read of a volatile or atomic variable looks
for signals where it is.

**What is as on Linux.** Each thread has a mask and what was sent to it alone. The rest is for one thread that does not
block it: one that waits for just that signal (`sigwait`), or else the oldest of those that wait and the one that sends
it. That one is woken, and the others leave the signal to it (`ThreadGroup.LeaveTo`), as they may end a system call
before it is awake. A first thread that waits to be told to end (`while (!got) pause();`) would wait on if the handler
ran on the sender's thread. Where none waits that can be woken (all compute, or are in a stream that the caller has
set), the first that looks takes it, and the next wait of each ends for it: one of them may have looked just before,
and be about to wait, which nobody sees yet. A thread that has taken one and does not take the others any more (it
waited for one with `sigwait`, or its handler blocks them) leaves them to the other threads. A signal below 32 that comes
twice before it is taken comes once, those from 32 on are queued. While a handler runs its signal is blocked and what
`sa_mask` says, `SA_NODEFER`, `SA_RESETHAND` and `SA_SIGINFO` do what they do, and what the handler leaves in
`uc_sigmask` is the mask afterwards. Of several that come at once the handler of the highest runs first, as Linux puts
one on top of the other. The calls that wait with a mask of their own (`ppoll`, `pselect`, `epoll_pwait`, `sigsuspend`)
have it for just as long. A call that has moved some bytes says how many; one that has not ends with `EINTR`, or begins
anew with `SA_RESTART` where Linux does that: reads, writes, connections, locks of files, the `open` of a pipe that has
a name, waits for other programs and futexes without a time do, `poll`, `select`, `epoll`, sleeping and a socket with a
time (`SO_RCVTIMEO`, or `SO_SNDTIMEO` for what sends and connects) do not. A signal without a handler ends the program
with 128 and its number, in a process of its own also while it computes; those that would stop it are refused.

**Ending a wait** (`SystemWait`, `WaitInterruption`). What a thread waits in is .NET's own (a futex, a sleep, the host's
own descriptors), which is woken as any other, or a call of the system's (`read`, `poll`, `flock` of a descriptor of the
system's on Linux and macOS). Only a signal of the system's ends such a call. The host takes one that nobody else in the
process has a use for (`SIGSTKFLT` on Linux, or one of real time where that is in use; `SIGEMT` on macOS), when a thread is
to be woken for the first time. Its handler is `abs` of the C library: a handler has to be machine code that can run
wherever the thread is, which no method is, and that one does nothing but to look at its argument. Without `SA_RESTART`
the call ends with `EINTR`. Two things make that right:

- A signal that comes just before the thread is in the call would end nothing. So the thread says when it goes in, looks
  after that for what has come, and is sent the signal again, after 100 µs or 1 ms and then every few milliseconds, until
  it has seen why. What has come by then does not keep it from making the call: Linux ends a wait, and does what needs
  none whatever has come, so a `write` to a pipe with room never gives `EINTR`. `poll` and the like look once first.
- One that comes just after the call would end one of the application's own. So a thread that leaves waits for who is
  sending it a signal, and makes a system call that does nothing, by whose end the signal has come.

A thread that finds nothing to take makes the interrupted call again, as Linux itself does. `connect` too: an attempt
over a network goes on meanwhile and the next call waits for it, while a socket of this machine waits for room in the
queue of the other side, and `poll` would say at once that it is connected. The system counts the time of a socket
(`SO_RCVTIMEO`) from the beginning in each call, so a thread is not woken for a signal that it blocks.

A native thread that calls a library and blocks that signal is not woken, and native code that sets what the signal does
back to the default, after the host took it, has the next one end the process. On Windows the host's own descriptors and locks
look by themselves whether the wait is to end; a read of a console or a pipe looks every 10 ms, once the program has a
handler. A call that waits for one of the host's own descriptors may have to wait once more, because what came was not
enough or another thread took it. If a signal came with it, the call looks for what it needs that once, and ends then.

**The timer** is .NET's clock on a thread of the host's (`DueWork`), and not the pool's, which a program that computes on
all of its threads would keep waiting. It begins with the first timer that is set.

**A descriptor that signals are read from** (`signalfd`, `SignalQueue`) keeps none: they stay where they are until
somebody takes them, be it a `read` of it, `sigwaitinfo` or a handler. What `poll`, `select` and `epoll` wait for is a
counter (`eventfd`), the system's on Linux and the host's own elsewhere, so nothing that waits for descriptors has to
know of signals. The host has it count for as long as a signal has come that the descriptor is for, and looks at that
anew whenever one comes (once more too for each that comes while others are there, which `EPOLLET` tells of) or was
taken.

**A failing instruction** is a signal natively. `__rilica_fault(signal, code)` of the library is that for one that is known
to fail when the program is compiled: the handler runs there and then, and a program that asks what the processor has
jumps away from it (`siglongjmp`). Where it returns, or there is none, or the signal is blocked, the program ends with an
exception that says so. An access to an address that is not there stays an exception of .NET's.

**What is not so.**

- A loop that neither makes a system call nor reads a volatile or atomic variable is not interrupted, be it by a handler
  that jumps out of it (`siglongjmp`).
- Signals from other processes, and `SIGCHLD`, do not come. (The program can send any: [Other
  programs](#other-programs).)
- Timers of the processor's time (`ITIMER_VIRTUAL`, `ITIMER_PROF`) and `timer_create` (`ENOSYS`).
- On Windows a timer goes off with a tick of the system's clock, which is every 15.6 ms unless the process asked for
  more. A signal is late by up to that, or more where the machine is busy, and a timer of 10 ms goes off as rarely.
- A handler runs on the stack that the thread is on: `sigaltstack` is noted, and told again. The registers in the context
  (`uc_mcontext`) are 0.
- What is written to the standard output is not interrupted.
- A signal goes to a thread that waits before one that computes, where Linux prefers the first thread: that one would take
  it later.
- A descriptor of signals is ready for every thread once one has come for a thread (`pthread_kill`), where on Linux it is
  so for that thread alone. A `read` by another waits on, or says that there is nothing (`EAGAIN`). So another thread that
  goes back to waiting for the descriptor (`epoll_wait`, `poll`) is told at once each time, and keeps a processor busy
  until the first has read its signal.

### Sockets, and what waits for them

Sockets, pipes, counters (`eventfd`), `poll`, `select` and `epoll` are there on Linux, on Windows and on macOS (Arm64),
in both address models. On Linux they are the system's own; on the other two the host makes Linux's out of what the
system has ([Where the system is not Linux](#where-the-system-is-not-linux)). A program inside of an application can have
[a network that is not the system's](#a-network-inside-of-an-application).

**On Linux** (x64 and Arm64) a call is passed on. Where the host has one object of .NET's for all numbers of an open
file, each number that the program has of a socket, a pipe, a counter or an epoll is a descriptor of the system's, also
after a `dup`, and a call is passed on with that in its place. What a program relies on is so what the kernel does:
which descriptors share `O_NONBLOCK`, what an epoll still watches when one of two descriptors is closed, when an edge is
told again (`EPOLLET`), what a half-closed connection says. An implementation over .NET's `Socket` would have to make
all of that again, and it does not show what `epoll` needs to know. AArch64 and x64 have nearly all numbers and
structures of these calls in common. `struct epoll_event` they do not (12 bytes on x64, with the data at 4), nor the
numbers of some flags of `open`.

What is not simply passed on:

- **What the program has closed leaves its epolls at once.** Linux has that happen when nobody has the open file any more.
  But a process that is started has a copy of all descriptors until it runs its program, and in one process the application and
  other programs start some too, of which this program knows nothing. Its epoll would tell it of a connection that it has
  closed, with a pointer to what it has freed. So the host has the epolls leave it before it closes the last descriptor of
  one (`KernelDescriptor.Close`). Three cases are left to Linux, and are told of as long as such a process has its copy, or the
  application the descriptor: a number that is watched, was copied (`dup`) and is closed before the copy, which the epoll
  cannot be told of by another number; an epoll that was copied and whose first number is closed; and the real standard
  input, which stays open in the application.
- **The network is the caller's to give.** `LinuxSyscallHost.HasNetwork` is false for a host that a caller makes, as such
  a program has no files without a `RootDirectory`. Without it a socket of any family but `AF_UNIX`, a name of
  `AF_UNIX` that is no path (Linux's abstract names, which every process sees, and which Linux chooses for a `bind`
  without one and by `SO_PASSCRED`), what tells of the network's interfaces (`SIOCGIFHWADDR` and so on), and the names
  of machines (below) are refused (`EACCES`, told once to `Log`). What stays within the program is always there: `socketpair`, pipes, counters, and
  sockets under a path of its files. A path is one of those also where another program listens at it: a program that has
  all files (`/`) can talk to the system's services that have one, as a container's engine has, without the network. A
  library that starts itself (`LibraryStart`) and a program that does (`--executable`) have the network, as they have the
  process's files; `eng/bench/programs/musl-run` has `--network`.
- **The path of a socket** (`AF_UNIX`) is one of the program's files, and is followed as the others are: `bind` makes it
  under the root, and one that leaves the root is refused. The host's path may be longer than the 107 bytes that an
  address has room for, as the directories of tests and containers are; it is named by its directory then
  (`/proc/self/fd/N/name`). `getsockname` tells the path in the words that the program used for `bind`, and an address
  that comes from a program outside the root comes without a name.
- **Waiting is done beside the host's other calls**, so that one thread of a library can wait for a connection while
  others go on. A signal that .NET uses for itself ends no wait of the program's: the call is made again, with the time
  that is left. One of the program's own does ([Signals](#signals)).
- **What waits for descriptors takes all kinds of them.** The system is asked for its own and for the standard streams
  that are the process's; a file is always ready to be read and written, which `epoll_ctl` refuses (`EPERM`) as Linux
  does. So is a standard stream that the caller has set (`LinuxSyscallHost.StandardInput`), of which nothing tells whether a
  read would wait.
- **A wait for nothing** (`poll` with neither descriptors nor a time, which is what musl's `pause` is) is over when a
  signal comes, and so is a `read` of the signals themselves (`signalfd`). Where nothing is there that could send one
  (the only thread of a program that is not the process, with no timer set) it is answered `ENOSYS`, and does not wait
  for ever.
- **The signal for a connection that is closed** is the host's. The system's `SIGPIPE` would end the process and not the
  program: what is written to a socket is sent with `MSG_NOSIGNAL`, and .NET has the signal ignored for pipes. A program
  that has a handler has it called; one that does nothing about it gets `EPIPE` alone, unless it [starts by
  itself](compiler-packaging.md#a-program-that-starts-by-itself) and is all of its process: that one ends as if by the signal.
- **No descriptors through a socket** (`SCM_RIGHTS`): to send one is refused (`ENOTSUP`), and what another process sends
  is closed, with `MSG_CTRUNC` for the program. The numbers are the program's own, and nothing has asked for it yet.
- **Only options that are known.** Some have a pointer or a descriptor in them (`SO_ATTACH_FILTER`,
  `TCP_ZEROCOPY_RECEIVE`, those of iptables), which the system would follow out of the program's memory. The host has a
  list of those that have not, and refuses any other (`ENOPROTOOPT`).

**The names of machines** (`getaddrinfo`, `gethostbyname`, `getnameinfo`) are the matter of a C library on Linux: musl
reads `/etc/hosts` and `/etc/resolv.conf` and asks the servers by UDP. Windows has neither file, and no program there
found any name. So musl asks the host before it asks a server (`eng/musl/src/network`), with two more numbers that are no
system calls (`RILICA_FIND_ADDRESSES`, `RILICA_FIND_NAME`), and the host asks its system by .NET's `Dns`
(`SystemNames`). Which of them looks a name up depends on the files that the program has:

| The program's root (`RootDirectory`) | Who looks a name up |
|---|---|
| A directory with an `/etc/resolv.conf` in it, or `/` of Linux where there is one | musl, as natively |
| A directory without one, or no root | The system |
| All files of Windows or of macOS (`FileSystemRoot`) | The system |

**A root does not keep a program from the network: `HasNetwork` alone does.** With it, a program in a directory without an
`/etc/resolv.conf` finds every name that the machine finds, those of a company's network too.

- `/etc/hosts` under the program's root goes before either. Windows' own list is the system's, which looks at it.
- On Linux a program finds what a native one with musl does. macOS has an `/etc/resolv.conf` too, whose first lines say that
  most programs do not go by it (`scutil --dns` shows what they do): names of the local network (`.local`), and those of a
  VPN that has servers for some names only, are not found by it.
- A program without `HasNetwork` is refused them: `EAI_SYSTEM` with `EACCES`, which it also gets where
  musl asks for the socket itself. What its `/etc/hosts` has it still finds.
- The addresses keep the order of the system, which has rules of its own for it. musl sorts what it was told by a server.
- A thread that waits for an answer does not have the others wait.
- A signal does not end the wait for an answer: its handler is called with the system call after it. A program that gives
  a lookup a time by `alarm` and leaves it by `siglongjmp` gets there only when the system has answered or given up.
- What asks a server for records of any kind (`res_query`, `res_search`) is musl's alone, and asks 127.0.0.1 where no
  file names a server. The names of services (`http` for 80) are those of `/etc/services`, which Windows does not have
  there, so a program has to give the number.

nginx (HTTP, HTTP/2, a proxy, `sendfile`), Valkey, curl, busybox's `sh`, `wget` and `nc`, and the tests of libuv were run
on it. What fails of libuv's tests that passes on Linux starts a process, waits for a signal, watches a directory
(`inotify`), sends a descriptor, or asks for what the system tells of itself and of priorities. A server that needs `fork` to
run is to be set not to (nginx: `master_process off`).

### Other programs

A program can start others, on Linux (x64 and Arm64) and on macOS (Arm64): by `posix_spawn`, and by what the C library
makes of it, `posix_spawnp`, `system` and `popen`. They run beside it as they would beside a native program; it waits for
them (`wait4`, `waitid`), sends them signals (`kill`), and asks for their groups (`getpgid`, `getsid`). On Windows none
is started (`ENOSYS`).

**Not by `fork`.** The process is .NET's, and a copy of it has one thread of all that it had. The others, which collect
garbage and compile methods, are missing, and so is whoever would give back a lock that one of them held. So `fork`,
`vfork` and what is built on them (`daemon`) stay unsupported, and with them a program that starts others by `fork` and
`execve`: a shell's `a | b` and `$(a)`, git's `merge`, CPython's `subprocess`. An `execve` without a `fork` before it
does work ([below](#another-program-in-the-place-of-this-one)).

**How.** In musl a process that shares the memory of the first does all that is to be done before the other program
begins, one system call after the other. There can be no such process here either. The sysroot has another file in the
place of that one of musl's (`eng/musl/src/process/posix_spawn.c`), which gives the host the path, the arguments, the
variables, the list of what is to be done and the attributes at once, and the host has the system's own `posix_spawn`
start the program (`LinuxSyscallHost.Processes.cs`).

- **The numbers of descriptors are the program's**, and the system knows what they stand for by others. So the host
  does itself what the list says (`posix_spawn_file_actions_adddup2` and so on), on a list of what the program has open,
  and opens the files of the list as it opens any of the program's. Then the system's `posix_spawn` has the other
  process move all that its program is to have, which is what is not marked `FD_CLOEXEC`: first what has a number that
  may be the program's to one behind all of these, then each to its place, so none is written over that is needed yet.
  This process makes no copies, since it would lose its locks on a file (`fcntl`) when it closes one. What it has open
  besides is .NET's, and marked so that no other program has it.
- **The directory** is the program's, which the process's need not be (`posix_spawn_file_actions_addchdir_np`; glibc has
  that since 2.29, and with an older one a program in another directory than the process's starts none, `ENOSYS`).
- **The search in `PATH`** (`posix_spawnp`) is the host's, by the program's own `PATH`, which it may have changed: it
  tries one directory after the other, and what the list says is done once.
- **Signals.** The other program has those blocked that the thread has blocked, or that the attributes say. .NET has
  its process ignore `SIGPIPE`, and the other program would have that from it (`yes | head -1` would not end): it is
  set back, unless the program ignores it itself. What a program that is all of its process ignores (`signal`), the
  process ignores as well, and with it those that it starts: so Ctrl+C ends a command and not the program that waits
  for it in `system`, and who ignores `SIGCHLD` has nothing to wait for (`ECHILD`). The signals that .NET and the host
  need themselves are left alone (`SIGSEGV` and its like, `SIGCONT`, `SIGSTKFLT`, those of real time, and on macOS
  `SIGUSR1`, by which .NET stops threads there). So a program that ignores `SIGUSR1` is right about itself on macOS,
  but one that it starts does not ignore it. To have the process ignore it for just that moment would not do: .NET
  does not send a thread the signal again while it takes one for being on its way, so a thread that computes would
  hold up every garbage collection from then on. What the process was started to ignore already (`nohup`, or a shell's
  `&`) such a program is told, and can end. What it was started to block its first thread blocks, and with it the
  programs that it starts.
- **Who may.** `LinuxSyscallHost.StartsProcesses` is false for a host that a caller makes, since another program is not
  kept to what the host gives this one: it has all files and the network. It is true for a program that starts by itself
  and for a library that does. Where it is false, and where the program has other files than the process
  (`RootDirectory`), the answer is `EACCES`, and `Log` is told once.
- **A library waits only for its own.** The process may have others, those of .NET's `Process` for one, and who has
  started them is to learn of their end. So a wait for any, or for a group, asks for one after the other of those that
  the program has started, every 1 to 16 ms; one for a certain process waits in the system. `kill` reaches no others
  (`ESRCH`). A program that is all of its process is answered as the system does.

What is not as natively:

- **No handler is called** when one ends (`SIGCHLD`). A [signal](#signals) that does come ends a wait for one.
- **A file that the list opens** (`posix_spawn_file_actions_addopen`) is opened by this process. Where it is one that
  the program has locked by `fcntl`, the locks end, and where it is a pipe (`mkfifo`), the program's other threads can
  open and close nothing until somebody opens the other end.
- **`kill(0, ...)` and `kill(-1, ...)`** reach the program and those that it has started, and no others of the group or
  of the user.
- **A stream that the caller has set** (`LinuxSyscallHost.StandardOutput`) is nothing that another program can have. It
  has `/dev/null` there, and `Log` is told. Neither does it have a descriptor of signals (`signalfd`), nor on macOS the
  counters, epolls and sockets of this one: their numbers are closed.
- **In a library** the program's `umask` and the signals that it ignores are not those of the programs that it starts,
  since both are the whole process's.
- **A signal that the process was started to block** and that another process sends stays with the system, also when the
  program does not block it any more: signals from other processes do not come to a program.
- **`SIGTERM`, `SIGPIPE`** and those that are left alone, where the process was started to ignore them: .NET has set
  another action for the first two by then, so the program is told that they are as by default, and ends when it writes
  to a pipe that nobody reads.
- **`ulimit -n`** is higher for them: .NET sets the limit of its process as high as it may be, and they have that.
- **On macOS a wait may miss that a program was stopped or goes on** (`WUNTRACED`, `WCONTINUED`), and then goes on for
  ever. That is rare, and happens where the signal comes just after the program has begun or was stopped, as with a
  native program there.

#### Another program in the place of this one

`execve` and what the C library makes of it (`execvp`, `execl`, `fexecve`) put another program in the place of one that
is all of its process (`--executable`, `--main`). The process stays, with its number and those that it has started, and
.NET is gone from it. A library is refused that (`ENOSYS`), since all that it is a part of would end.

What the other program is to have is as with `posix_spawn`, but the system's `execve` takes nothing that says so. The
descriptors, the directory and the signals of the process itself have to be right before it is called, and then it may
answer with an error. All the while .NET runs: its threads would write into the program's files, or miss a descriptor of
their own (that of the memory for compiled code is one). So on Linux (`HostKernel.Replacement.cs`):

- **A thread that is made for this alone leaves the others' descriptors and directory** (`unshare`, which needs no
  rights for these) and sets its own: nobody else sees any of it. What the program is to have goes to its numbers by way
  of copies that this thread makes, and the process loses no lock on a file (`fcntl`) with them, as it would with one of
  its own that is closed. Where the system forbids that call, as Docker does unless told otherwise, `close_range` does
  the same for the descriptors, and the directory is that of the process for this moment. Where neither is to be had,
  the answer is `EPERM`, and `Log` is told.
- **While the numbers are the program's, .NET must not need one of its own on this thread either.** One method does
  everything from there on. It is compiled for good (`AggressiveOptimization`), calls nothing but addresses of the C
  library's that were looked up before, and is called twice in a way that does nothing first, so that nothing is left to
  be done for it.
- **A signal finds no handler of .NET's in the end.** Those write to a pipe, by a number that may be of a file of the
  program's by then. The thread holds all signals back while it moves the descriptors, but has to let them through
  before `execve`, or the other program would not take them. So the handlers are taken away for that moment, but for
  those of faults and one that does nothing: a signal does then what it does after `execve` anyway. That of a closed
  pipe (`SIGPIPE`) gets such a one, since other threads may write to one just then. The call takes it away.
- **After an error the descriptors and the handlers go back**, and the thread ends. A call that fails takes about
  0.3 ms. A signal that comes in the few microseconds without handlers ends the program or is lost, as it would be if
  the call did not fail.

macOS does all of it in one call (`posix_spawn` with `POSIX_SPAWN_SETEXEC`), but moves the descriptors of the whole
process before it looks for the program. So the program is started beside this one first, suspended, and killed: every
error comes from there. It takes no descriptor that is closed for other programs as the source of another, as it does
for a program beside this one, so those are open for it and are among what it is told to close.

What is not as natively:

- **Locks of `fcntl`** are gone for the other program: they belong to a list of descriptors, and it has another one.
- **`/proc/self/exe`** is `dotnet` for a program that was started as `dotnet program.dll`. One that starts itself again
  that way has to be [a file that the system starts](compiler-packaging.md#files-that-the-system-starts).
- **`fexecve`** works on Linux only.
- **A program that has all descriptors open that the process may have** gets no other in its place (`EMFILE`): what is
  done before takes some.
- **Debuggers** find a process of .NET's by files (`/tmp/clr-debug-pipe-*`, `/tmp/dotnet-diagnostic-*`), which are
  removed before the call. If the other program does not begin after all, they do not find this one any more.

### A program inside of an application

`HostedProgram` runs a program that is compiled for it ([A program that an application
runs](compiler-packaging.md#a-program-that-an-application-runs)) in the process of the application. `RunAsync` is all that most need;
`Start` returns a `RunningProgram`, to which signals can be sent. Such a program has a host of its own for each run,
and is like one that is run by `LinuxSyscallHost.Run` but for the following.

- **What it has** is what a child process would have: the files of the process by their own paths, its environment
  variables, its current directory, its network. `ProgramOptions` says otherwise, and may give it [a network
  inside of the application](#a-network-inside-of-an-application). Its variables and its directory are
  its own, whatever it does to them. Two things are not as with a child: its standard input is empty unless one is
  given, since the console's is the application's to read, and it may start no other programs unless `StartsProcesses`
  says so.
- **It runs on a thread of its own**, which has 256 MiB of stack as a program's that starts by itself, or 8 MiB where
  the system refuses that. `Completion` never goes on on that thread, so what the application does next cannot keep
  the program's stack.
- **Its standard streams are any `Stream`** of the application's (`LinuxSyscallHost.Streams.cs`). Only the
  asynchronous methods of these are called: the bodies of a request and a response in ASP.NET Core have no others, and
  a thread that waits for a task can be woken by a signal or by the end of the program, as nothing can wake one from
  `Stream.Read`. Every write is followed by a flush, for the C library has done the buffering, and whoever is at the
  other end is to see what the program says. No more is read from the standard input than the program asks for, so the
  rest is there for the next reader. Where the program waits for its input beside other things (`poll`, `epoll`),
  nothing can ask a `Stream` whether it has something: up to 64 KiB are read then, and kept for the program, and again
  once it has taken them for as long as an `epoll` watches its input. An output is always said to have room, and a
  write then waits, as one to a pipe does that has room for a part. An `IOException` of a stream's is an error of the
  program's read or write (`EIO`). Any other exception is the end of the program and is told to the application, for C
  knows no error that would say it. Streams that are not given are the process's own. When the program has ended, a
  stream has a second to leave off what it does for it, of which its `CancellationToken` tells it. One that does not is
  still used after `Completion`.
- **How it ends.** `Completion` has the exit code: what `main` returned or `exit` was given, or 128 and the number of
  the signal that ended the program, as a shell says it. A program that writes to a pipe that nobody reads ends so
  (`SIGPIPE`, 141). Where it cannot go on (an access near null, a division by zero, a function that is not there), it
  ends with a `ProgramFailedException`, whichever of its threads did it.
- **Its threads leave it together.** As natively, a thread may work on what another one has on its stack until `exit`
  ends both. Here it goes on until its next system call, and would write into the stack of a thread that has left its
  functions, or read an address there and use it: the application would end by that. So a thread that is to leave waits
  until all the others are to as well (`LinuxSyscallHost.LeavesTogether`). It does so in a filter of the exception by
  which it leaves, which .NET asks before it leaves any function, and holds nothing of the host's then, for every
  system call catches the exception first and throws it again. A program one of whose threads computes for ever
  therefore does not end by `exit` either. `pthread_exit` leaves at once, as natively.
- **How it is stopped.** `StopAsync`, `DisposeAsync` and the cancellation of `RunAsync` send it `StopSignal`
  (`SIGTERM`, by which a server closes what it has open), and end it after `StopTimeout` at its next system call,
  whatever it does about signals. A wait of its own is no obstacle to either. A program with a thread that computes and
  makes no system call goes on, for .NET cannot stop a thread: `StopAsync` throws a `TimeoutException` after 5 seconds
  more, and the program's memory stays, since its code still uses it.
- **What it leaves behind** is given back before `Completion` ends: its data, the pages that it mapped, its files and
  sockets, and every block of `malloc`. A program leaves those to its process, and ffmpeg run a thousand times would
  take the application's memory. So its `malloc` keeps lists of them (`ProgramBlocks`, 13 ns more for a `malloc` and
  its `free`): 32 bytes before each block, and 16 lists with a lock each, so that threads seldom meet.
- **Its number** (`getpid`) is one of its own for each run, above all that Linux gives (4,194,304): programs make
  names of it for files that nobody else is to have. `kill` with that number reaches the program itself.
- **Its locks on files** (`fcntl`) are its own as a process's are: they keep out the other runs, the application and
  all other processes, end when it closes any descriptor of the file, and do not end when another run or the
  application does. The system knows such locks by the process, so on Linux and macOS they are those of an open file
  here (`F_OFD_SETLK`), and of the files that the program has open of one, the first that it locks by has them all
  (`HostKernel.ProgramLocks.cs`). Where that one is only for reading and the program locks for writing by another,
  that one takes over what is locked, and nobody else can come in between. Four things are otherwise than for a
  process. Of a file that is open once only for reading and once only for writing, a lock for reading cannot become
  one for writing (`ENOLCK`). Where the first lock was made by a descriptor that is only for writing, one for reading
  is made as one for writing, and keeps out others that read. A program that asks for locks of an open file itself
  (`F_OFD_SETLK`) may have them in common with its others: neither keeps the other out, and both end together. And
  nobody finds out that two wait for each other (`EDEADLK`). `F_GETLK` tells the
  number of the run that has a lock, but a program outside of the process is told -1, as of each lock of an open file.
  On Windows the host keeps who has which locks for all programs, and so for each run.
- **What it does to the process** is what it can do by its files. `umask` and the signals that it ignores are its own.
  `execve` is refused (`ENOSYS`), since the application would end with it.

What is not as with a process:

- **Nothing protects the application.** A wrong pointer writes into its memory. An access where no memory is ends the
  process, but for one near null, which .NET makes an exception of. So does a recursion without an end. A program that
  is given what strangers send it belongs into a process of its own.
- **A write to an application's stream is not given up.** How much a `Stream` has taken of what it was given is not
  known before it has taken all. So a signal does not end the wait for that: its handler is called afterwards, and a
  thread that is cancelled there (`pthread_cancel`) ends only then. Natively the write to a full pipe ends at once. The
  end of the program does end the wait.

### A network inside of an application

A server that an application runs should not be open to others only because it listens, two of them should be able to
listen at port 80, and the application needs no port of the system's to reach what is in its own process. With a
`ProgramNetwork` (`ProgramOptions.Network`) a program has a machine of its own, as in a container without published ports:

```csharp
var network = new ProgramNetwork();
await using var nginx = Nginx.Server.Start(new ProgramOptions { Arguments = [...], Network = network });
using var client = new HttpClient(new SocketsHttpHandler
{
    ConnectCallback = (context, cancellationToken) => nginx.ConnectAsync(context.DnsEndPoint.Port, cancellationToken),
});
string page = await client.GetStringAsync("http://localhost/");
```

| Who | Connects how |
|---|---|
| The application to a program | `RunningProgram.ConnectAsync(port)`, or `ProgramNetwork.ConnectAsync(port)` for whoever listens there. Both answer a `Stream`, and wait until somebody listens, so that nothing has to be tried again while a server starts |
| A program to another one | As ever (`connect` to `localhost`), where both have the same `ProgramNetwork`. It is refused where nobody listens yet: `WaitForListenerAsync` tells when somebody does |
| A program to the application | The same. The application listens by `ProgramNetwork.Listen(port)`, whose `AcceptAsync` answers a `Stream` |

- **What a program listens at is no port of the system's**, unless `ProgramNetwork.SystemPorts` names it: to forget
  that keeps a server closed, and does not open it. A named port is wholly the system's, for who listens there and for
  who connects to it at this machine's addresses.
- **The addresses of this machine are the network's alone** (`127.0.0.0/8`, `::1`, `0.0.0.0`, `localhost`). A program that
  connects to one where nobody listens is refused, also where another process listens there in the system. Any other
  address is reached over the system, if `ProgramOptions.HasNetwork` lets it. Without that the program has what is
  inside of the application and nothing else.
- **A socket is made of nothing at first.** Whether it is one of the system's shows at `bind` or at `connect`, and a
  program has set options, asked for its name and given it to an epoll before that. So `NetworkSocket` keeps what it was
  told, and becomes one end of a connection inside of the application or a socket of the system's then, which is told all of it.
- **A connection is the two ends of a `socketpair`**, but for what a program sees of its end: with TCP `POLLHUP` comes
  when both sides have ended, and not with the end of the other one while there is something to read yet; `shutdown` for
  reading is told to nobody; what was not read when it is closed, and `SO_LINGER` without a time, break the connection
  (`ECONNRESET`). 212,992 bytes are under way at most in each direction, and take memory only while they are.
- **Nobody is kept waiting for room in the queue of a server** (`listen`), whatever number it has given: 4,096 connections can
  be there that it has not taken yet, as many as Linux has at most (`net.core.somaxconn`), and the next one is refused. Each keeps
  what was sent (at most 212,992 bytes), also when who has made it is gone, so that a server that takes nobody can cost the application
  about 1 GB. Of several that share a port (`SO_REUSEPORT`) each has its turn.
- **Options are kept and told again**, and change nothing: there is no network whose packets `TCP_NODELAY` could send
  earlier. What would promise something is refused (`ENOPROTOOPT`): that the system encrypts (`TCP_ULP`), or tells when it
  is done with a buffer (`SO_ZEROCOPY`).

**All descriptors of such a program are the host's own objects, on Linux too** ([Where the system is not
Linux](#where-the-system-is-not-linux)), with what is said there of them. An epoll of Linux's knows nothing of an object of
.NET's. The other way was tried first: to put an `eventfd` in the place of the socket that listens, and ends of a real
`socketpair` in that of the connections, by `dup3`. It works, but for Linux alone. Every epoll has to be told again of a
socket that is exchanged while it watches it, and it would be a second implementation beside this one. All programs of
a network have one lock for their descriptors, as what one does with its end is what another one waits for.

Measured with nginx 1.30 and `HttpClient` in one process (Linux x64, 4 processors), for a page of 17 bytes, and for a file of
24 MB:

| | Inside of the application | By a port of the system's, without a `ProgramNetwork` | By one of `SystemPorts` |
|---|---|---|---|
| 1 request at a time | 40 to 47 µs | 89 µs | 90 µs |
| 16 at a time | 11 to 13 µs a request | 28 µs | 28 to 30 µs |
| 256 at a time | 11 to 12 µs a request | 24 µs | 22 µs |
| 1 at a time, beside 1,000 connections that do nothing | 116 to 121 µs | 91 µs | 464 µs |
| The same beside 3,000 | 488 to 497 µs | 103 µs | 1,152 µs |
| The file | 2.1 to 2.3 GB/s | 2.4 GB/s | 2.3 to 2.5 GB/s |

So a server with thousands of connections that are open to others is better off with the system's network alone: an epoll of
the host's own objects looks at all of them for each wait.

What is not as on a machine of its own:

- **Messages (UDP) are the system's.** The names of machines are asked for by them, also at `127.0.0.53`. A `bind` to a port that is
  not one of `SystemPorts` is refused (`EACCES`, told to `ProgramOptions.Log`), since it would be open to others. One to any
  port (0) is not: the system chooses it, as it does for a socket that sends without a `bind`. Without
  `HasNetwork` a program has no messages at all, but for what a C library asks to know whether there is IPv4 or IPv6
  (`AI_ADDRCONFIG`).
- **What this machine has besides its loopback addresses is the system's**: who connects to `192.168.1.5` from inside reaches
  what listens there in the system, unless a program has bound a socket to just that address.
- **A connection is there or refused at once**, also for a socket that does not wait: no `EINPROGRESS`.
- **The port of a socket can change once**: one that a program has bound to any port (0), and has asked for its number, has
  another when it connects to an address outside, since the system chooses that one.
- **A socket that has tried an address outside is the system's from then on**, also where nobody was there. It does not reach what is
  inside after that (`ECONNREFUSED`), and does not listen there (`EINVAL`). On Linux it can do both. Who tries one address after
  another with a new socket for each, as programs mostly do, does not see it.
- **Two threads that have one socket be bound to a port of `SystemPorts` and listen at the same time**: the `listen` is refused
  (`EINVAL`) while the `bind` asks the system. On Linux one waits for the other.
- **On Windows and macOS a port of `SystemPorts` stays open in the system after a `shutdown`** of who listens there, until that is closed:
  only Linux closes the port of a socket that is still there. Who connects from outside meanwhile waits for an answer.
- **The port that a socket gets as it connects is its own only by name**: another one can be bound to it (Linux: `EADDRINUSE`).
- **The application's `Stream` closes both ways at once.** A program that reads to the end before it answers cannot be given that
  end alone. (The type behind that `Stream` can be made public with a method for it, and what there is stays as it is.)
- Sockets under a path (`AF_UNIX`) are files of the program's, as ever.

The tests are one C program of what sockets do (`ProgramNetworkTests`), which runs with Linux's own sockets and with these, and
finds the same.

### Where the system is not Linux

Windows and macOS have sockets, but not Linux's ways to wait for them, and no `eventfd`; the pipes of Windows cannot be
waited for beside its sockets at all. There the host has objects of its own for the descriptors (`EmulatedDescriptors`),
and they do what Linux does. On Linux a program has them that is given [a network inside of the
application](#a-network-inside-of-an-application).

- **Counters, both ends of a `socketpair` and the pipes of Windows are objects of .NET alone.** The system knows nothing
  of them, and no other process can have one. The pipes of macOS are the system's, since [other
  programs](#other-programs) are to have them. What they do otherwise than Linux's stays so: 512 bytes are written
  together whoever else writes (`PIPE_BUF`), and not 4,096.
- **Any other socket is one of the system's**, by Winsock or the C library of macOS and not by .NET's `Socket`, which
  hides what is needed here (why a connection is over, urgent bytes, the numbers of the options). None of them ever
  waits: a call of a program that is to wait does so with `poll`, as an epoll does. `SystemSockets` is what the two
  systems have in common, and puts addresses, options, flags and errors in Linux's numbers.
- **An epoll asks the system with `poll`** (`WSAPoll` on Windows) for all that it watches of the system's, looks at the
  objects of .NET itself, and keeps what Linux keeps: what a program was told of and has not used yet (`EPOLLET`), what
  is told once (`EPOLLONESHOT`), epolls in epolls, and that what is watched is the open file and not the number. The
  system is asked once for an open file that several descriptors are of: macOS answers only the last entry of several
  with the same descriptor. A thread that waits is woken by a byte to a socket of its own when another thread changes
  something that it waits for.
- **How a connection has ended is found out.** `poll` says less than Linux where the other side sends no more: Windows
  says `POLLHUP` for that and for a connection that is over, macOS says it for each half of the connection that is asked
  for. The host then asks again, for each half or by a look at the next byte, until it knows which of `POLLIN`,
  `POLLRDHUP`, `POLLHUP` and `POLLERR` Linux would say.

The tests are the same C programs for all, which are compared with what Linux says when they are compiled for it. On
Linux they run a second time with the objects of the host over Linux's sockets, which are made to answer as `WSAPoll`
and as the `poll` of macOS do.

What is not as on Linux there:

- **Many connections that do nothing cost time.** A wait with `poll` looks at each of them: 4 µs with one connection,
  15 µs with a hundred and 0.3 ms with a thousand (measured on Linux with the objects of the host; `epoll` takes 2.5
  µs with any number of them).
- **Sockets under a path** (`AF_UNIX`) have no names that are no files', and take no credentials (`SO_PASSCRED`).
  Windows has connections alone (`SOCK_STREAM`), where macOS has messages too, and a path that is longer than an address
  has room for with the program's root before it is refused (`ENAMETOOLONG`). `SOCK_SEQPACKET` is there for `socketpair`
  only.
- **The interfaces of the network** cannot be asked for (`SIOCGIFADDR` and so on: `ENODEV`), and neither `AF_NETLINK`
  nor `AF_PACKET` is there.
- **A socket whose connection was refused** connects to nothing else on macOS (`EISCONN`), as in any program there. On Linux it
  does; most programs make a new one.
- **What is beside a message** (`cmsg`: `IP_PKTINFO`, timestamps) is refused where it is sent and not there where it is
  received.
- **Options** that only say how fast something is to be (`TCP_CORK`, `TCP_QUICKACK`, `TCP_DEFER_ACCEPT`) are taken and do
  nothing; others that the system does not have are refused (`ENOPROTOOPT`), so that a program does not rely on them.
- **A `close` does not wait** for what is to be sent yet, also where the program has given it a time for that (`SO_LINGER`): the
  system sends it afterwards.
- **The standard input on Windows** is none of what `WSAPoll` knows, and nothing tells of what comes to it. The host
  looks at it itself (`WatchedInputStream`), every 10 ms while a program waits for it. A console has something to read
  when Enter was typed, since it gives whole lines (`PeekConsoleInputW`); a pipe when it has bytes, and `POLLHUP` when it
  is closed and all is read (`PeekNamedPipe`); a file always. While one thread of the program reads it there is nothing
  for the others: Windows would have them wait for the end of that read to be told. So it does where other code of the
  process reads the same pipe, which the host does not know of: a `poll` then waits, whatever its time, and with it all
  that wait for descriptors. A socket that is the standard input counts as always ready, and a read of it can wait after
  all. So can, rarely, that of a console: when Ctrl+Enter follows Enter, and just after the console was told to give
  lines again and not each character. A message without a byte in a pipe is not seen until a byte comes.
- **Windows before version 2004** (Windows Server 2019 is one) does not say that a connection was refused to who waits
  for it with `poll`: such a wait ends when its time does.
