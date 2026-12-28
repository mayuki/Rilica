# Rilica

Rilica (**A**ssorted tools for **CIL** and **IR**, spelled backwards) compiles LLVM IR to CIL (.NET IL). It is a toolkit of a linker and a compiler: C is compiled by clang to
LLVM bitcode, `rilica` links the bitcode by a linker script and compiles the linked program to a .NET assembly, with
nothing in between.

It is made so that [Rulidot](https://github.com/mayuki/Rulidot)'s kernel, Linux built for the `arch/wasm` port of
[unkernel](https://github.com/pithings/unkernel), can be compiled to CIL from the C compiler's own intermediate
form instead of from WebAssembly. [docs/kernel-direct-cil.md](docs/kernel-direct-cil.md) is the study it started
from.

## Status

What is supported and what is not, by instructions, system calls and features of languages, is in
[docs/support-status.md](docs/support-status.md). What works so far:

- The UP kernel that Rulidot uses (Linux 7.3.8, unkernel's patch series and Rulidot's patches) builds through
  Kbuild with Rilica as its linker, and compiles to an assembly: 1,159 modules, 23,412 functions, in about 7 seconds
  after the C files are compiled. The SMP kernel builds and compiles the same way. Neither needs a change of the
  kernel's sources.
- **Both kernels run on Rulidot's host as it is.** Compiled with `--host rulidot`, the assembly has the shape that
  Rulidot's own compiler of WebAssembly writes (`Wasm.State`, `Wasm.F0`..., `Wasm.Binding`, a description of the
  program as a resource), and Rulidot starts it from the assembly alone, with no kernel file: the base shell and
  guest programs on one CPU and on several, snapshots, the devices, the kernel precompiled by crossgen2 or linked
  into Rulidot's Native AOT executable. Of Rulidot's 177 integration tests, the 131 that run a machine on a saved
  kernel assembly pass on it; the others are about the WebAssembly kernel file and Rulidot's compiler of it. It
  boots as fast as Rulidot's own kernel, and twelve paths of the kernel's own work take 0.96 to 0.98 of the time
  they take with Rulidot's own, which is about what the measurement tells. See [docs/kernel.md](docs/kernel.md).
- The libraries of C# that Rulidot links into a kernel (methods that run in the kernel's initialization or are
  files of procfs, an input driver) are linked into these kernels too, unchanged, by C on the kernel's side in
  place of a rewrite of the WebAssembly module (`eng/kernel/rulidot/build.sh --module`, `rilica modules`).
