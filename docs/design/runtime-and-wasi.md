# The runtime and WASI host (`Rilica.Runtime`, `Rilica.Wasi`)

*Part of the [Rilica design documentation](../design.md).*

## The runtime (`Rilica.Runtime`)

- `LinearMemory`: the memory; guarded where the platform can reserve address space for it. A guarded memory can
  grow where it is, up to the `Maximum` its host sets: a program's `memory.grow` (what a C library's allocator is
  built on) asks the memory, and `memory.size` reads its size, so every instance on it sees it grow. `Maximum` is
  the memory's size until the host says more: a kernel is given all of its memory at once and gets no more. On
  Rulidot's host the size is a number in the state, and a request for more is refused.
- `FunctionTable`: 16-byte entries, a method's address and the number of its type. After those of the program's
  functions there may be some for exported functions that only the caller has pointers to, and some for methods of its
  caller's (`AddCallback`, `RemoveCallback`), which are given out under a lock.
- `Ops`: the helpers generated code calls, small and inlined. Their names and signatures are the interface between
  the compiler and compiled assemblies: a method is added, never changed. A copy or a fill of more bytes than lie
  behind a guarded memory's addresses (4 GiB) stops the program: a shorter one that leaves the memory ends in the
  guard, and a longer one could reach the host's own memory. `CreateImage`, `CopyBlock` and `FillBlock` are for a
  program with addresses of the host.
- `ProgramLock`: what an export of a program with addresses of the host holds while it runs, where one thread at a time
  is to run it.
- `LongJumpException`: a `longjmp` on its way to the function that called `setjmp`
  ([above](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp)). A caller sees it only where no such function is there any more.
- `UnwindException`: an exception of C++ or a panic of Rust's, on its way through the program or out of it
  ([above](compiler-memory-and-calls.md#exceptions-of-the-programs-language)).
- `MachineCpu`: which instructions a program for AArch64 finds that not every processor has
  ([above](aarch64.md#the-processor-that-a-program-finds)).
- `TrapException`, `AtomicWaiters`.

## The host of WASI (`Rilica.Wasi`)

A C program needs a C library, and a C library needs an operating system. wasi-libc is written to WASI
(`wasi_snapshot_preview1`), 45 functions that a WebAssembly module imports, and wasi-sdk ships it as archives of
bitcode (the sysroot's `lib/wasm32-wasip1/llvm-lto`), which are linked and compiled with the program like its own
files: `crt1-command.o` is the start, `libc.a` the rest. What is left of the program's needs is those imports, and
`Rilica.Wasi` answers them.

- **The imports are static methods** of `WasiSnapshotPreview1`, named as the imports, which the program is
  compiled to call (`--import wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi`). They find
  their `WasiHost` by the thread: the one that `WasiHost.Run` (or `Enter`) made the thread's, or `WasiHost.Default`.
  A static method has nothing else to find it by, and a program compiled with its state in static fields is one
  instance to an assembly anyway.
- **What the host gives** is what it is told: arguments, environment, the three standard streams (the process's
  unless set), a `TimeProvider` for the clocks, a source of random bytes, how to sleep. With all of them set a run
  can be repeated exactly.
- **Files** are under the directories the host opens for the program (`Preopen`), each under the name the program
  knows it by; wasi-libc finds a path's directory by the longest such name. A path is followed name by name and
  one that leaves its directory is refused (`ENOTCAPABLE`). A symbolic link of the host's file system is followed
  wherever it leads, and none is made: the host is no sandbox against a directory that has links out of it.
  `path_rename` of a directory is what the other host has
  [there](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls).
- **An error** of the host's own work (a file that is not there, a pointer outside the memory) is the number the
  program expects (`WasiErrno`). There are no sockets and no signals: those functions answer `ENOTSUP`.
- **The end.** `proc_exit` is an exception (`WasiExitException`) that `WasiHost.Run` turns into the code it
  returns: nothing of the program runs after it, and nothing of the process ends.

A program without `main` (a library) is linked with `crt1-reactor.o` instead; its host calls `_initialize` once and
then what it exports, inside `WasiHost.Enter`.

A `long double` is a number of 128 bits there (Values, above). wasi-libc's `printf` and `scanf` do not convert one
unless `libc-printscan-long-double.a` is linked before `libc.a`, which is the library's own arrangement and not this
tool's. Its `sinl`, `cosl` or `sqrtl` compute all 113 bits; its `expl`, `logl` and `powl` are the functions of a
double under another name, in any runtime.

wasi-sdk's `libc.a` has one member that is no bitcode: `atexit.o`, which is kept out of LTO on purpose, since LLVM's
WebAssembly back end makes calls of `__cxa_atexit` after it. It is read as the object it is (Objects of
WebAssembly, above), so what a program registers for its end (`atexit`, the destructor of a C++ static object)
runs when `main` returns or `exit` is called, the last registered first.

A program of C++ is linked the same way, with `libc++.a` and `libc++abi.a` before `libc.a`, and compiled with
`-fno-exceptions`, as the sysroot's libraries are: containers, strings, streams, classes with virtual functions
and static objects work. Exceptions are there for programs of Linux only
([above](compiler-memory-and-calls.md#exceptions-of-the-programs-language)).
