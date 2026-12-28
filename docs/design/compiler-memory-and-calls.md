# The compiler: memory, host interop, calls, and exceptions (`Rilica.Compiler`)

*Part of the [Rilica design documentation](../design.md).*

## Memory

There are two models of what a pointer is (`LinkOptions.AddressModel`, `rilica compile --address-model`), and a
program is linked and compiled for one of them. This section and most of this document are of the default,
`isolated`, in which a program has a memory of its own. The other, `host`, is for a library that is called from C#
([Addresses of the host](#addresses-of-the-host)).

A pointer is an offset into the program's memory. An access is
`Memory + (pointer & MemoryMask) + displacement`, checked by nothing: the memory reserves the address space that
this can reach (`LinearMemory`), so an access outside it faults instead of reaching the host. An address the layout
gave is not masked. `unaligned.` and `volatile.` are emitted where the IR says so. A function reads the memory's
address and mask into locals once, and keeps what a pointer is masked to for the accesses that follow (The offset
of a masked pointer is kept, below). A program whose memory is never more than 4 GiB has no mask (The width of a
pointer, below).

**Data prefetch.** For `llvm.prefetch` with cache type 1, the compiler converts the pointer to a host
address just as for a load and calls `Ops.Prefetch`. The hint itself neither reads nor writes program
memory. Even a hint past the end of memory must not cause a load. On hosts with SSE, the constant locality
selects `prefetchnta`, `prefetcht2`, `prefetcht1` or `prefetcht0` for values 0 through 3 respectively.
These instructions can bring a line into cache for either a future read or a future write. Other hosts
ignore the hint. An instruction cache hint is also ignored because the program's instructions do not
reside in linear memory. In all cases the address expression is evaluated once, including its side effects.
See [Zstandard level 9](../native-aot-comparison.md#zstandard-level-9-and-prefetch) for the measurements.

**Blocks.** A block that is filled or copied (`llvm.memset`, `llvm.memcpy`, `llvm.memmove`) is `initblk` or `cpblk`
where its length is a constant and its ranges cannot overlap, and a call of the runtime's (`Ops.MemoryFill`,
`Ops.MemoryCopy`) where not.

**A few bytes as one number.** `p[0] << 24 | p[1] << 16 | p[2] << 8 | p[3]` is how C reads a number that is
big-endian or at any address. LLVM leaves it in the IR as it is written, and its back ends make one load of it with
the instruction that turns the bytes round. The JIT compiles what it is given, so `BytesAsNumbers` does that here,
before a function is lowered: loads of one block with nothing between them that writes, whose places follow each
other as the bits do that they become, or the other way round, are one load, and `bswap` where they are the other
way round. What is only a part of such a number (two bytes of flags, one of another place) is put to the rest by `|`
as before. A number that is stored byte by byte is one store in the same way, also where LLVM has made a vector of
the shifts (`trunc <4 x i32> (lshr (splat x), <24, 16, 8, 0>)`). Loads and stores that are volatile or atomic stay
as they are. SQLite reads the numbers of its pages in this way at some 200 places.

A number of 16 or 32 bits that goes into a wider one is turned round as a number of all bits, and one shift takes it
to its place (`rev; lsr`): of `bswap.i16` the JIT makes a `rev16` and cuts its result twice.

**A comparison of a few bytes.** A call of `memcmp` or `bcmp` with a constant length is a comparison of numbers
where it is (`ShortComparisons`), which LLVM's back ends do too, after the last pass that shows in the IR. Where the
program only asks whether the bytes are equal, up to 32 are compared, by eight at a time, of which the last may
overlap those before it (7 bytes are two numbers of four): `(a ^ b) | (c ^ d)` is zero or not, without a jump but
the program's own. Which one is less is asked of up to 8 bytes, as one number with the first byte highest. What more
bytes there are is the runtime's ([The library](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)). The bytes of
a string literal are constants of the code. The function is known by what it does, `rilica.memory.compare` or a
function that only hands its three arguments on to that, so a `memcmp` that the program has itself stays a call of
it.

SQLite runs 1.3% fewer instructions for both on Arm64 with the JIT, and SHA-512 of libsodium, which reads its
message as big-endian numbers of 64 bits, 6%.

**The first byte of a long block is written before the block.** .NET checks the address of a block that it hands
to the C library by reading the destination's first byte: a clear of more than 1,024 bytes, and a copy of more
than 2,048 on x64. So a page that a block is the first to touch is read before it is written, and that is the
page a kernel has most of: its allocator hands out pages that nothing has touched, and a host that takes back
what the kernel has free (Rulidot's does) makes them such again. Linux gives a page that is read the page of
zeroes that all share, and the page's own only at the write: two faults for one. In memory that asked for large
pages (Rulidot's does) it gives the large page of zeroes, which the write breaks into small ones (Linux 6.6), and
each of the 512 then faults when it is written to, where the first write would have had one large page for all.
With the byte written first (above 512 bytes: the byte that the block puts there, and for a move not where the
destination begins inside the source) the first access is the write. A fill by a value that is computed is left
as it is: the JIT fills by a loop that only writes. What it gained in a kernel is in [kernel.md](../kernel.md), Speed.

## Addresses of the host

With `--address-model host` a pointer of the program is an address of the process it runs in, as in a native library:
.NET code passes a pointer to its own buffer and nothing is copied, and what the program returns is read where it is.

| | `isolated` (the default) | `host` |
|---|---|---|
| A pointer | An offset into the program's `LinearMemory` | An address of the process; null is 0 in both |
| An access | `Memory + (pointer & MemoryMask) + displacement` | `pointer + displacement` |
| The address of a variable | A constant | `State.Memory` (where the data is) and a constant |
| The program's data | Copied into the memory that the host gives | Allocated when an export is first called (or by `Module.Initialize()`), page aligned (or as its most aligned variable), for as long as the process runs |
| Its stack | In the memory, before the data | That of the thread that runs it |
| A pointer to a function | Its number in the function table | The address of its [entry in the table](#pointers-to-functions) |
| Pointers of 32 bits | Yes | No: an error of the link |
| An export's pointers | `long` or `int` | `void*` |
| Threads that call exports at once | Not kept apart: the host's to see to | At once, as in a native library, with its C library too |

**What it costs.** The guard is what is lost: an access by a wrong pointer reaches whatever is at that address and
can damage the process, as in a native library, where the other model faults or stays in the program's own memory.
With it go the snapshot of a memory, since the image has addresses that are of one process; a most memory that a
program may have; and `memory.size` and `memory.grow` (`llvm.wasm.memory.*`), which are reported as not compiled, since
there is no memory to ask about. An access to null is a `NullReferenceException`, as in .NET's own code. A stack
that runs over ends the process, as .NET's own does; in the other model it runs into the data.

**What it does not go with** is refused, by the link or by the compiler, rather than ignored: a linker script
(`--script`), whose addresses are numbers of its own; `--max-memory`, `--unused-low-memory` and a link for a shared
memory (`rilica ld --shared-memory`), which say something of a memory; `--stack-size`, since there is no stack of the
program's; `--host rulidot`, whose host gives a program its memory; and modules for `wasm32`.

**The start.** `Module.Initialize()` allocates the data (`Ops.CreateImage`), copies the image there and adds its address
to the words that the link listed (Relocations, under The linker). They are in the assembly as offsets of 64 bits. To
initialize again changes nothing, and threads that do so at once all return when it is done, once: the work is the
type initializer of a class of its own (`Start`), which the runtime runs exactly once, and which others wait for. The
class has no `beforefieldinit`, so nothing but the call runs it. `Module.Base` is the address of the data, null before.
With the state as an object, `Initialize()` makes an instance with data of its own each time, whose place is the
state's `Memory`, and `Attach(State)` makes one that shares the data of another.

**Whoever calls an export has nothing to do before.** Such a program needs nothing of its host to be initialized, so the
class `Exports` has a type initializer of the same kind, which calls `Module.Initialize()`: the runtime runs it before the
first call of any export goes on, and another thread's call waits for it. A program with a C library is to be started as
well, which is more than the assembly can do by itself: something has to answer its system calls. `rilica compile --start
TYPE,ASSEMBLY` (`CompilerOptions.Start`) names a type whose method

```csharp
public static unsafe void Start(void* data, long size, delegate*<void*, void> initialize)
```

that initializer then calls, with the place and the size of the program's data and the program's `_initialize`
(`crt1-reactor.o`), which the type calls when it is ready. `_initialize` is an export for that and no public method. The
assembly refers to the type by its name and signature, as it does to the methods that imports are bound to, so nothing is
looked for by reflection and the start works compiled ahead (Native AOT). What `Start` or the constructors throw is a
`TypeInitializationException` of every call from then on, as .NET has it for a type that could not be initialized.
`Rilica.LinuxSyscalls.LibraryStart` is such a type, for a library with musl ([below](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)).
`--start` is for this model with static state: a program with a memory of its own is given that by its host, and one
whose state is an object has as many instances as its host makes, and each is started by it. With `--reference` the
compiler looks whether the type has the method.

**The stack is the thread's.** The variables of a function are in a frame of its method, on the stack of the .NET thread
that runs it ([The stack](#the-stack)), and the program has none of its own. So the program's calls may be as deep as
the thread's stack is large, which .NET code of the caller's and the JIT's own frames share: 8 MB on Linux and 1.5 MB on
Windows and macOS unless the program that calls says otherwise (`new Thread(start, maxStackSize)`, or
`System.Threading.DefaultStackSize` in `runtimeconfig.json` from .NET 10). What needs more ends the process with a
"Stack overflow", which nothing catches. An exception that passes functions of the program gives their frames back, as
it does those of any method.

**Several threads run the program at once**, as they do a native library: nothing of it is one thread's but the frames,
and an export is a call of the program's method and no more, which the JIT inlines where it is small. Atomic operations
and fences are compiled as such (as with `--atomics`), so what a library does to be used by several threads works. What
it does not do is not done for it: variables that all calls share, and that nothing guards, are the caller's to see to,
as in C.

**A thread that calls a program with a C library is one of the library's.** What musl keeps for a thread (`errno`, the
thread's number, its locale, the values of its keys) is behind one pointer, the thread pointer, which is a register on a
processor. Here it is musl's variable `__rilica_thread_pointer`, which the compiler knows by its name: what is loaded
from it and stored there is a field of `State` that each thread has for itself (`[ThreadStatic]`), null on a thread that
is new to the library. musl looks at it where it needs it, and gives such a thread what `pthread_create` would, the
first time that it does ([below](linux-syscalls.md#musl-for-linux-on-aarch64-engmusl)); a function that needs nothing of it (`strlen`)
costs no more than in a program without the library. musl's locks are real ones, so `malloc`, a `FILE`,
`pthread_mutex_lock` and `pthread_once` are for several threads what POSIX has them be, and a library that is made for
several threads (SQLite as it is configured by default, a zlib stream for each) is used as it is from .NET's. A call of
an export costs what it does without a C library, 0.4 to 2 ns on a Xeon of 2.1 GHz, and what the function then does
costs what it does natively: an uncontended lock of a mutex and its unlock 16 ns, `malloc` and `free` between 180 and
200 (musl's own, for the host's processor: 16 and 200). musl's `malloc` has one lock for all threads, and is the slower
the more of them allocate; a library can have .NET's instead ([below](linux-syscalls.md#a-malloc-that-is-nets)).

What the threads of the caller do not have is an end that the library is told of. The memory that musl has for one is
given back some time after the thread ended (below, `Rilica.LinuxSyscalls`), but destructors of `pthread_key_create` are
not called, and a mutex that a thread kept stays locked.

**Each thread has its own of the program's thread-local variables** (`_Thread_local`, `__thread`), which begin with
their initial values when the thread first comes to one, as natively. No C library is needed for that, and musl's own
way (`__tls_get_addr`, the thread's block behind the thread pointer) has no part in it. The layout puts the variables
one after another, those that are zero at first after the others (`LinkedProgram.ThreadLocals`): that part of the data
is nobody's variables, but what each thread's are a copy of, relocated with the rest of the data before any code runs.
The state has one more field that each thread has for itself (`[ThreadStatic]`), the place of its copy, and an address
is that and the variable's offset. `State.GetThreadLocals`, which the JIT inlines, reads the field; where it is null, a
method that is not inlined has the runtime allocate the copy (`Ops.CreateThreadLocals`), at a multiple of the greatest
alignment of a variable.

A function asks for the place once in a run, which one thread does from its start to its end: before the first of its
uses, and not in a loop. That is the last block that every way to a use leads through and that no way leads back to. So
a loop does not ask again at each turn, which the JIT would not move out of it, and a function that only notes an error
in such a variable costs nothing while there is none. To ask is a call of the runtime's on Linux, as it is in a native
shared library: an export that adds to a variable costs 1.6 ns, 3.7 as a native library through P/Invoke.

- The address of a variable is one of the thread that takes it. Another thread may use it for as long as that thread is
  there. An exported variable has a method that gives the address of the calling thread's.
- An initial value cannot have such an address, as in C, and is an error of the link.
- **After an `await` it may be another thread that goes on**, and what the library noted for the one before (its last
  error, a buffer) is not there: as with a native library.
- The copy is given back some time after the thread has ended (`ThreadMemory`), when the garbage collector finds that
  nobody has the thread's static variables any more. It is told how large the copies are, so a program that makes many
  threads does not keep those of all. Nothing is called at a thread's end: a library that has a block for each thread
  and frees it by a destructor of `pthread_key_create` (mimalloc its heap) keeps the block, unless the thread calls what
  the library has for that (`mi_thread_done`).
- Programs with a memory of their own, and those whose state is an object, have one of each variable for all threads, in
  the data like any other: one thread runs an instance at a time. [A program that an application
  runs](compiler-packaging.md#a-program-that-an-application-runs) is none of these: its state is an object for each thread.

**In a context that can be unloaded** (a collectible `AssemblyLoadContext`) a thread may lose both of these fields under
.NET 11.0.0 and 10.0.0 to 10.0.15. It is then as new to the library: `errno` is 0, and its thread-local variables have
their initial values. The fault is the runtime's, of any `[ThreadStatic]`: use 11.0.1 or 10.0.16, or later, which do not
have it. It takes a thread that used an assembly of such a context, which was then unloaded: when that thread ends, the
next garbage collection may take the value that another thread has in an assembly loaded since. A program with `main`
ends by the exception for a call on another thread, which is how Rilica's own tests met it. An assembly that is loaded
as usual does not.

**A program with `main`** begins with one thread, the one that runs it (`Run`): musl takes no locks in it, as natively,
until it starts a second one. Another thread of the caller's that calls a function of it that needs musl gets an
exception that says so.

**What the program starts threads with** (`pthread_create`, `thrd_create`) works, in a program and in a library:
[Threads that the program starts](#threads-that-the-program-starts).

**One thread at a time runs what keeps a thread's state in one place for all**: a program with a register global, which
is a static field (code that LLVM compiled to WebAssembly has one, its stack pointer, and so a stack in the program's
data). Its exports take a lock (`ProgramLock`) before they call the program's method and give it back however that
ends, and calls of several threads run one after the other. The thread that has the lock may take it again: a function
of the host's that the program calls may call an export. (Two libraries that call each other so, on two threads, can
wait for each other, as with any two locks, and so can two threads of which one has a mutex of the program's and is
outside it, and the other waits for that inside.) What the program had half done when an exception passes stays so, as
in C after a `longjmp`: that is the library's to be ready for. The lock costs a call about 20 ns. Atomic operations are
plain ones while it is there, unless `--atomics` says otherwise. A program with its state in objects has no lock and no
thread pointer for each thread: an instance is one thread's at a time, which its host sees to.

**The code.** An address of the layout as a value is the place of the data and a constant, one addition; a function
reads the place once, where it has such an address. A constant offset of any size and sign is the access's and not
the pointer's, since nothing is masked between the two. A vector constant with addresses in it is the constant, and
the place added to the elements that are addresses. A constant from which an address is subtracted is compiled as well,
the constant less the place: clang makes `-4 - table` of `p - table - 4`, and `~first` of how often a loop from the symbol
`first` to the symbol `last` runs. Either may be cut to fewer bits, as `(char)-table` is where a program keeps an index as
a byte, and may be the bits of a floating-point number, as in a value of a script language that is either a number or a
pointer. (The image has no address that is subtracted or cut, since there the place is only added, and to a whole word.)
What a constant expression makes of an address otherwise, as `(uintptr_t)f ^ key` does, is computed by instructions in
front of the one that has it, also where it is an element of a constant structure, array or vector
(`ConstantsOfAddresses.cs`); in an initial value it is reported as not compiled. Blocks are copied and filled
without the limit of 4 GiB, which was the length of the guard (`Ops.CopyBlock`, `Ops.FillBlock`).

**Exports** have `void*` where the function's type in the IR has a pointer, and for the address of a variadic
function's arguments. clang passes a small structure as numbers where the calling convention says so (AArch64: a
structure of two pointers is two `long`), and such a pointer is a number to the caller too. The program's own
methods, and the imports that a host binds, have numbers in both models. A pointer to a function is a `void*` as well,
but not to code: what is to be passed for one is made by `Callbacks`, or is one of `FunctionPointers` (both below).

## Pointers to functions

With a memory of its own a program has the number of a function for a pointer to it. A call then loads where the table
is, multiplies the number by the size of an entry and compares it with the size of the table, before it looks at the
entry. With addresses of the host the pointer is the address of the entry, and the entry is all that a call looks at:
its type, and the method. That is 7 instructions of Arm64 less for each call, and a register: Little CMS, which calls
two or three small functions for each pixel, runs 0.92 to 0.96 of the instructions.

- **The table is before the program's data**, in the same block of memory, and grows down from there: entry *n* is 16
  (*n* + 1) bytes before the data (`LinkedProgram.PointerToEntry`, `FunctionTable`). So the linker knows where each
  entry is, whatever number of callbacks the compiler makes room for behind the program's own functions, and a pointer
  to a function in the data is relocated as every other address. A distance between a function and a variable is a
  number.
- **A pointer has its lowest four bits free**, which some programs keep something in, as those to machine code have two
  on AArch64. A number had none.
- **What is no pointer to a function** is looked at as if it were one, as an access looks at whatever a wrong pointer is
  to. Null is a `NullReferenceException`. An address that is not the process's ends the process, as every access does. An
  entry that is empty or of another type is a trap, and so is data or code (C#'s `&Method`, which was not given to
  `Callbacks`), unless the number of the type that is called lies 8 bytes behind the place: then the call goes to whatever
  the word there says. So the types do not have small numbers, which a structure of a pointer and a count has there, but odd
  multiples of 4,096 from 3,149,824 on (`ModuleCompiler.TypeId`), which are no round sizes either. Arm64 compares with
  such a number in one instruction. A call [whatever the function's type is](#threads-that-the-program-starts) looks first
  whether the pointer is to an entry.
- **An object of WebAssembly** calls by an instruction that takes 32 bits whatever addresses have, so clang cuts a pointer
  before it. The half is made whole again by where the entries are (`Ops.PointerOfLowerHalf`): they take up less than 4 GiB.

## Threads that the program starts

A thread that C code starts is one of .NET's (`System.Threading.Thread`), and runs the program's methods as any thread
of the caller's does. There is nothing between: a mutex of musl's is a word in memory and a futex of the host's,
whichever threads contend for it. This is for programs whose pointers are addresses of the host. One with a memory of
its own has its stack pointer and its thread-local variables in one place, so its `pthread_create` answers `EAGAIN`,
and the compiler [warns of the call](compiler-packaging.md#calls-that-cannot-work). [A program inside of an
application](linux-syscalls.md#a-program-inside-of-an-application) has threads as well, which end in a way of their own.

**How one starts.** `pthread_create` is musl's, but for what it asks of a kernel
(`eng/musl/src/thread/pthread_create.c`): it allocates what the library has for a thread, puts the thread on its list,
and asks the host for a new thread with another number that is no system call's (`RILICA_START_THREAD`). Two names
in musl's files here are the compiler's:

- `rilica.method.address` takes a function by its name and gives the address of its method (`ldftn`), which the host
  can call. A pointer to a function is to an entry in the program's table, or its number, which means nothing to the host. Where one
  thread at a time runs the program it gives 0, by which `pthread_create` knows that it cannot work.
- `rilica.call.by.registers` calls what a pointer points to with the arguments after it, whatever the function's type
  is. Programs start threads with functions that return nothing or take nothing, with a cast or without a prototype
  (libuv does with all of its), and leave functions that return something to be run when a thread ends
  (`pthread_cleanup_push` with `pthread_mutex_unlock`, a key's destructor); a call through a pointer of another type
  [is a trap](#calls). A machine has the arguments in registers, and the callee takes what it has parameters for: this
  does the same, integers and numbers of floating point each counted for themselves, zero where the caller has no
  more, a result only where the caller looks for it. It is a method for each type of such a call with a case for each
  type of the functions in the table (`ModuleCompiler.ByRegisters.cs`); a function with more than eight parameters of
  a kind or one of 128 bits is the trap that it was. An ordinary call is not made so. Tried for all calls, it cost
  each of them time (`qsort` 10 to 20% more), since the way for another type is then one that the JIT has to keep
  registers for, and not a throw.

**The stack** has at least 8 MiB, and otherwise 32 times what the program asks for up to 256 MiB, or what it asks for
if that is more. musl gives a thread 128 KiB, and programs ask for as little as 16, by what machine code needs; the
frames of methods are larger, above all before the JIT has optimized them, and the JIT itself works on the same stack.
Only what is used takes memory, but all of it takes addresses. Where the process may have only so many of them
(`ulimit -v`), a thread has what the program asks for, and at least 8 MiB: with larger stacks there would be fewer
threads, and in the end no addresses for .NET itself, which ends the process. A thread that recurses deeply can overflow
there where a native one does not. Where a larger stack is refused for another reason, the thread is tried once more
with that size: Linux may count what is not used (`vm.overcommit_memory` of 2). There are fewer threads than natively
then, since those before have the large stacks. A stack that the program allocated itself (`pthread_attr_setstack`) is
not used, but for its size.

**With the .NET of a Linux distribution** the process could end with "Internal CLR error. (0x80131506)" soon after its
first threads start. It is no fault of the program: a distribution may build the runtime with the system's libunwind,
as Ubuntu 26.04 does (Microsoft's build has a copy of its own), and libunwind 1.8 has a race where it is first used,
which the runtime does for an exception and to go on in optimized code in the middle of a loop. So the host throws and
catches one exception before it starts the first thread (`LinuxSyscallHost.UnwindOnce`), as `rilica` does for itself.
Without it 26 of 2,000 runs of a program that starts 16 threads at once ended so, with it none; it takes about 1 ms, and
a program without threads does not have it. In a library it is not certain to help, since threads of the application's
may be there before, which come to the same place whether they call the library or not. An application for such a .NET that
starts many threads at once can throw and catch an exception itself first.

**How one ends.** The function returns, or `pthread_exit` is called anywhere below it. The thread runs its cleanup
handlers and the destructors of its keys, is gone from the library's list, and wakes who joins it. `pthread_exit`
leaves the functions that are being run by an exception of .NET (`LinuxExitException`), as `exit` does in a program
that is not all of the process, so what is between them that is C# has its `finally` blocks run. Where a thread of the
caller's calls `pthread_exit` in a library, that exception is what the caller gets, and its thread goes on.

**How the program ends.** `exit`, by whichever thread, ends all of it: `Run` returns the code. So does the return of
`main`. Where the first thread calls `pthread_exit` the others go on, and the program ends with the last of them. A
thread of .NET's cannot be stopped from outside: one that waits for another thread, or for a time to pass, is woken
and ends at once, and any other at its next system call, or where a program with handlers looks for
[signals](linux-syscalls.md#signals). One that waits in a read or for a connection ends when that is over, and a loop that does neither
never does; what the program had is there for them until the last is gone (`LinuxSyscallHost._users`), also when the
host is disposed. What goes wrong in a thread (a trap, an access to null) is an exception of `Run`.

**How a program ends that is the process** (`--executable`, `--main`). Linux stops all threads at once, and until then
each may use what another has on its stack: a thread that works on what `main` has there does not have to end before
`main` calls `exit`. Here one that computes goes on until .NET has ended the process, which takes some milliseconds. So
no thread leaves its functions, and none ends: the one that ends the program, and each that makes a system call after
that, stays where it is (`HostProcess.Stay`), and the process's first thread, which waits for this alone, goes on with
the exit code (`HostProcess.End`). It returns it from `ProgramStart.Run`, whichever thread or signal has ended the
program, so that a host of one's own can do something after it; what goes wrong as a stream of that host's is flushed
for the end is an exception there. (The threads, with the addresses of their stacks, are there for as long as the
process is, also where such a host goes on for long.) C# between the functions, a callback that called one
which calls `exit`, has no `finally` blocks run, as with `Environment.Exit`. What goes wrong in a thread ends the
process there, with the stack trace of that thread.

**In a library** the threads that it starts belong to no call. They go on after the export that started them has
returned, as natively, until they end themselves or the host is disposed. They are background threads, which keep no
process from ending. `exit` in one of them, and what goes wrong in it, is an exception that nobody catches, and ends
the process.

**Cancelling a thread** (`pthread_cancel`) is musl's own: a [signal](linux-syscalls.md#signals) (`SIGCANCEL`) to that thread, which ends
what it waits in. musl's handler looks whether the thread was at a call where POSIX has it cancelled, by the address of
the instruction; here the library calls the handler itself, and tells it so in place of an address (`syscall_cp.c`). Any
other call goes on (that of `fread`, and all while cancelling is off), and so does one that has given something by then:
what it has read would be lost. The thread's next call ends it. Cancelling at any place (`PTHREAD_CANCEL_ASYNCHRONOUS`)
is done where the thread next takes a signal, since none can interrupt a method.

**What a thread is to the program.** Its number (`gettid`) is made of .NET's own (`ManagedThreadId`); the first thread
of a program that is the process has the number of the process, by which programs tell it. A name (`prctl`,
`pthread_setname_np` of the calling thread) is the .NET thread's as well, for a debugger to show; the name of another
thread is one in `/proc`, which is not there. The processors that there are for the program (`sched_getaffinity`, and
`sysconf` and `nproc` with it) are as many as .NET says. Which one a thread runs on can be asked and not set, and how it
is scheduled is [the system's matter](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls). It has a mask of
[signals](linux-syscalls.md#signals), which is that of the thread that started it.

**What it costs**, on a Xeon of 2.1 GHz with four processors, against the same C with glibc natively: to start a
thread and join it 200 µs (45), to lock a mutex and unlock it 19 to 24 ns (16), and 235 with four threads that all
want it (58), to wake another thread by a condition and be woken 15 µs (11), to ask for the time 52 ns, and 62 with
four threads (27 and 30).

CPython's tests of `threading`, `queue` and thread-local data give what they give natively, but for those that call
`fork` or `setrlimit`. So do FFmpeg's command with its threads, llama.cpp, Valkey with four threads for its
connections, and libuv's thread pool.

## Callbacks

A C library takes pointers to functions of its caller: the comparison of `qsort`, the row function of `sqlite3_exec`. A
method of .NET becomes one with the class `Callbacks` of the assembly:

```csharp
static unsafe int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
static readonly unsafe void* s_compare = Library.Callbacks.Create(&Compare);    // int (*)(const void *, const void *)

fixed (int* p = values)
{
    Library.Exports.sort(p, values.Length, s_compare);
}
```

**There is a `Create` for each type that the program calls through a pointer**, which takes a method of that type
(`delegate*<void*, void*, int>`), so the C# compiler says whether the program can call the method at all. A type that
the program never calls has none. The types are those of the exports (`void*` for each pointer, whatever it points to;
C# finds the overload only when the method has exactly these) and are read from the calls and not from the C headers:
a function that takes a callback and only stores it is served by the call elsewhere, and a variadic callback is left
out. A method that is given for a type of another call than it is made for (C's cast of a function pointer) is a trap
at the call, as a function of the program's own is.

- **A callback is an entry of the function table**, as every pointer to a function is one. The table has entries for them
  after the program's own functions, `Create` writes the method's address and the number of its type into one, and what
  the program does to call it is what it does to call its own functions: nothing is added there, and the check of the
  type stands.
- **The entries are as many as were asked for when the program was compiled** (`rilica compile --callback-slots`,
  `CompilerOptions.CallbackSlots`), 256 by default with addresses of the host, which is 4 KiB. The table does not grow,
  since the pointers to it stay as they are. `Create` with none left is an `InvalidOperationException`. Each
  `Create` takes an entry, also for a method that has one already: a method is static, so its callback is made once, in
  a static field, and there are as many as there are such methods in the caller's source. `Free` is for a caller that
  makes them for a time. An entry that was freed is used again after all that never were, and the longest free first;
  until then a call of the old pointer is a trap. Whether the program still has that somewhere is the caller's to
  know, as with a native library. Several threads may call both at once.
- **What belongs to one call is passed as C passes it**, by the `void *` that a function with a callback nearly always
  has for it. A delegate or a lambda has no address that a method has, and none is taken: `GCHandle` makes an object
  such a pointer, as with P/Invoke, and the method gets it back.

  ```csharp
  static unsafe int Row(void* user, int columns, void* values, void* names)     // for sqlite3_exec
  {
      var rows = (List<string?>)GCHandle.FromIntPtr((nint)user).Target!;
      rows.Add(Marshal.PtrToStringUTF8(*(nint*)values));
      return 0;
  }
  ```

- **An integer of less than 32 bits is an `int` whose upper bits say nothing.** The calling convention of AArch64 leaves
  it to the function that is called to extend a `char` or a `short`, which a C compiler does and a method of .NET has to
  do: `(sbyte)value`, `(ushort)value`. (For wasm the caller extends.) A `_Bool` is the lowest bit.
- **An exception passes through the C functions** that are between the method and the call of the export, and the caller
  can catch it. They are methods of .NET like any other, so the process does not end, as it does where an exception
  reaches native code. But nothing runs on the way, not even what C++ destroys for an exception of its own: what they were
  about to give back is not given back, as after a `longjmp` (a mutex that is held, memory, a statement of SQLite's, whose
  database then cannot be closed). A method that may fail catches, keeps the exception behind `user` and tells the library to stop, where it can be told.
- **A callback may call exports**, on the thread it is called on.
- **The method has pointers where the program's call has numbers of 64 bits.** ECMA-335 asks that the signature of a
  `calli` is the method's, and these differ in `void*` and `int64`, which every calling convention of a 64-bit machine
  passes alike: in the same registers and places of the stack, with nothing to extend. The JIT and Native AOT compile
  the call as that of any function pointer (it was tried with both, with up to 13 arguments of mixed types and with
  results that are pointers).
- **With a memory of its own** a program has callbacks where `--callback-slots` asks for them. The methods then have
  `long` (or `int`, for 32-bit pointers) for pointers, as the exports have, which are offsets into the memory, and
  `Create` is for after `Module.Initialize`. With the state as an object, `Create` and `Free` take the `State` last, a
  callback is one of that instance, and the method gets the `State` as its last argument, as every function of the
  program does. Rulidot's host has no callbacks: the table of its assemblies is its own.

A call from C to a method of .NET costs what a call through a pointer costs in C# itself, since it is one: 1.7 to
2.0 ns on a Xeon of 2.1 GHz, where native C takes 8.2 ns to call an `UnmanagedCallersOnly` method under the JIT and
3.9 ns with Native AOT. `Create` and `Free` take 40 ns together.

## Pointers to exported functions

What a C library is given a pointer to is often a function of its own: `sqlite3_free`, for a text that
`sqlite3_bind_text` is to free. The class `FunctionPointers` has a method for each exported function, which returns the
pointer to it:

```csharp
Sqlite.Exports.sqlite3_bind_text(statement, 1, text, length, Sqlite.FunctionPointers.sqlite3_free());
```

- **It is the pointer that the C code has**, where that takes the function's address: the two are equal. What is called
  is the program's own function, as from C, and not the export. `Callbacks.Create(&Exports.sqlite3_free)` works too,
  but makes another pointer each time and takes an entry of the callbacks for it.
- **A function whose address the C code does not take gets an entry of the table for this**, between the program's own
  functions and the callbacks. It has its place there from the start and is written into it when the caller asks for
  the pointer. So a function that nobody asks for is not kept by the table when an application is trimmed, and the
  start has no more to do. There is nothing to free.
- **Only a function of a type that the program calls through a pointer is there**, as with `Create`: any other would be
  a trap at the call.
- **The pointer is for this program.** Another library has another table, and the same number is another type there.
  It is given the export as a callback: `Other.Callbacks.Create(&Sqlite.Exports.sqlite3_free)`.
- **With a memory of its own** a program has the class where `--callback-slots` asks for callbacks, and the pointers are
  `long` or `int`. With the state as an object the methods take the `State`, and the pointer is one of that instance.

## The width of a pointer

A program is of one of two targets, and its modules say which (their data layout; `LinkedProgram.PointerBits`). The
linker refuses modules that do not agree: the layout of every structure with a pointer in it depends on the width.

| | `wasm64` | `wasm32` |
|---|---|---|
| A pointer, the stack pointer, a frame's address | `int64` | `int32` |
| An access | `Memory + (pointer & MemoryMask) + displacement` | `Memory + (native uint)pointer + displacement` |
| What keeps an access from the host's memory | The mask, and the reservation it is of | The reservation alone |
| What it is for | A kernel, whose address space is that of a 64-bit machine | Most other programs: 4 GiB are enough for them |

A pointer of 32 bits, taken as unsigned, is below 4 GiB, and a guarded memory reserves at least 4 GiB and a guard
of 4 GiB after them whatever its size (`LinearMemory.TryAllocateGuarded`): there is nothing to mask, which is one
operation less for every access that is not through a constant address, and a pointer in the data is half the
size. The displacement is added after the widening for the same reason as it is added after the mask (below): the
sum then leaves the 4 GiB instead of wrapping to the memory's start, and ends in the guard.

Everything the compiler computes with a pointer is of the pointer's width (`ModuleCompiler.PointerType`): the offset
of a `getelementptr`, whatever the width of its indices, the frame, a variable of a size known only at run time,
the address of variadic arguments. A function's number in the table is widened where a call through a pointer
looks it up.

An assembly for Rulidot's host is made of a program of 64-bit pointers: the description is written as the module of
a 64-bit memory, which is what that host's kernels are.

**A program of 64-bit pointers whose memory is never more than 4 GiB** needs no mask either. The link says how much
memory a program may be given (`--max-memory`, which `rilica compile --max-memory` says in its place;
`LinkedProgram.MaxMemory`). A guarded memory of up to 4 GiB reserves 4 GiB, so its mask is the low 32 bits, and the
code takes those of a pointer instead (`ModuleCompiler.CutsAddresses`):

```text
p->second                     ldarg p; conv.u4; conv.u; ldloc memory; add;  ldc.i4 8; add;  ldind.i8
```

The address is the same as with the mask. What is gone is the mask itself: it is not read from the state when a
function is entered, it holds no register over the function's calls, and where the mask was an `and`, the cut is
a move between 32-bit registers that the JIT often makes a part of the instruction before. A kernel compiled so
runs 3.9% fewer instructions over the twelve paths of its benchmark, and its CIL is 7% smaller
([kernel.md](../kernel.md), Counted). The pointers are as wide as before, in the data and in the registers: the
program is the same one, and only what is done to a pointer where it is used differs.

What it costs is the memory. On one of more than 4 GiB the same code would cut a pointer short of the bytes above
and reach others, inside the reservation, where nothing faults. So the memory is checked where the program is
given it, and not only where the host is asked to: `Module.Initialize` and `Attach` refuse a memory that has more,
or that can grow to more (`Ops.CheckMemoryReach`, by `LinearMemory.Capacity`); an assembly for Rulidot's host says
the maximum in its description, by which that host refuses to make the machine, and its binding's `SetMemory`
throws for a larger memory whatever was made of the description. A maximum above 4 GiB, or none, changes nothing:
a kernel's own link says 1 TiB, and its kernels mask unless they are built for less.

**The displacement** is what the IR adds to a pointer by a constant (`getelementptr` of constant indices: a
field). The compiler takes the address of a load or a store apart into the pointer and that constant
(`FunctionCompiler.PlanAddresses`), masks the pointer, and adds the constant to the masked address:

```text
p->second                     ldarg p; ldloc mask; and; conv.u; ldloc memory; add;  ldc.i4 8; add;  ldind.i8
```

The masked address of `p` is then one expression for every field of what `p` points at, which is computed once
(the JIT finds some of them, and the compiler keeps the rest: below), and the constant is a part of the instruction
that accesses the field. Before, each field's address was masked on its own (`(p + 8) & mask`), which measured 11%
over twelve of a kernel's paths. An index and a constant (`&a[i].field`) that only accesses use is computed
without the constant, which each access adds. A variable of the frame is at a constant offset from the frame's
address, which is masked once when the function is entered.

`(p + 8) & mask` and `(p & mask) + 8` differ only where the sum wraps around the memory's span: the access was then
one below the constant, and is now one past the span, in the guard. So the constant is taken out only when it is
below what the program never accesses at the start of its memory (`CompilerOptions.UnusedLowMemory`,
`--unused-low-memory`): by default the lowest address the link placed anything at, and 64 KiB at most, which is how
Rulidot's compiler has it for its kernels. A negative constant (from a member back to its structure) and a larger
one are added to the pointer as before. With 0 nothing is taken out.

**The offset of a masked pointer is kept.** `p & mask` is the same for every access through `p`, and a function
goes through the same pointer again and again: of the accesses of a kernel that mask a pointer, two in three mask
one that an access before them in their function has masked. The JIT finds some of those in a long method, and not
all. So a pointer that two or more loads and stores go through (an argument or a value; a constant address and a
variable of the frame have nothing to mask) has a local for its offset (`FunctionCompiler.PlanKeptOffsets`): an
access makes the offset and writes the local, and an access that every way reaches with the local written reads
it.

```text
p->first = p->second          ldarg p; ldloc mask; and; conv.u; stloc k;  ldloc k; ldloc memory; add;
                              ldloc k; ldloc memory; add;  ldc.i4 8; add;  ldind.i8;  stind.i8
```

- **Which accesses read it** is the question of available expressions, asked of the blocks: a block is entered
  with what all of its predecessors leave (the function's first block with nothing), and leaves what it was
  entered with and what its own loads and stores wrote. A pointer that a block defines itself is given up where the
  block begins: in a loop, the local has the offset of the value of the turn before. A local is made only for a
  pointer whose offset some access reads.
- **It is kept over a call.** The JIT has the local in a register that a call does not change, or on the stack.
  With the offsets given up at every call, a kernel ran 0.2% more instructions than with them kept.
- **Only a mask is kept.** A pointer that is cut to 32 bits, or widened from them, becomes an offset by a move
  between registers, and a processor makes such a move while it renames its registers, in no time. Kept as well,
  a kernel for at most 4 GiB ran 1.6% fewer instructions in as many cycles, and its methods had the locals to hold
  (612 of them had over 32, which the JIT inlines none of, for 293). So what is cut or widened is made an offset
  at each access, as before.
- **Only a load or a store writes it.** A block that is copied or filled, and an atomic operation, read what is
  kept and keep nothing: they are few, and each would need the same care as below.
- **A local that is read where it was not written** would be an address that nothing has checked, so the code is
  not made by the plan alone. An access writes the local only in code that is run on every way through its block,
  which the builder of the code tells of what it was given (`ILBuilder.IsStraight`: no jump so far goes over the
  place or out of the block; the second of two conditions that a branch jumps on is not such a place, see A branch
  on two conditions). Each access that the plan has writing must have done so when its block ends, since the
  blocks after it were planned by it: otherwise the compiler stops and says that it is wrong. And the locals of
  such a method are zero when it is entered (`InitLocals`, which no other method has: a local is written before it
  is read), so that what the JIT could not tell was written would be the offset 0, inside the memory. The JIT
  zeroes nothing that it sees written first: a kernel ran as many instructions with it as without.

A kernel that masks runs 0.8% fewer instructions over the twelve paths of its benchmark for it, in 0.5 to 1.2%
fewer cycles, which is as much as the cycles can tell ([kernel.md](../kernel.md), Counted).

## The stack

Variables whose address is taken (`alloca`) are in a frame on the program's own stack, which is in the memory: the
stack pointer (the register global `__stack_pointer`) less the frame's size. The frame also holds what calls pass
in memory, in one area for all the calls of a function:

- **Variadic calls.** The caller stores the variadic arguments one after the other, each aligned as its type, and
  passes the address of the first as one more argument; `va_start` stores that address. This is what LLVM's
  WebAssembly back end does, which the callee's `va_arg` code (lowered by clang already) is made for. Without any it
  passes null, which a callee can read in a memory of its own. With addresses of the host there are always 64 bytes to
  read, as [for AArch64](#aggregates-and-the-calling-convention-of-aarch64).
- **Structures by value.** The caller passes the address of a copy.

A function that calls nothing does not move the stack pointer. A frame aligned beyond 16 bytes, or a variable of a
size known only at run time, keeps the stack pointer of entry to restore it.

**An exception that leaves the program** (a trap, one of the host's own that passes through) passes the functions that
would have given their frames back. So an export notes the stack pointer before the call and puts it back in a `finally`
(`ModuleCompiler.BeginGuard`): a host that catches the exception and calls the program again finds the stack as it was.
Without that each such call would take some of the stack for good, until the program wrote below it. A function that
returns may leave the stack pointer elsewhere than it was, and it stays there: so a host gets room on the program's stack
for what it passes (`stackAlloc`). The export of a function that calls nothing has none of this, since such a function
does not move the stack pointer, and the JIT inlines it as before. The other exports take up to a nanosecond more.

`__builtin_frame_address(0)` is the stack pointer. Programs compare it with the address of a variable or with another
frame's, to end a recursion before the stack does. With addresses of the host it is the address of a local of the method,
which holds zero: a program that follows the chain of frames ends there. The frames of the functions that called this one
and the addresses they return to are not known, and are null.

**With addresses of the host the frame is on the thread's own stack** (`FunctionCompiler.Frame.cs`), and there is no
stack pointer. It is one local variable of the method, of a type that is only a size (`Frame48`), and an address in it
is the local's address and a constant (`ldloca`, `conv.u`), which the JIT makes one operand of the instruction that
reads or writes there. The local is not cleared (`InitLocals` is off), as a variable of C is not.

- **Not `localloc`**, which would do as well for the memory: the JIT inlines no method that has more than 32 bytes of
  it, keeps its address in a register, and checks before the method returns that nothing ran over its end. A small
  function with a frame took 3.8 ns a call so, and 2.9 with a local, against 3.2 with a stack in the memory.
- **Alignment.** The JIT puts a structure at an address of 8, whatever its type says. A frame with something in it that
  is to be aligned beyond that has so many bytes more, and its address is rounded up when the function is entered and
  kept in a local. The space for variadic arguments asks for 16 only where one of them does.
- **A function that is several methods** ([below](compiler-codegen.md#a-function-as-several-methods)) has the frame in the method that is
  called, and its parts are given the address.
- **A variable of a size known only at run time** takes its bytes from a region that `localloc` gave, from its end
  downwards. `llvm.stacksave` is how far that has gone and `llvm.stackrestore` goes back there, so an array in a loop
  has the same bytes in every round, where a `localloc` for each would use the stack up. Where the region has not enough
  left a new one is begun, at least twice as large. Going back to a place in one before it means that nothing in the new
  one is in use any more, since it was begun after that place was noted.
- **Inlining.** A caller has the frame of what is inlined into it for as long as it runs, and one that calls itself has
  it each time. So a function with a frame of more than 1 KiB (`InliningOptions.Frame`) is not inlined, and one that
  comes to more with what is inlined into it is left to the JIT.

## Calls

- A call of a function the program defines is a `call`. Where the call's type is not the callee's own (C allows
  it), an argument too many is dropped, one too few is zero, and an integer of another width is converted.
- A call of another name of a function (an alias: a C library's public name of an internal function, its weak
  name of a default) is a call of the function.
- A call of an import is a call of a static method of the host's type bound to the import's module
  (`CompilerOptions.ImportBindings`), or of the pointer the host stored for it.
- A call through a pointer looks the number up in the function table, checks that the entry is a function of the
  type called, and is a `calli`. A null pointer, a number outside the table and a function of another type are
  traps (`TrapException`). With addresses of the host the pointer is [the entry itself](#pointers-to-functions).
- A call through a variable that has only one function to hold is a call of that function (`KnownPointers`). A library with a
  version in C and others for the instructions of a processor calls them through pointers, which it sets at its start:
  compiled for one processor most have one function to be set to (67 of the 75 of libwebp). The variable, what sets it and the
  calls are in three files, and a compiler of one file sees no more than the pointer. Here the whole program is looked at
  before anything is compiled. A word of a variable is known where all that names the variable loads from it or stores to it,
  and what is stored to that word are functions of the program; a variable whose address goes anywhere else, which is
  exported, or which has a section of its own is not, unless it is a constant. Where the word may be two functions the call compares the pointer
  with one of them and calls the one or the other. The JIT can then put the callee in the place of the call. Before the
  variable is set, when a call through it is undefined in C, such a call is no trap but calls the function. LLVM does the
  same within a file (`GlobalOpt`). For Rulidot's host nothing is changed: the modules of a kernel, which are programs of
  their own, may set its pointers.

### Calls that must be tail calls

An interpreter may have a function for each of its instructions, which calls the next one's with
`__attribute__((musttail)) return` (CPython's `--with-tail-call-interp`). Such a chain is as long as the program that is
interpreted, and runs only where each function's frame is given up before the callee runs. A call that the IR marks
`musttail` is therefore a `call` or `calli` with the prefix `tail.` and a `ret` (`FunctionCompiler.TailCalls.cs`); the
frame on the program's own stack is given back before it.

- **The JIT keeps to the prefix**, also in a method that it does not optimize for its size and with
  `DOTNET_JITMinOpts=1`: it jumps where the callee's arguments take no more of the stack than the caller's, and those of
  a `musttail` call are of the caller's types. Where it cannot jump, the runtime makes the call once the method has
  returned, which is slower. **Native AOT makes an ordinary call there**, and a long chain of such functions overflows
  the stack. That is so
  - in a method with `localloc`: a function with a variable of a size known only at run time and addresses of the host;
  - on Windows x64, for a call with a vector of 128 bits or more among its arguments: the calling convention passes the
    address of a copy, which is in the caller's frame (measured there: 14 ns a call by the JIT, for 0.5 otherwise);
  - for a `return_call` of WebAssembly whose callee takes more of the stack.
- **A call that is only marked `tail` has no prefix.** The program does not depend on it, and the JIT inlines no method
  that has the prefix. The inlining plan counts a function with a `musttail` call as one that is never inlined.
- **What a function was given goes on**: the address of its result in memory, and the list of its variable arguments,
  which a call that must be a tail call can pass but not add to.
- **A function that is several methods** makes its tail calls in the method that is called: a part would only return to
  that one.
- **A call of an import** is an ordinary call and a return. So is one whose callee is defined with another result.
- **A structure in memory (`byval`)**, as WebAssembly passes it, would be in the frame that is given up. It is reported
  as not supported; LLVM's own back end refuses the same program.
- **The address of a variable of the caller** is one of a variable that is gone when the callee runs. The compiler warns
  of it ([Calls that cannot work](compiler-packaging.md#calls-that-cannot-work)), since C can come to it with nothing wrong in the source: for
  AArch64 clang 22 passes a structure of more than 16 bytes as the address of a copy in the caller's frame, also in
  such a call, and native code reads what is left of it as well.

clang ignores the attribute for WebAssembly without `-mtail-call`.

CPython 3.14 for AArch64 takes half the time with its interpreter of tail calls for a script of loops, calls and objects,
against the interpreter that is one function (0.8 s for 1.7, with addresses of the host).

### Going back to a place: `setjmp` and `longjmp`

A function of C notes where it is with `setjmp`, and a function that it calls, however deep, comes back there with
`longjmp`: the errors of an interpreter are that (Lua, Duktape), and the way out of many a parser. Native code keeps
the registers in the buffer and loads them again. A method of .NET cannot be entered in its middle, and nothing takes
its frames off the stack but a return and an exception. So a jump is an exception, and the function that noted the
place catches it and goes on from there.

- **The linker makes the functions** (`Jumps`), in a module of their own, where a program refers to `setjmp`,
  `_setjmp`, `sigsetjmp`, `__sigsetjmp`, `longjmp`, `_longjmp` or `siglongjmp` and nothing defines the name once the
  libraries are searched. So no C library has to have them, and none is asked: a program's own function of such a name
  is its own. They are made by the declaration, which gives a pointer and, for a jump, a number of 32 bits. A name that
  is declared another way stays an import. `longjmp` is a call of the runtime that throws (`Ops.LongJump`). `setjmp` is nothing that could be
  called: the place is where the call is.
- **The mask of signals** is kept by `sigsetjmp` where its second argument asks for it, and set again when the place is
  gone back to: a handler that jumps away leaves its signal blocked otherwise. musl has a function that does the one when
  it is given 0 and the other when not (`__sigsetjmp_tail`), and the rewritten function calls it on the way of each,
  unless the argument is the constant 0. The linker takes it from the library for a program that names `sigsetjmp`; where
  there is none (WASI) the argument is not looked at.
- **The header is the C library's**: musl's as it is, and wasi-libc's with `-mexception-handling`, which it asks
  for. Nothing of WebAssembly's exceptions is used then, and `libsetjmp.a`, which has that library's functions, is not linked.
- **A function that calls `setjmp` by its name is rewritten** (`JumpTargets`), after every other pass over the IR,
  which so see the function as LLVM made it. The call notes the place in the buffer (`Ops.SaveJump`: which call of the
  function this is, which of its calls of `setjmp`, and how far the stack is taken) and goes on with 0. A new first
  block asks which place is to be gone to: none when the function is called, and it goes to what was the first block;
  else to a block of that place, which gives the stack back as far as it was taken and goes on after the call with the
  value of the jump. The IR has every way then by which code is reached, and the rest of the compiler needs to know
  nothing of jumps. A block that the program has the address of (a label in a table of a computed `goto`: the
  interpreters of MicroPython and mruby call `setjmp` in the function with their table) keeps that address, which is a
  number of its own and not its place among the blocks: the data was laid out before.
- **The method is one `try` with a filter** around all its blocks (`FunctionCompiler.Jumps.cs`). The filter
  (`Ops.IsJumpTo`) takes a jump to this call of the function; what handles it keeps the place, the value and the stack
  in locals and leaves to the first block, since a `try` of CIL is entered at its first instruction and nowhere else. A
  `ret` leaves to the one place after the `try` that returns.
- **Which call of the function** is told by the address in the host of a variable of its frame, which no other call
  has that is running, in this program or in one beside it. It is in the buffer, with the rest, in 20 bytes that are
  the runtime's own business (every `jmp_buf` is longer): a program copies a buffer and jumps by the copy.
- **A filter runs before anything is left.** A jump whose function has returned finds nobody, and is an exception
  that nothing takes (`LongJumpException`, which says so), with the stack as it was where `longjmp` was called. C
  leaves that jump undefined.
- **Values.** A local of the method holds after a catch what it was last given, and a variable in memory was never
  touched. What is used after a jump has to be in a local that nothing else was given meanwhile, and a jump may
  come out of any call: so every value that the new first block is entered with (the values that are used on a
  way from a place without being computed on it) has a local to itself for the whole function, and shares it with
  no phi. That is as much as C says: a variable that was not changed between the two has its value, and one that
  was changed and is not `volatile` has none that can be relied on. Native code does the same, where a compiler
  keeps every value in memory across a call of a function that returns twice.
- **Such a function is one method**, inlined nowhere, and has no [parts](compiler-codegen.md#a-function-as-several-methods): its frame is
  what a jump goes back to. A call that must be a tail call is reported as not supported there, and so is a call
  of `setjmp` that gives it no pointer or takes from it anything but a number of 32 bits.
- **The methods between the two are left as an exception leaves them.** Their `finally` blocks run, so an export
  gives its lock back; the functions of C among them give nothing back, which is `longjmp`. A method of the host's
  that is between and catches every exception takes the jump away: it lets a `LongJumpException` pass. A call by
  reflection (`MethodInfo.Invoke`) wraps what is thrown, and a jump across it finds nobody.
- **What it costs.** A function that notes a place stores three numbers, and entering a `try` costs nothing. A jump
  is a throw and a catch of .NET: 2.7 µs through one method, 7 through ten and 43 through a hundred (.NET 10, x64),
  where native code takes some nanoseconds. Lua 5.4 takes 4.5 µs for `pcall(error)` (0.2 natively), and 5 µs for a
  coroutine's `yield` and `resume` (0.1), since it leaves a coroutine by `longjmp`; a call of `pcall` without an
  error takes 0.2 µs for 0.05. A program that jumps in its inner loop is slow.

Lua 5.4.7 passes its tests so (`all.lua` with `_U=true`, without the lines that ask musl for a locale with another
decimal point), with a memory of its own and with addresses of the host. Duktape 2.7.0, whose every `throw` of
JavaScript is a `longjmp`, prints for each of the 1,133 tests of its repository that are not marked slow
(`tests/ecmascript`) what it prints natively; with a memory of its own, two of them need more than the stack of 1 MiB
(`--stack-size`), which they recurse into as deep as Duktape lets them.

What does not work:

- **A jump to another stack.** Coroutines that are made of `setjmp`, `longjmp` and a stack of their own
  (`sigaltstack`, `makecontext`) run on one stack natively as well, each on its part of it. Here the methods of .NET
  are on one stack, and a jump only ever leaves methods.
- **`setjmp` through a pointer** is a trap (`TrapException`): a place is noted by a call that names the function.
- **`__builtin_setjmp` and `__builtin_longjmp`**: clang has neither for WebAssembly or for Linux on AArch64.
- **In an object of WebAssembly** the names are imports as before. clang's back end makes of them either calls
  that work nowhere, or the instructions of exceptions, which are not read.

### Exceptions of the program's language

A `throw` of C++ and a panic of Rust's leave one function after the other until one of them takes it. LLVM writes a call
that this may happen in as an `invoke`, which names a landing pad: a block that is entered with a pointer to the
exception and with a number that says what the pad takes it for, and that destroys what the function has, or handles the
exception, or both. Natively a library walks the frames of the machine's stack for it (libunwind, libgcc) and reads
tables that the compiler has made for each function. No program can see the frames of .NET's methods, but .NET's own
exceptions pass them in the same way. So what is thrown is an exception of .NET with a pointer in it (`UnwindException`), and
a function with a landing pad catches it. It is there for programs of Linux on AArch64.

**Who decides whether a pad takes an exception** is the program's own code: the personality, a function of the language's
runtime (libc++abi, Rust's `std`) that is given the function's table and the exception. Rilica compiles it as it is, with
the rest of that runtime, and so knows nothing of the types of C++. What it has to make is what lies between the two:

- **The table** (`LandingTable`, in the form that the Itanium C++ ABI gives and every personality reads). The linker makes
  it, since it is data with the addresses of types in it, and data has its place before anything is compiled
  (`Landings`). The place of a call in a function, by which a table is searched, is the number of its pad: the table begins
  at the function's address and each of the calls is one byte long, as far as the personality can tell.
- **The functions of the unwinder** (`_Unwind_RaiseException`, `_Unwind_GetLanguageSpecificData`, `_Unwind_SetGR` and the
  others of the ABI's level 1), which the linker makes where a program refers to them, as it makes `setjmp` (`Unwinder`).
  They are few lines each. `_Unwind_RaiseException` throws; the others read and write what `__rilica_unwind_land` has in
  its frame, which asks a personality about one pad: first whether it takes the exception, then what it is entered with. A
  library that has such functions itself (libunwind) is an error in a program with landing pads: it would find no frames.

A pad that only cleans up is most of them (two thirds in libc++), and is entered by every exception. It has no table, and
nobody is asked. So C with the `cleanup` attribute, compiled with `-fexceptions`, needs no runtime at all.

**In the method** (`FunctionCompiler.Landings.cs`) an `invoke` is a `try` around the call alone, with a `catch` of
`UnwindException` that does nothing but keep the exception in a local and leave. What follows is code of the method like any
other: the exception goes where the pad reads it, the program's stack pointer goes back to where it was at the call, and the
pad is asked. An exception that it does not take is thrown again there. To throw it out of the handler (`rethrow`) would
be shorter and keeps the frames of .NET's first throw on the stack, 7 to 15 KB for each function that it passes, until
somebody takes it: a recursion of some hundred calls was too deep for a thread's 8 MB.

- **A call costs nothing where nothing is thrown** but what it costs the JIT to know less: a value that a pad uses is in
  memory across the call, and a method with a `try` is not inlined unless it is asked for ([Inlining](compiler-codegen.md#inlining)).
- **A throw is slow**, as every exception of .NET is: 5 µs to one function further up, and 1.6 µs for each function on the way
  whose pads do not take it, where native code takes 1.1 and 0.2 µs (.NET 11, x64).
- **What is behind the call is not run** on the way to the pad, which every pass over the IR would have to know that puts something at
  the end of a block, for a phi or in front of a loop. None does: `WaysToPads` gives each of the two ways a block of its own
  first, which such code goes into, and takes the empty ones out at the end. What a pad needs all the same of what is
  computed behind the call is moved in front of it then. Where that cannot be done, for a load or the call's own result, it is
  an error of the compilation, and never another value.
- **`setjmp` in an `invoke`** loses its `try` (`JumpTargets`): it is a place, and throws nothing.

**Whose exception it is.** A process can have several programs, and a program several runs. An exception of one gets into the
functions of another by a method of C#'s that the one calls and that calls the other. The pointer in it means nothing
there. So it says which run it is of, by an object that all functions of a run know (the memory, or with addresses of the host
the table of functions), and passes everybody else's pads. So do the other exceptions of .NET: a `longjmp`, the end of the
program or of a thread, a trap, and what a method of the host's throws. Nothing is destroyed on their way, as nothing is
by a `longjmp` or by `exit`; a mutex that a `std::lock_guard` holds stays held, if the program is called again.

**Where nothing takes an exception** it gets to where the host has called the program, and does not leave it. What the host calls
there is a function that the linker makes, which calls the program's own and has a landing pad for what comes out of it
(`EntryGuards`), so all that has been said is so there too, in every host. The program's own calls and pointers, and so those of
`FunctionPointers`, are to the function itself: an exception goes through it to whoever has called it.

- The start of a program or of a library, and the first function of a thread, end the program: `std::terminate` is called with the
  exception as the one that is handled, so a handler of the program's (`std::set_terminate`) is asked and libc++abi says
  what was thrown. Where there is no such function it is `abort`, and a trap without that. Natively the program ends without
  having destroyed anything; here everything on the way has been by then, which C++ allows.
- An exported function that C# calls ends the exception, as a `catch` around it would: what was thrown is destroyed, and
  `std::uncaught_exceptions()` counts none. C# has an `UnwindException` that names the type as C++ does
  (`St12out_of_range`), and can call the library again. A function that C# calls by a pointer, or one with variable
  arguments, lets the exception itself out. So does the C between a callback and the program, which has no pads:
  an exception of a comparison of `qsort`'s passes it, where musl ends a native program.

A program that throws nothing has none of these functions, and is compiled as it was.

What does not work:

- **WebAssembly.** The IR of clang's `-fexceptions` is the same there, but the numbers of the two registers by which a
  personality answers are not: both are -1. `-fwasm-exceptions` is other IR (`catchswitch`). A landing pad is
  [reported](compiler-packaging.md#what-is-not-compiled) for these targets.
- **An unwinder that finds more**: `_Unwind_Backtrace` sees no frames, and `_Unwind_ForcedUnwind` (by which glibc ends a
  thread) fails. `_Unwind_RaiseException` does not come back where nobody takes the exception, so a runtime that does something
  else than to end the program then does not get to it. musl, libc++abi and Rust's `std` need none of this.
- **Landing pads in machine code.** An exception passes a function that an object of machine code has. One in which it would
  destroy something is refused with its object: compilers put the address of its personality in a group of which a program has
  one (COMDAT), which is an [error](../support-status.md#objects-of-other-compilers).

## Aggregates, and the calling convention of AArch64

What clang's IR for WebAssembly and for AArch64 have in common is nearly everything: a program for
`aarch64-unknown-linux-musl` is a program of 64-bit pointers whose instructions are compiled as those of any other.
What differs is what a front end already decides of the calling convention, and a pass over the IR of a function,
before it is compiled, puts it into instructions that every program has (`FunctionLowering`, `Aggregates`). A
function that has none of it is not touched, and an assembly of a WebAssembly program without it is the same bytes.

- **An aggregate as a value** (`[2 x i64]`, `{ double, double }`), which clang makes for AArch64 of a structure
  that is passed or returned in registers, is its leaves: each scalar of it is a value of its own. A parameter, a
  load, a store, a phi and a `select` of an aggregate are one for each leaf; `insertvalue` and `extractvalue` are
  no code. This is not of AArch64 alone: the same is compiled for WebAssembly, where it was reported before.
- **A returned aggregate** of more than one leaf is stored by the callee where the caller says: the address is one
  more argument, the first, and is in the caller's frame. An aggregate of one leaf is returned as that. A return
  of several values as a `ValueTuple`, which would stay in registers for two, is a later optimization.
- **Variable arguments** are stored by the caller as AAPCS64 lays them out on the stack: in slots of 8 bytes, a
  value aligned to 16 at a multiple of 16, a structure as it is in memory. The address of the first is one more
  argument, the last. `va_start` fills the 32 bytes of AArch64's `va_list` so that there are no registers left to
  read from (`__gr_offs` and `__vr_offs` are 0): the code that clang makes of `va_arg` then takes every argument
  from the stack. `va_copy` copies the 32 bytes. The caller has room for at least 64 bytes, however little it passes:
  a function of AArch64 saves the eight registers for arguments before it reads the first, and may read those that
  nothing was passed in, as musl's `fcntl` and `syscall` do. A variable argument marked `byval` is reported as not
  compiled; clang makes none for this target.
- **Constrained operations** (`llvm.experimental.constrained.*`, of code compiled with `-frounding-math` or for
  `#pragma STDC FENV_ACCESS`) are the plain ones. The rounding is always to the nearest, and which floating-point
  exceptions an operation raised is not observable: `fetestexcept` says none, and musl's `fesetround` for a target
  without a floating-point environment says that it succeeded and changes nothing.
- **A table of strings** is a table of distances for AArch64, unless clang is told that the code is not to be
  moved: `llvm.load.relative` is a load and an addition.

Of assembly in C the compiler knows single instructions that libraries write so: `umaddl` (a product of 32 bits
by 32 added to 64), which xxHash has, those for a CRC (below), which zlib has, and those by which threads wait for each
other and know themselves (below), which mimalloc has. Other assembly is
[translated from its machine code](aarch64.md#assembly-in-c).
clang vectorizes for AArch64 by itself, also to vectors of more bits than a processor has ([Vectors](compiler-codegen.md#vectors)), and no option is
needed for that. `-march=armv8-a+nosimd` has it make none. The results are the same, and so is the time of a library
that computes little by loops, while loops of arithmetic take several times as long without
([programs-benchmark.md](../programs-benchmark.md)). A plain `char` is unsigned, as everywhere on AArch64.

**Functions written by hand with `arm_neon.h`** are compiled as they are. clang makes plain instructions of most of that
header. What no instruction of the IR is by itself it leaves as an intrinsic (`llvm.aarch64.neon.*`), and
`FunctionLowering.Neon.cs` makes each of plain instructions before the function is compiled, as Arm's manual describes
it for an element: sums and products that stay in their range, halves of sums, shifts by a count that may be negative,
results of half the bits, the conversions to integers with each rounding, what is computed of pairs and of all elements,
the loads and stores of structures (a load or a store and shuffles) and the tables (`tbl`, `tbx`, a `Shuffle` for each
16 bytes of the table). So the code runs on any processor that .NET runs on, by the instructions that the JIT finds for
the plain operations and not by the one instruction that AArch64 has. The estimates of 1/x and 1/sqrt(x)
(`FunctionLowering.NeonFloats.cs`) have the bits that Arm describes and not better ones, so that a program gives what it
gives on an AArch64 machine; that takes a division each, and is slower than to divide. Floating point is rounded to the
nearest always, and the bit that says that something was out of range (`FPSR.QC`) is not kept.

These are all functions of the header that plain ARMv8-A has, those that move and convert vectors of half precision
among them (`float16x4_t`: `vcvt_f16_f32`). Of what ARMv8-A may have and clang has to be asked for (`-march=armv8-a+…`)
these are compiled: arithmetic of half precision (`+fp16`: `vfmaq_f16` and the rest, and `arm_fp16.h` for one number),
sums of products of bytes (`+dotprod`: `vdotq_s32`; `+i8mm`: `vusdotq_s32`, `vmmlaq_s32`), `vqrdmlahq_s16` and its like
(`armv8.1-a`), the instructions for a CRC, those for ciphers (`+crypto`: `vaeseq_u8`, `vmull_p64`, `vsha256hq_u32`), and those for SHA-3
(`+sha3`: `veor3q_u8`, `vbcaxq_u8`, `vrax1q_u64`, `vxarq_u64`), which are two or three plain operations each and which the folding of a CRC has as
well. The others are reported as not compiled: SHA-512, SM3 and SM4, complex numbers, products of `bfloat16_t`, SVE. A library
that asks at run time what the machine has (`getauxval(AT_HWCAP)`) is told what [machine code finds as
well](aarch64.md#the-processor-that-a-program-finds). (`vcvth_n_f16_s32`, `vcvth_n_s64_f16` and the others
of one half and an integer with digits after the point take the lower 16 bits of the integer, or give one with the limits
of 16, also where its type has 32 or 64: Arm's description of the header names the instructions for 16 bits for all of
them, and clang uses those. Above the 16 bits they leave zeros, so that -5 is 65531 in an `int32_t`, as on a machine.)

**Sums of four products of bytes** are the instruction on Arm64. x64 has one of them with AVX-VNNI (`vpdpbusd`: bytes
without a sign by bytes with), of which the others are made by moving a factor by 128 and taking back what that adds.
Without it they are two sums of two products of 16 bits (`pmaddwd`): of the even bytes, and of the odd ones. .NET has no
method for the mixed one on Arm64, which is two of the others there, and the products of matrices are two sums of four on
every processor.

**The instructions for a CRC** (`crc32b`, `h`, `w` and `x` for 8 to 64 bits of data, and `crc32cb` to `crc32cx` for the
polynomial of Castagnoli) are compiled as the functions of `arm_acle.h` and as assembly of one of them
(`InlineAssembly.TryParse`). clang has them with `-march=armv8-a+crc` and not by itself, so whoever compiles the C asks
for them, and a library that looks for `__ARM_FEATURE_CRC32` then uses them. They are methods of the runtime
(`Ops.Crc32.cs`), which take what the processor has:

| | AArch64 | x64 | Without either |
|---|---|---|---|
| `crc32w`, `crc32x` | the instruction | two products without carries (`Pclmulqdq`) | a table, a byte at a time |
| `crc32b`, `crc32h` | the instruction | a table, which is faster for a byte than the products | a table |
| `crc32cb` … `crc32cx` | the instruction | the instruction of SSE 4.2 | what .NET has (`BitOperations.Crc32C`) |

On x64 a `crc32x` takes about twelve cycles, and in a loop each waits for the one before. C code that knows that the
instruction is fast has nothing beside it, where C code without it looks several words up at a time. So a loop that is
nothing but `crc32x` over the words of memory gets a call before it that does most of its turns at once
(`ChecksumLoops`, `Ops.Crc32Words`): 16 bytes are taken by a product each to where they are 16 or 64 bytes further on
(folding), and four such products run beside each other.

- The loop stays. The call does an even number of the turns that are certain to be followed by another, and the loop
  begins with what is left, at least one turn. So no other bytes are read than by the loop alone, and what is used after
  the loop comes from its last turn.
- Whether to is asked at run time (`Ops.Crc32Turns`): none on AArch64, none without `Pclmulqdq`, and none of fewer than
  four turns, which the loop does in less time.
- It is done to a loop of one block with one load of 8 bytes, 8 bytes further each turn, that is neither volatile nor
  atomic, whose word goes into the sum and nowhere else, whose sum goes into the next turn alone, and whose end is a
  comparison of something that each turn adds the same to with something that stays. A loop that stores, calls, reads
  backwards or looks at the sum on the way is left as it is, and so is one of `crc32cx`, or one that clang unrolled.
- It is done with `--address-model host` alone. In a memory of the program's own each address is masked, so that the
  words of a loop need not be beside each other.

A program may keep such a sum in 64 bits, as zlib does (`unsigned long`). In C for AArch64 that costs nothing, since the
instruction clears the upper half of its register. The JIT does not count on that and clears it once more, by an
instruction that the next `crc32x` waits for, and a loop took a third longer on an Apple M4. So a phi of 64 bits that
carries a sum gets 32 (`ChecksumSums`), where all that comes into it is known to have no more than those: a checksum, a
number that was widened, a constant, `&` with a mask, and `|` and `^` of such. The next checksum takes it as it is, and it
is widened where it is used as anything else. This is done with either kind of address, and to no other phi.

zlib's times by the length of the data are in [programs-benchmark.md](../programs-benchmark.md) (The CRC of zlib).

**The instructions of threads** are compiled as assembly and as what clang has for them (`arm_acle.h`,
`__builtin_thread_pointer`). A template has one of them and no operand but the result of `mrs`; any other is reported.

| Instruction | What it is here |
|---|---|
| `yield`, `wfe`, `isb` | `Ops.Pause`: `yield` on Arm64, `pause` on x64, elsewhere nothing |
| `sev`, `sevl`, the other hints of `arm_acle.h` | No instruction |
| `dmb`, `dsb`, of any kind | The full barrier, as `fence seq_cst` ([Atomic operations](compiler-codegen.md#atomic-operations)) |
| `mrs x0, tpidr_el0`, `llvm.thread.pointer` | The thread pointer of musl |

`wfe` sleeps until another processor has an event for it, but may return without one, and C code has it in a loop that
looks again: so no thread sleeps here, and `sev` has none to wake. `isb` has the processor fetch its instructions again,
which has no meaning for CIL. Loops that wait have it because that takes a while, where `yield` does nothing on many
processors of Arm's. `__builtin___clear_cache` (`llvm.clear_cache`), by which a program says that it has written machine
code, is nothing: no machine code of a program's own runs here.

A loop reads what it waits for again after each of them. The C compiler sees to that, with a load that is as any other,
and the JIT would take the load out of the loop, which then never ends. So `Ops.Pause` has a barrier for loads besides
(`Volatile.ReadBarrier`), which is no instruction on x64 and `dmb ishld` on Arm64.

The same goes for a loop that has no more than a barrier for the C compiler in it (`__asm__("" ::: "memory")`, or a hint
that is no instruction here). That is the barrier for loads by itself, but only where any thread may call the program:
with addresses of the host, and no state in an object (`ModuleCompiler.KeepsCompilerBarriers`). Elsewhere it is nothing.
A kernel has thousands of them, and reads what other threads write with volatile loads, which the JIT keeps where they
are. An empty template that only hides a value, and does not say that memory changes, is nothing everywhere.

On macOS, a process that runs child processes while a thread waits in such a loop may stop for ever, by a fault of .NET
([dotnet/runtime#134669](https://github.com/dotnet/runtime/issues/134669)) that a loop in C# has as well: the signal by
which a garbage collection stops a thread that makes no call is lost when a child process ends at that moment.

The thread pointer is what musl's `__get_tp` returns, by a function of the sysroot (`__rilica_get_tp`) that the linker
takes from the library when the program has either of the two. It is another one for each thread, stays the same as long
as the thread lives, and is never 0, since a thread that is new to the library joins it there. What lies at that address
is musl's, as natively. In a program without musl both are reported as not compiled. The register cannot be written
(`msr`).