- **Built by clang 22, as Rulidot builds its own, the kernels are laid out as wasm-ld lays them out.** The same
  sources compiled by the same clang 22.1.8 and linked by unkernel's wasm-ld and by Rilica have every piece of
  data and every symbol at the same address (22,262 pieces of the UP kernel, 23,922 of the SMP kernel); their
  memories differ in the numbers of functions and in the banner. On these kernels Rulidot's container tests pass
  (235 of 236, the other reads the kernel file; with nine lines of Rulidot changed, so that its containers take
  the kernel's description from a saved assembly), and Alpine and Debian boot from their images with the network,
  on one CPU and on four.
- Without Rulidot, both kernels boot on the sample host ([samples/KernelBoot](samples/KernelBoot)) until they
  start their first process, in an assembly of Rilica's own shape on Rilica's own runtime.
- **C programs with a C library run.** A program compiled for `wasm32-wasip1` is linked with wasi-libc (as
  wasi-sdk ships it for LTO: archives of bitcode) and compiled with it to one assembly; `Rilica.Wasi` is the host of
  the WASI functions the library is written to (files, clocks, arguments, the standard streams). `printf`,
  `malloc`, stdio on files, directories, the functions of `<math.h>`, `long double` (a number of 128 bits,
  computed in software) and what is registered with `atexit` work. So does C++ with libc++, compiled without exceptions: containers, strings, streams, virtual
  functions, static objects and their destructors. What a program has that is not compiled yet is listed,
  function by function, instead of compiled wrongly.
- **C programs built for Linux on AArch64 run**: a program that knows nothing of WebAssembly is compiled
  for `aarch64-unknown-linux-musl` and linked with musl, which `eng/musl/build.sh` builds as bitcode.
  `Rilica.LinuxSyscalls` is a small host of the Linux system calls the library makes (files, memory, clocks, the
  standard streams). `printf`, `malloc`, stdio on files and directories, `qsort`, `strtod`, the functions of `<math.h>`
  and `<complex.h>` and `atexit` work, and sockets, pipes, `poll`, `epoll` and `eventfd`, on Windows and macOS too:
  nginx serves HTTP so. So do `setjmp` and `longjmp`, for any target: a jump is an exception of .NET that the function
  that called `setjmp` catches, which takes microseconds
  ([docs/design.md](docs/design.md#going-back-to-a-place-setjmp-and-longjmp)). Lua passes its tests so. Threads
  (`pthread_create`, C11's) are .NET's, in a program whose pointers are addresses of the process. Signals of other
  processes (`kill`, Ctrl+C), of the program's own and of its timer (`setitimer`) have their handlers called at its next
  system call or read of a volatile variable, or are read from a descriptor (`signalfd`)
  ([docs/design.md](docs/design.md#signals)). Other programs are
  started by `posix_spawn`, `system` and `popen`, but not on Windows, and not by `fork`, of which a program is told when
  it is compiled. So does C++ with its standard library, which `eng/libcxx/build.sh` builds as bitcode (LLVM's libc++), and
  with exceptions, which are .NET's with one of C++ in them
  ([docs/design.md](docs/design.md#exceptions-of-the-programs-language)). llama.cpp writes the text that it writes natively
  so, and passes the 18 of its tests that were tried.
- **Such a program starts by itself.** `rilica compile --executable` makes one assembly of a program and its C library
  that `dotnet program.dll` runs as the process that it is in, with no host to be written for it. It is a command like
  any other: in a pipe it ends when nobody reads it any more, and it has the process's user. busybox with 34 commands
  is one of 534 KB. Published by the .NET SDK it is a file that the system starts: 3.0 MB when compiled ahead
  (Native AOT), which need no .NET and take 6 ms for an `echo`. This is new, and may change.
- **An application of .NET runs such a program in its own process.** `rilica compile --hosted` makes a class of it:
  `await Ffmpeg.RunAsync(arguments)` in place of starting a process. Its standard streams are any `Stream` of the
  application's, it can be stopped, and several run at once, each with threads of its own. A server such as nginx can be
  given a network that is only inside of the application, with no port of the system's. This is new, and may change.
- **A library of C is called from C# by its functions alone**, as through P/Invoke but with no native code: compiled so
  that its pointers are addresses of the process, it takes a buffer of the caller's where it is, and its first call
  starts it with its C library ([samples/ZlibFromCSharp](samples/ZlibFromCSharp) calls zlib so). It can be one file
  that shows the library's functions and nothing else. Several threads may call it at once, as they may a native
  library: the locks of the C library work, and each thread has its own `_Thread_local` variables. A static method of
  C# can be what it calls back. Its `malloc` is .NET's `NativeMemory`: C and .NET may free each other's blocks, but for
  aligned ones, and an error of the C code's with a block damages the process's own heap, as a native library's does
  ([docs/design.md](docs/design.md#a-malloc-that-is-nets)). This is new, and may change.
- **Libraries of C are as fast as on a runtime of WebAssembly.** zlib, Zstandard, LZ4, bzip2 and SQLite compile
  as they are, and 23 paths of them (compression and decompression at several levels, the work of a database in
  memory) take 1.30 times what the same C takes compiled for the host, at the geometric mean; the same programs
  take 1.40 times on Wasmtime and 1.31 times on Node.js. A function that is more than the JIT optimizes as one
  method, as the loop of SQLite's bytecode is, is compiled as several.
  As one executable compiled ahead (Native AOT) they take as long, and start in 10 ms for 60; precompiled for
  the runtime (ReadyToRun) they take as long as well, and the first pass of a path 1.4 times the host's for 2.3.
  See [docs/programs-benchmark.md](docs/programs-benchmark.md).

## How it is used

```sh
# C to bitcode, for a target the toolkit compiles: wasm64 (a kernel), or wasm32 (most other programs)
clang --target=wasm64-unknown-unknown -O2 -ffreestanding -nostdlib -c -emit-llvm program.c -o program.bc

# Link and compile to an assembly
rilica compile program.bc --export-all -o Program.dll

# Several files, which LLVM optimizes as one before they are compiled (a function is inlined across them)
rilica compile program.bc library.bc --export-all --lto -o Program.dll

# What a program's IR is made of
rilica inspect program.bc

# With the lines of the source, so that a stack trace names the C file and line: clang -g, and a PDB beside the
# assembly (Program.pdb), or inside its file with --debug embedded
clang --target=wasm64-unknown-unknown -O2 -ffreestanding -nostdlib -g -c -emit-llvm program.c -o program.bc
rilica compile program.bc --export-all --debug portable -o Program.dll
```

A host loads the assembly, gives it a memory and calls what it exports:

```csharp
using var memory = LinearMemory.Allocate(64 << 20);
Program.Module.Initialize(memory);
int result = Program.Exports.add(2, 3);
```

That program has a memory of its own: its pointers are offsets into it, and an access by a wrong one does not reach
the rest of the process. A library that C# code calls can have the process's own addresses instead, as a native
library has, so that a buffer is passed as it is and nothing is copied:

```sh
clang --target=aarch64-unknown-linux-musl -O2 -ffreestanding -nostdlib -c -emit-llvm sum.c -o sum.bc
rilica compile sum.bc --export sum --address-model host -o Sum.dll
```

```csharp
int[] values = [1, 2, 3];
fixed (int* p = values)
{
    long total = Sum.Exports.sum(p, values.Length);     // long long sum(const int *values, long long count)
}
```

There is nothing to initialize before: the first call does that. Several threads may call at once, as far as the C code
is written for it: its variables are on the stack of the thread that calls, and those that are `_Thread_local` are that
thread's own. It is for programs of 64-bit pointers (`wasm64`, AArch64). What is lost is the isolation: a wrong pointer
damages the process, as in a native library. `--script`, `--max-memory`, `--stack-size`, `--unused-low-memory`,
`--host rulidot` and a shared memory do not go with it. [docs/design.md](docs/design.md#addresses-of-the-host) has the
details.

Where the library takes a pointer to a function, a static method is made one by the class `Callbacks`, which has a
`Create` for each type of function that the library calls so:

```csharp
static unsafe int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
static readonly unsafe void* s_compare = Library.Callbacks.Create(&Compare);

fixed (int* p = values)
{
    Library.Exports.sort(p, values.Length, s_compare);  // void sort(int *, long, int (*)(const void *, const void *))
}
```

An object of the caller's goes through the `void *` that such a function has for it, as a `GCHandle`. There may be 256
callbacks at a time unless `--callback-slots` says otherwise ([Callbacks](docs/design.md#callbacks)).

A function that the library exports is passed by `FunctionPointers`, which has a method of the same name:
`FunctionPointers.sqlite3_free()` is what `sqlite3_bind_text` takes to free a text
([Pointers to exported functions](docs/design.md#pointers-to-exported-functions)).

A program with `main` is linked with its C library, and `--executable` makes an assembly of it that starts by itself:

```sh
eng/musl/build.sh                               # once; the sysroot is in artifacts/musl-sysroot/aarch64 ($MUSL)
clang --target=aarch64-unknown-linux-musl -nostdinc -isystem $MUSL/include \
    -isystem $(clang -print-resource-dir)/include -O2 -c -emit-llvm hello.c -o hello.bc
rilica compile hello.bc $MUSL/lib/crt1.o $MUSL/lib/libc.a --executable -o hello.dll
dotnet hello.dll world
```

One of C++ has two libraries more, and their headers before all others:

```sh
eng/libcxx/build.sh                             # once, and again whenever eng/musl/build.sh has made the sysroot anew
clang++ --target=aarch64-unknown-linux-musl -nostdinc -isystem $MUSL/include/c++/v1 -isystem $MUSL/include \
    -isystem $(clang -print-resource-dir)/include -O2 -c -emit-llvm shapes.cpp -o shapes.bc
rilica compile shapes.bc $MUSL/lib/crt1.o $MUSL/lib/libc++.a $MUSL/lib/libc++abi.a $MUSL/lib/libc.a --executable -o shapes.dll
```

The program is the process that it runs in, on Linux, Windows and macOS: it has the arguments, the environment, the
standard streams, the current directory and the files of the process, which ends with its exit code. `hello.dll` has all
in it that the program needs of Rilica; `hello.runtimeconfig.json`, which is written beside it, names the runtime for
`dotnet`. The program's pointers are addresses of the process unless `--address-model isolated` says otherwise.

On Windows the program finds the drives in its `/`: `C:\data` is `/C:/data` to it. Its user may write `C:\data` and
`..\data` as arguments, and `C:\data` in an environment variable, and nowhere else: in a file with settings, or a list
of files, it is `/C:/data`, since what a program reads may be from anybody. A `/` does in arguments as well, and is
better for a server's, and in the middle of one (`key=../data/x`): [The host of Linux system
calls](docs/design.md#the-host-of-linux-system-calls-rilicalinuxsyscalls) says why.

One for WASI is made by the same option, and sees no files but those of the current directory, which is its `/`:

```sh
# wasi-sdk's sysroot has wasi-libc as bitcode in lib/wasm32-wasip1/llvm-lto/<version> ($LTO)
clang --target=wasm32-wasip1 --sysroot=$SYSROOT -O2 -c -emit-llvm hello.c -o hello.bc
rilica compile hello.bc $LTO/crt1-command.o $LTO/libc.a --executable -o hello.dll

# C++: compiled without exceptions, with libc++ and libc++abi before the C library
clang++ --target=wasm32-wasip1 --sysroot=$SYSROOT -O2 -fno-exceptions -c -emit-llvm shapes.cpp -o shapes.bc
rilica compile shapes.bc $LTO/crt1-command.o $LTO/libc++.a $LTO/libc++abi.a $LTO/libc.a --executable -o shapes.dll
```

`--main TYPE,ASSEMBLY` has a method of one's own run the program, to give it another root directory or other streams
([A program that starts by itself](docs/design.md#a-program-that-starts-by-itself)).

`hello.dll` is the same on every system. A file that one system starts without `dotnet` is made of it by the .NET SDK:

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=hello.dll -o out -p:PublishAot=true
out/hello world
```

That one is compiled ahead and needs no .NET. The SDK's other options make a file for an installed .NET, or one with
the runtime in it ([Files that the system starts](docs/design.md#files-that-the-system-starts)). For other people's Macs
such a file has to be [signed and notarized](https://learn.microsoft.com/dotnet/core/deploying/macos) first.

An application of .NET runs such a program inside of its own process, instead of starting one, by the class that
`--hosted` makes of it:

```sh
rilica compile hello.bc $MUSL/lib/crt1.o $MUSL/lib/libc.a --hosted Tools.Hello -o Tools.Hello.dll
```

```csharp
int exitCode = await Tools.Hello.RunAsync(["world"]);

using var input = File.OpenRead("in.txt");
using var output = new MemoryStream();
await using RunningProgram hello = Tools.Hello.Start(new ProgramOptions
{
    Arguments = ["world"],
    StandardInput = input,
    StandardOutput = output,
    WorkingDirectory = "/srv/data",
});
exitCode = await hello.Completion;
```

The application refers to that assembly and to `Rilica.LinuxSyscalls.dll`, which has the types for it and needs
`Rilica.Runtime.dll` beside it. It may run a program as often as it likes, and several times at once: each run has
data of its own, and all that it leaves behind is given back at its end. `StopAsync` stops one, and so does a
`CancellationToken`. With `Network = new ProgramNetwork()` a server listens inside of the application alone, at any port
and with none open in the system, and `hello.ConnectAsync(80)` is a `Stream` to it ([A network inside of an
application](docs/design.md#a-network-inside-of-an-application)). Nothing protects the application from the program,
whose wrong pointer can end it ([A program inside of an
application](docs/design.md#a-program-inside-of-an-application)). This is new, and may change.

A .NET program can also be the host itself, and give the program a memory of its own, or files that are only those of
one directory:

```sh
rilica compile hello.bc $MUSL/lib/crt1.o $MUSL/lib/libc.a --export _start_c \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
    --reference Rilica.LinuxSyscalls.dll -o Hello.dll
```

```csharp
using var memory = LinearMemory.Allocate(Hello.Module.MemoryMinimum);
memory.Maximum = memory.Capacity;               // malloc asks for more as it needs it
Hello.Module.Initialize(memory);

using var linux = new LinuxSyscallHost(memory, Hello.Module.MemoryMinimum) { Arguments = { "hello", "world" }, RootDirectory = "." };
int exitCode = linux.Run(Hello.Exports._start_c);
```

A program has the network where `linux.HasNetwork` is set, and no files without a `RootDirectory`. The two do not depend
on each other: a root does not keep the program from the network, nor from the names of machines that the system finds.
A socket under a path is one of its files: with all files (`/`) it can talk to the system's services that have one, such
as a container's engine, without the network too. One made with `--executable` has both, as any program of the process's.

`--import` names the type that has the functions the program imports. With `--reference`, the path of that type's
assembly, a function that it does not have is an error of the compilation; without it, an exception when the program
runs. For WASI the start is `_start`, the type `Rilica.Wasi.WasiSnapshotPreview1` for the module
`wasi_snapshot_preview1`, and the host a `WasiHost`, whose `Preopen` gives the program a directory.

A call of something that cannot work with musl here (`fork`, and `pthread_create` with `--address-model isolated`) is a
warning; `--unsupported-calls error` makes such calls errors, and `ignore` says nothing of them.

Files of assembly (`.S`), which clang makes ELF objects of, are linked like the rest, and the functions of them that the
program calls are translated. That works for functions that compute, with integers and floating point, by themselves and in
vectors (FFmpeg's, dav1d's, x264's, GMP's and OpenBLAS's, Arm's `strcmp`), and for ciphers (OpenSSL's, with the processor's
instructions for AES); for any other the compiler says what it lacks
([docs/design.md](docs/design.md#machine-code-for-aarch64-rilicaaarch64)). `--machine-code-missing trap` compiles such a
program all the same, and it ends if it comes to such code; `--machine-code skip` leaves the objects out, for a program that
does without them. Assembly in C (`asm`, `asm goto`) is translated in the same way, with the same limits: that of mbedTLS's
large numbers and of PHP's arithmetic is within them.

A C library that is called from C# has no `main`: it is linked with the other start. With the process's addresses for
pointers and `--start`, which names what starts it, its functions are called and nothing else is done for it:

```sh
rilica compile library.bc $MUSL/lib/crt1-reactor.o $MUSL/lib/libc.a --export compress --address-model host \
    --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
    --reference Rilica.LinuxSyscalls.dll --static-link -o Library.dll
```

```csharp
static unsafe long Compress(ReadOnlySpan<byte> input, Span<byte> output)
{
    fixed (byte* from = input, to = output)
    {
        return Library.Exports.compress(to, output.Length, from, input.Length);
    }
}
```

The project refers to `Library.dll` and to nothing else, and may be published with Native AOT: `--static-link` puts what
the library uses of `Rilica.Runtime` (whose file is beside that of `--reference`) and of `Rilica.LinuxSyscalls` into its
assembly, where nobody sees it. Without the option the project refers to the three assemblies, and several libraries
share one runtime and one host ([docs/design.md](docs/design.md#one-assembly-with-all-that-it-uses)).

The library is a part of the process: it has the process's environment, standard streams, current directory, files and
network.
On Windows it takes a path as Windows writes it (`C:\data\file.txt`), and tells one as `/C:/data/file.txt`. A
`LinuxSyscallHost` of the caller's in `LinuxSyscallHost.Default`, set before the first call, gives it another output
or less to see; with `--static-link` the type is seen where `--public-type Rilica.LinuxSyscalls.LinuxSyscallHost` says
so. What such a library prints is written when it calls `fflush`: nothing ends it, as `exit` ends a program. The locks
it takes on files are the operating system's, so a database may be shared with other processes (but on macOS with a
processor of Intel's, where nobody else sees them). [samples/ZlibFromCSharp](samples/ZlibFromCSharp) calls zlib this
way, behind a small class that takes spans.

clang uses what every AArch64 processor has, and the instructions for a CRC are not of that: zlib's `crc32` looks up
tables unless clang is given `-march=armv8-a+crc`. With it the same assembly uses the instructions on Arm64, and on x64,
which has none, what takes a sixth to nine tenths of the tables' time for all but a few bytes. The option does as much
for any library that has code for `__ARM_FEATURE_CRC32`. One that asks the system at run time (`getauxval`) is told that there
are some, and of those for AES where the processor has its own; `--machine-cpu` says otherwise
([docs/design.md](docs/design.md#the-processor-that-a-program-finds)).

Without the two options a library has a memory of its own, as the last program above, and its host starts it
(`--export _initialize`, `LinuxSyscallHost.Initialize`, `LinuxSyscallHost.Enter`) and copies what goes in and out.

When the assembly will only run under Native AOT, pass two options to `rilica compile`: `--whole-functions`, to avoid
splitting large functions for the JIT, and `--widest-vector 128`, since the SDK takes x64 to have no wider vectors
unless it is told of more ([Vectors](docs/design.md#vectors)). The [program benchmark](docs/programs-benchmark.md) does
this for `aot` by default. For assemblies that will also run under the JIT, keep the usual compiler defaults.
If the program is only for x64 processors with AVX2 and FMA, `-p:IlcInstructionSet=x86-64-v3` of the SDK is worth giving to
`dotnet publish`, most of all for sound and other work with floating point ([what it gives](docs/programs-benchmark.md#sound)).
One that encrypts wants `-p:IlcInstructionSet=x86-64-v3%2caes`: otherwise the SDK's code asks before each round of AES whether
the processor has it (AES-128-GCM of BoringSSL takes 1.9 µs for 1,350 bytes by default, 0.7 with the first and 0.4 with both).
For Apple's processors it is `apple-m1%2caes`, for the same reason (0.18 µs in place of 0.42 on an M4; `apple-m1` alone changes nothing).
On Arm64, whose vectors have 128 bits, `--widest-vector 128` is for the JIT as well.
For Apple's processors `-mtune=apple-m1` is worth giving to clang: its loops of vectors are longer then, and the code runs
everywhere as before ([what it gives](docs/programs-benchmark.md#images-on-arm64)).

For a kernel, and for an assembly that Rulidot's host starts (`rilica compile --host rulidot`), see
[docs/kernel.md](docs/kernel.md).

## What is in it

| Project | |
|---|---|
| `Rilica.IR` | The model of LLVM IR that the linker and the compiler work on |
| `Rilica.Llvm` | Reads bitcode into that model (libLLVM, through LLVMSharp), and has LLVM make machine code of assembly in C |
| `Rilica.Wasm` | Reads objects of WebAssembly (a kernel port's few files of assembly, a library's member that is no bitcode) into the same model |
| `Rilica.AArch64` | Reads ELF objects for AArch64, which a library's files of assembly are built as, and translates those that compute, with integers and floating point, in vectors too, and those of ciphers to IR; assembly in C goes the same way |
| `Rilica.Linker` | Symbols, linker scripts, the layout of data, the image of the initial memory |
| `Rilica.Compiler` | IR to CIL, written with System.Reflection.Metadata |
| `Rilica.Runtime` | The memory, the function table and the helpers that generated code calls |
| `Rilica.Wasi` | The host of WASI (preview 1) for a program with wasi-libc: arguments, clocks, the standard streams, files |
| `Rilica.LinuxSyscalls` | The host of Linux system calls for a program built for AArch64 with musl: memory, files, sockets, clocks, the standard streams |
| `Rilica.Cli` | The `rilica` command: `compile`, `inspect`, `ld` (the linker as Kbuild calls it), `nm`, `map`, `section`, `modules` (libraries of C# for a kernel on Rulidot's host) |

[docs/design.md](docs/design.md) says how each works and why.

## Building

```sh
dotnet build
dotnet test
```

It needs the .NET 10 SDK or later. Run the tests with .NET 11.0.1 or 10.0.16, or later: with 11.0.0 and 10.0.0 to
10.0.15 a test may fail now and then with "was called on another thread", by
[a fault of the runtime](docs/design.md#addresses-of-the-host). The tests compile C with the host's clang (`clang` on
PATH, or `RILICA_CLANG`), which must have the WebAssembly and AArch64 targets. On Linux, the libLLVM of NuGet needs
`libz3.so.4` (`apt-get install libz3-4`).
On macOS that libLLVM does not load and Apple's clang has no WebAssembly target: `brew install llvm@22` has both, and
`RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang` names its clang.
The tests of whole C programs need wasi-sdk's sysroot, which `eng/wasi/fetch-sysroot.sh` fetches, and musl's, which
`eng/musl/build.sh` builds, those of C++ also `eng/libcxx/build.sh`, and are skipped without them.

The tool can be compiled ahead of time:

```sh
dotnet publish src/Rilica.Cli -c Release -r linux-x64 -p:PublishAot=true
```

## License

Rilica is under the [MIT License](LICENSE). What it has of others is listed with its notices in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

An assembly that Rilica makes of a program is a translation of that program, and is under the program's license:
a kernel's assembly is under the kernel's, GPL-2.0. The C that goes into a kernel built for Rulidot's host
([eng/kernel/rulidot/modules.c](eng/kernel/rulidot/modules.c), [hooks.c](eng/kernel/rulidot/hooks.c)) is under the
MIT License like the rest, which the kernel's license lets it be linked under. An assembly that is linked statically
(`--static-link`, `--executable`) contains parts of Rilica, whose copyright and permission notice goes with it.

An assembly also contains what the program uses of the libraries that it is linked with, under their licenses, which whoever
passes the assembly on has to follow: musl is under the MIT License ([its notice](eng/musl/COPYRIGHT)), and LLVM's libc++ and
libc++abi, in a program of C++, are under the [Apache License 2.0 with LLVM Exceptions](https://llvm.org/LICENSE.txt).
