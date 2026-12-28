# The compiler: assemblies, packaging, and diagnostics (`Rilica.Compiler`)

*Part of the [Rilica design documentation](../design.md).*

## The assembly

| Type | |
|---|---|
| `State` | The memory, its address and its mask, the function table, and the register globals: in static fields, or in an object (below). With addresses of the host, `Memory` is the place of the program's data, there is neither a memory object nor a mask, and the thread pointer of a C library is a field that each thread has for itself |
| `F0`, `F1`, ... | The program's functions as static methods named after their symbols, 2,048 to a class |
| `Imports` | For each import that no type of the host is bound to: a pointer the host sets, and a method that calls it |
| `Exports` | The exported functions under their exported names, and the exported addresses as constants. With addresses of the host: pointers as `void*`, an exported address is a method that returns it, and the first call initializes the program. The start of a [program that starts by itself](#a-program-that-starts-by-itself) is not public |
| `Program` | In a program that starts by itself: `Main` |
| `Callbacks` | `Create`, which makes a method of .NET a pointer to a function for the program, once for each type that the program calls through a pointer, and `Free` ([Callbacks](compiler-memory-and-calls.md#callbacks)). It is there with addresses of the host, unless the program starts by itself, and otherwise with `--callback-slots` |
| `FunctionPointers` | For each exported function that the program could call through a pointer, a method of its name that returns the pointer ([Pointers to exported functions](compiler-memory-and-calls.md#pointers-to-exported-functions)). It is there where `Callbacks` can be |
| `Module` | `Initialize(LinearMemory)`: sets the state, fills the table, copies the image; `MemoryMinimum`, `TableSize`. With addresses of the host: `Initialize()`, `Base`, `ImageSize`, `TableSize` |

## The state

`CompilerOptions.StateMode` (`rilica compile --state`) says where the state is. The tool takes the static fields
unless it is told otherwise, and the object for a program that was linked for a shared memory.

- **Static** (the default): in static fields of `State`. The assembly is one instance of the program each time
  it is loaded. A kernel for one CPU is compiled so.
- **Instance**: in an object that every function of the program takes as its last argument, as Rulidot's compiler
  has it for its SMP kernel. `Module.Initialize` returns the first instance and `Module.Attach` makes a further one
  on a memory that is initialized already: each has register globals and a function table of its own (with addresses of
  the host the table is a part of the data and shared as that is), and all share the memory. The CPUs of a kernel for
  several are such instances. A function of the host does not take the state: an import is called through a method of the
  program's own that leaves it out.

The assembly is written with System.Reflection.Metadata, not Reflection.Emit: a reference is a name and a
signature, so the tool needs no runtime that can load what its output references, and can itself be compiled
ahead of time. Every method has its token before any code is generated. The same program compiles to the same
file.

## One assembly with all that it uses

An assembly refers to `Rilica.Runtime`, and to the assembly of its host where it has a C library: whoever uses a library
of C has three files, and sees the types of all. `rilica compile --static-link` (`CompilerOptions.StaticLink`) puts what
the program uses of them into its own assembly. What is left is one file that refers to .NET alone and shows what the
program exports, as a native library linked statically with its C library is one. The assemblies are those of
`--reference`, and `Rilica.Runtime.dll` is taken from beside them. Without the option the assembly is what it was.

```sh
rilica compile ... --reference Rilica.LinuxSyscalls.dll --static-link -o ZLib.dll
```

| zlib, five functions exported | Files | Bytes | Public types |
|---|---|---|---|
| Without | `ZLib.dll`, `Rilica.Runtime.dll`, `Rilica.LinuxSyscalls.dll` | 132,096 + 74,752 + 103,424 | the three assemblies' |
| `--static-link` | `ZLib.dll` | 239,616 | `Exports`, `Callbacks`, `FunctionPointers` |

- **How.** The assembly is written as it always is, into memory, and `AssemblyMerger` copies it and what it refers to
  into another, with System.Reflection.Metadata: no assembly is loaded, and the tool can still be compiled ahead of time.
  The program's own types, fields and methods come first and keep their rows, so its PDB holds as it is. The same
  program gives the same file.
- **Only what is used is there.** From the program's code the merger follows every token, signature and attribute. A type
  that something names has its instance fields, its virtual methods, its type initializer and its constructor without
  arguments, which the runtime calls and no code names; its other members are there where something names them. An
  enumeration, a delegate and the type of an attribute are whole. zlib's assembly has 77 types and 597 methods of
  the two.
- **What is seen.** What comes from other assemblies is internal, and what of the program's is for the inside is so too:

  | Public | |
  |---|---|
  | `Exports`, `Callbacks`, `FunctionPointers` | always |
  | `Module` | where the caller initializes the program: with a memory of its own, or with its state in an object, unless it starts by itself |
  | `State` | where it is an object |
  | `Imports` | where there are imports that no type is bound to |

  A type that a public one names in its base type, its members' signatures or its constraints is public as well: with a
  memory of its own a program shows `LinearMemory`, which its `Initialize` takes. A function is made public by `--export`,
  as without the option.
- **The settings of the host.** A library that starts itself (`--start`) makes its host as it does otherwise. A caller that
  is to give it another one needs the type: `--public-type Rilica.LinuxSyscalls.LinuxSyscallHost`
  (`CompilerOptions.PublicTypes`) leaves a type public with all of its public members, and `LinuxSyscallHost.Default` of
  that assembly is set before the first call. So it is with an exception that a caller wants to catch by its type
  (`Rilica.LinuxSyscalls.LinuxExitException`, `Rilica.Runtime.TrapException`): without that it is an internal type, which
  `catch (Exception)` catches.
- **Several such libraries** in one program have nothing to do with each other: each has its runtime and its host, as
  native libraries that are linked statically have their C libraries. A descriptor of one is none of the other's, and each
  has its `LinuxSyscallHost.Default`. A block of `aligned_alloc` is given back to the library that it is of (any other
  block is the process's). On Windows, where the host itself keeps who has which locks on a file, the locks of
  two libraries are to each other as those of two processes. Where two of them have the same type public, a C# project
  names them by aliases (`extern alias`). Many small libraries that are used together are better without the option: they
  share one runtime and one host then.
- **A `longjmp`** of one library passes the functions of another as any exception does, and is taken by the function of
  its own that called `setjmp` ([Going back to a place](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp)): the exception is of
  each library's own type, and where several share a runtime the place is told by an address that one call alone has. A
  method of the caller's between the two that catches whatever is thrown lets a jump pass by its type, which
  `--public-type Rilica.Runtime.LongJumpException` shows.
- **A correction in the runtime or in the host** reaches such a library when it is compiled again. The assembly says which
  versions it has in it, by an `AssemblyMetadata` attribute for each (`Rilica.Runtime` and its informational version).
- **The versions have to be of one another.** A member that the program or the host names and the runtime does not have is
  an error of the compilation, which without the option is a `MissingMethodException` when the program runs.
- **What is refused**: an assembly with machine code (ReadyToRun, C++/CLI), with resources or with a module initializer,
  a reference assembly, and one with an attribute that says something of all its code (`DisableRuntimeMarshalling`,
  `DefaultDllImportSearchPaths`), which would be said of the program's code too, or be lost. Neither the runtime nor the
  hosts have any of these. An assembly for Rulidot's host is not linked so: it is merged with parts of Rulidot's.
- **What is not found** is what is looked for by its name when the program runs: a type that only reflection asks for is
  there if `--public-type` names it. So it is with a type that only the value of an attribute names
  (`[Handler(typeof(X))]`): the attribute is there and `X` is not, which matters to whoever reads the attribute by
  reflection. Nothing in the runtime and the hosts does either; a host of one's own may.
- **The lines** in a PDB are the program's. The methods of the runtime and the host are in a stack trace by their names.

**Why not ILRepack**, which merges Rulidot's kernels? It works: the same three files make an assembly of 296,448 bytes
that runs. But it takes whole assemblies, it is a tool besides `rilica` to install and to run, and which types stay public
would be a file of patterns for it to read. The compiler knows what the program uses and what its caller needs. The
IL Linker (`ILLink`) leaves out what is not used, but is made for the publishing of an application and merges nothing.

## A program that starts by itself

A program with `main` needs somebody to give it a memory, a host and its arguments, and to end the process with its exit
code. `rilica compile --executable` makes an assembly that does: `dotnet program.dll` runs it, and nothing is written for
the program in C#.

```sh
rilica compile program.bc $MUSL/lib/crt1.o $MUSL/lib/libc.a --executable -o program.dll
dotnet program.dll ARGUMENTS
```

- **What is written.** `program.dll`, which is linked statically with what it uses of the runtime and of its host
  ([above](#one-assembly-with-all-that-it-uses)) and is no DLL by its header, and `program.runtimeconfig.json`, without
  which `dotnet` runs no assembly. That file names .NET 10 or any later one, and turns off the collector's thread and the data of
  the languages, which a program of C has no use for and would wait for when it starts.
- **`Main`** (`CompilerOptions.Main`, `ModuleCompiler.Main.cs`) is a few instructions: it hands its arguments and pointers to
  the program's functions to `ProgramStart.Run` of the host's assembly, and returns what that returns.

  | Pointers | Host | `Run` |
  |---|---|---|
  | Addresses of the host | `Rilica.LinuxSyscalls` | `(string[] arguments, delegate*<void*, void> start)` |
  | A memory of its own | `Rilica.LinuxSyscalls` | `(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<long, void> start)` |
  | A memory of its own | `Rilica.Wasi` | `(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<void> start)` |

  So everything that a process is to a program is C# that can be read, tested and replaced, and none of it is generated.
  The functions are given as pointers since nothing then looks for a type by its name, which is what a program that is
  trimmed or compiled ahead of time loses.
- **What the options would say** follows from what the modules are for, which is known when they are read and before they
  are linked (`ExecutableRequest`): the start that is exported (`_start_c` of musl's `crt1.o`, `_start` of wasi-libc's
  `crt1-command.o`), the type that the imports of the C library are bound to, the host, and the assemblies of both. These
  are files beside the tool; those beside an assembly of `--reference` go before them. An `--import` for the same module
  is taken as it is given.
- **The program is the process** that it runs in. It has its arguments, its environment variables, its standard streams
  and its exit code. A program of Linux has its files by its own paths, its current directory and its network, as [a library that starts
  itself](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls) does. To one of WASI the current directory is `/`: wasi-libc
  keeps no directory of the process's and cannot tell a relative path from one that begins at the root, so of the two only
  one can be right, and programs are mostly given relative ones. Its name (`argv[0]`) is that of the assembly, or what
  the process was started as where that is not `dotnet`: a program that is several commands (busybox) finds by that name
  which one is meant.
- **It is a command as a native program is**, of which .NET hides some:
  - It ends when nobody reads any more what it writes (`yes | head -1`), with 141, as a shell says that `SIGPIPE`
    ended a process. .NET has the process ignore that signal and its own stream takes the error for a success, so the
    hosts write the descriptor themselves (`StandardOutputStream`). A program that ignores the signal, blocks it or has
    a handler for it gets the error (`EPIPE`), as natively. WASI has no signals, and a program for it ends the same.
  - A standard stream that is closed when it starts (`>&-`) is closed to it (`EBADF`), and its next `open` gets the
    number. The runtime has often opened a file of its own there before any of this runs (a pipe, `/dev/urandom`), which
    the program must neither read nor write. `HostProcess.ClosedStreams` tells it by `FD_CLOEXEC`: no descriptor that a process
    is started with has that flag. A number that is still free is given to `/dev/null`, because what the runtime says of a
    crash would go to whatever file .NET opens there next. (With its input closed no .NET program starts by `dotnet` of
    .NET 11.0.0 on macOS: "Failed to create CoreCLR".)
  - Its arguments have the bytes that they were given. .NET makes text of them, and one character of whatever is not
    UTF-8, as a file's name need not be; the system still has the bytes (`/proc/self/cmdline` on Linux, `_NSGetArgv` on
    macOS), and the host takes them from there where there is that character (`HostProcess.ArgumentsOf`), and the
    program's name always. On Windows an argument is what .NET says. The names of files are text to the host's calls
    all the same, so a file with such a name is not found by it.
  - Its escape sequences (colors, bold text) are taken by a console of Windows, which is put back as it was at the end
    ([The host of Linux system calls](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)).
  - To a program of Linux the user, the groups and the number of the process are the system's, as is whose a file is
    ([The host of Linux system calls](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)), and a terminal has its
    size.
- **The pointers of a program for Linux are addresses of the process** ([Addresses of the host](compiler-memory-and-calls.md#addresses-of-the-host))
  unless `--address-model isolated` is given. It is faster, and what the isolation protects, the code that calls the
  program, is not there: the process is the program's alone, as a native program's is. One for WASI has a memory of its own.
- **The stack** is as deep as the 8 MiB that Linux gives a process, which C programs are written for. In a memory of
  its own the linker gives the program as much (`--stack-size`), for 1 MiB otherwise. Its methods run on a thread of
  its own, since the first one has what the system says, which on Windows is less, and that thread has 256 MiB: a
  frame of .NET's is larger than a C compiler's, and with a memory of its own the program's variables are not even in
  it. PostgreSQL's executor, which calls itself through seven functions, takes 12 times as much of it as natively, and
  15 times what it takes of the 8 MiB in a memory of its own. What is not used of it takes no memory. A program that
  asks how much it has (`getrlimit` with `RLIMIT_STACK`) is told so with addresses of the host, since it measures by
  them, and 8 MiB in a memory of its own, whatever `--stack-size` says.
- **Another host.** `--main TYPE,ASSEMBLY` names the type whose `Run` is called instead. It has the parameters above and
  can leave the work to `ProgramStart`, which takes what is to be changed as one more argument:

  ```csharp
  namespace Own;

  public static unsafe class Host
  {
      public static int Run(string[] arguments, delegate*<void*, void> start) =>
          Rilica.LinuxSyscalls.ProgramStart.Run(arguments, start, static host => host.RootDirectory = "/srv/data");
  }
  ```

  ```sh
  rilica compile program.bc $MUSL/lib/crt1.o $MUSL/lib/libc.a --main Own.Host,Own --reference Own.dll -o program.dll
  ```

  That assembly becomes a part of the program's too.
- **What is refused**: a program without the start of its C library, one that is started as a library (`--start`), one whose
  state is an object, and one for Rulidot's host, which starts it itself.

### Files that the system starts

`program.dll` is the same on every system and processor, and `dotnet` starts it. What the system starts by itself is made
for one of them, by the .NET SDK. `eng/executable/Executable.csproj` hands it the assembly:

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=program.dll -o out -p:PublishAot=true
out/program ARGUMENTS
```

The options are those of [any application that is published](https://learn.microsoft.com/dotnet/core/deploying/). busybox
with 34 commands, whose `program.dll` is 534 KB and takes 50 ms for `echo` by `dotnet`, comes to this on Linux x64 with .NET 11:

| Options | What is in `out` | Needs .NET | `echo` |
|---|---|---|---|
| none | `program` (78 KB), `program.dll`, `program.runtimeconfig.json` | yes | 50 ms |
| `-p:PublishSingleFile=true --self-contained false` | 0.6 MB | yes | 50 ms |
| the same and `-p:PublishReadyToRun=true` | 1.7 MB | yes | 38 ms |
| `-p:PublishSingleFile=true` | 74 MB | no | 51 ms |
| the same and `-p:PublishTrimmed=true -p:PublishReadyToRun=true` | 21 MB | no | 37 ms |
| `-p:PublishAot=true` | 3.0 MB | no | 6 ms |

`-r RID` (`win-x64`, `osx-arm64`) names another system or processor. Only Native AOT needs [the linker and the libraries of
that system](https://learn.microsoft.com/dotnet/core/deploying/native-aot/cross-compile), and so to run on it.

- **One project for every program.** It is an application of C# without C#: in place of its compiler (`CoreCompile`) the assembly
  is copied to where the compiler would have written it, and its PDB with it. So everything after that step is the SDK's, and
  what a later SDK can make besides, it makes of these programs too. The properties are those that `rilica` writes into
  `program.runtimeconfig.json`, since the SDK writes that file anew.
- **The name** is the assembly's, and what the SDK writes on its way is in a directory of that name in `artifacts/executable`.
  Another assembly of the same name takes the place of the last one, even an older one: the SDK compares times, so the
  project compares the content. Two assemblies of one name that are published at the same time need a directory each
  (`--artifacts-path`). The path is a property of MSBuild, for which `;`, `,`, `$`, `%`, and quotation marks and
  parentheses mean something: a program with such a character in its name is published under another.
- **A path that is relative** is one from the current directory, though a project's are from its own.
- **The name that the program is started by** (`argv[0]`) is the same as a native program's on Linux and macOS, in every form: it is
  read from the system. On Windows it is what .NET tells. Compiled ahead, that is the same as well. Of the other forms it is so
  [from .NET 11 on](https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/11/environment-getcommandlineargs-apphost-invocation-name);
  before it, a launcher's program has the name of its assembly and one in a single file the whole path of that file,
  whichever link was started. So a program that finds by its name which command is meant (busybox) needs Native AOT there.
- **On Windows** Native AOT needs the C++ tools of Visual Studio. Where the command that links ends with code 123 (MSB3073), a script
  of Visual Studio's did not find `vswhere.exe`, which it calls by its name alone: `%ProgramFiles(x86)%\Microsoft Visual
  Studio\Installer` has to be in `PATH`.
- **On macOS** the SDK signs the file for the machine that it is made on (ad hoc). One that others download has to be [signed
  with a Developer ID and notarized](https://learn.microsoft.com/dotnet/core/deploying/macos), or Gatekeeper does not let it start.
- **The program finds its host without reflection** (`Main`, above), so nothing of it is lost when it is trimmed, and
  neither the trimmer nor the compiler of Native AOT warns.

**Why does `rilica` not write such a file itself?** For the first row it could: a launcher is a file of the SDK's with the
name of the assembly written into it. But on macOS it then has to be signed anew, on Windows it has a kind
(console or window) and resources, there is one for each system, and all of it would be a second way to what the
SDK does. For the other rows the SDK is needed anyway.

## A program that an application runs

An application of .NET starts a command such as `ffmpeg` as a process, talks to it by pipes and reads its exit code.
`rilica compile --hosted NAMESPACE.CLASS` makes a class of such a program, whose methods run it inside of the
application's own process, as often as it likes and several times at once:

```sh
rilica compile program.bc $MUSL/lib/crt1.o $MUSL/lib/libc.a --hosted Media.Tool -o Media.Tool.dll
```

```csharp
int exitCode = await Media.Tool.RunAsync(["-i", "in.wav", "out.flac"], cancellationToken);
```

- **What is written** is one assembly that shows one class and nothing else:

  ```csharp
  public static class Tool
  {
      public static HostedProgram Program { get; }
      public static Task<int> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
      public static Task<int> RunAsync(ProgramOptions options, CancellationToken cancellationToken = default);
      public static RunningProgram Start(ProgramOptions options);
  }
  ```

  The methods are those of `HostedProgram`, by which an application passes a program on that it does not name. All
  that they do is C# in `Rilica.LinuxSyscalls` ([A program inside of an
  application](linux-syscalls.md#a-program-inside-of-an-application)), and none of it is generated, as with [a program that starts by
  itself](#a-program-that-starts-by-itself).
- **Each run has a state of its own** (`StateMode.Instance`), with its data and its function table. The class of the
  state is derived from the host's `ProgramInstance`, so the object that the program passes to all of its functions is
  what the host knows a run by: the functions that the C library imports are those of `HostedImports`, which take it
  as one more parameter at the end. So a system call or a `malloc` looks for no host by its thread. That a program's
  data is in an object and not in static fields costs no time that could be measured (zlib, LZ4, SQLite, Lua).
- **Each thread of a run has an object too**, a copy of the first one's (`ProgramInstance.CreateThread`): the data and
  the function table that the copies refer to are the same, and the thread pointer and the address of [the thread-local
  variables](compiler-memory-and-calls.md#addresses-of-the-host) are fields that each thread sets anew as it begins (`RunThread`, which is
  generated). They need no look at a `[ThreadStatic]` field, as those of other programs do.
- **The assembly refers to `Rilica.LinuxSyscalls`**, and so does the application: its types are what several programs
  and their application have in common, such as the options that a method of the application's makes for either of two
  programs. What the program uses of `Rilica.Runtime` is in the assembly itself ([One assembly with all that it
  uses](#one-assembly-with-all-that-it-uses)), since nobody outside has to do with it, and what is written for a
  program by the compiler and what it calls there have to be of one version. What the assembly asks of
  `Rilica.LinuxSyscalls` is little (`HostedProgram`, `ProgramInstance`, `HostedImports`), and stays as it is, so that
  a program that was compiled before runs with a newer host.
- **The program's pointers are addresses of the process**: a buffer is read and written where it is, and a memory of
  its own would protect the application from little, since a recursion without an end or an access past that memory
  ends the process in either case.
- **It can be compiled ahead** (Native AOT) with the application, and trimmed: nothing looks for a type by its name.
- **What is refused**: what `--executable` refuses, that option itself, `--static-link`, callbacks, a program with a
  memory of its own, and one of WebAssembly.

## An assembly for Rulidot's host

`CompilerOptions.Host` (`rilica compile --host rulidot`) says which host starts the assembly. The functions are
compiled the same for either host; what is around them is what the host asks for. Rulidot's host starts an assembly
of the shape that its own compiler of WebAssembly writes and asks it for nothing but that shape, so an assembly of
the shape, with a description of the program in it, is a kernel that host starts as it is
([the study](../kernel-direct-cil.md), The conventions of the generated code). Nothing of Rulidot is changed for it.

| | |
|---|---|
| `Wasm.State` | The state's fields under the host's names (`Mem`, `MemMask`, `Table`, ...), the globals by their numbers (`G0` is the stack pointer), a delegate for each import (`I0`, ...), the methods that call the imports, and literal fields that say what was compiled |
| `Wasm.F0`, `Wasm.F1`, ... | The functions, as for any host |
| `Wasm.Binding` | The host's `WasmBinding` for this code: the host sets and reads the state, binds the imports, fills the table and takes the exports through it, all by numbers |
| `Wasm.Stub` | What an import that the host does not serve is bound to: a trap, or a value |
| The resource `Wasm.Module` | The description that gives the numbers their meaning |

- **The description is a WebAssembly module without code**, which is what the host reads of a program it has the
  compiled code of: the memory the program asks for, the imports and the exports by their numbers, the table's
  functions, the globals and what they begin as, the initial memory, and custom sections (a kernel's initramfs,
  command line and data disk: `--custom-section`). `ModuleDescription` writes it from the linked program, as the
  module of a 64-bit memory and table that a linker for `wasm64` writes. Every function is in it with its name, in
  the order of the methods: the host's tools find a function's method by its number. A function type is there
  once, so that its number is its position, which is how the host numbers the types for the table's entries and
  what a call through a pointer compares. A 128-bit integer in a signature is described as the format's vector
  type: as wide, and no other type's.
- **An import** is called through a delegate of the framework's `Func` or `Action` for its signature, which are the
  types of the delegates the host gives. Or a type answers the import's module (`--provider`): its `Open()` gives
  an object for an instance of the program, and the code calls that object's methods with nothing in between, as
  Rulidot's kernels call their CPU for guest code and their drivers. A provider's assembly is read, not loaded,
  and it names what it provides in its metadata (`Rulidot.ImportProvider`). The object may be of a class of
  another assembly, which is read for its methods the same way (one of the provider assemblies given, or the file
  beside the provider's). A module is answered once: a later `--provider` takes an earlier one's place for it.
- **Libraries of C# for a kernel** (`KernelModules`, `rilica modules`) are linked by such providers. Rulidot
  links a library's methods into a kernel as hooks of its initialization and as files of procfs, and a library's
  class as its input driver; the libraries are read with System.Reflection.Metadata, the hooks numbered as
  Rulidot's own linker numbers them, and two small assemblies are written with the compiler's own writer: one
  whose `Open()` gives Rulidot's object for the hooks with a delegate for each, one whose `Open()` gives Rulidot's
  object for the input with the library's driver. What the kernel's side needs is C that is linked with the
  kernel, and gets the hooks as a list ([kernel.md](../kernel.md), Libraries of C#).
- **The assembly is merged afterwards**, by ILRepack as Rulidot's own are, with the providers' assemblies and with
  `Rilica.Runtime`: the host looks a provider's type up in the kernel's assembly, and its load context finds no
  assembly for the kernel but its own runtime.
- **What is the host's.** The function table is Rulidot's (its entries are laid out as Rilica's). A trap is the
  host's exception (`WasmOps.Unreachable`, `IndirectCallTrap64`), which its other code knows. A wait on a word of
  the memory and the wake-up are the host's (`WasmOps.AtomicWait32`, `AtomicNotify`): the host itself wakes a CPU
  that waits so. Every other helper stays `Rilica.Runtime.Ops`.
- **A memory that several instances run on** has its initial content put there once. The linker gives such a
  program (`--shared-memory`) a word after its data, `__wasm_init_memory_flag`; the description's data segments
  are passive, and its start function `__wasm_init_memory`, which the compiler writes, copies them under that
  word: 0 before, 1 while an instance copies, 2 once the memory is initialized. It is how wasm-ld writes the start
  of a shared memory, and the host is used to it: it reads the word before it makes an instance for another CPU.
- **The identity.** The host takes an assembly for the program and the compiler it says it is of: `__compilation`
  is a hash of the hash of the compiler's source, the description's length and the SHA-256 of each mebibyte of
  it. The description carries a hash of the code (the custom section `rilica.code`) and of the providers
  (`rulidot.modules`: their assemblies, and the assembly of the class a provider opens where that is another),
  so other code is another compilation. The compiler's source is Rulidot.Runtime's, whose
  hash is read from the runtime the assembly is made for (`--rulidot-runtime`): an assembly is for one build of
  that source, and is compiled again when it changes, as Rulidot's own are saved again.
- The assembly is for a guarded memory only (`__guardedMemory`), and has every function whole
  (`__splitFunctions` is false: no method is past the JIT's limits, and crossgen2 takes them as they are).

## What is not compiled

A program that has something the compiler does not compile gets no assembly, and the compiler says everything it
found, not the first thing: what a new kind of program lacks is known from one run.

```text
rilica: error: 3 functions have what is not supported (3 kinds):
  a value of type <16 x i64> is not supported
      in twice (vector.c), narrow (vector.c:3)
  the intrinsic 'llvm.thread.pointer.p0' is not supported
      in where (tls.c:6)
```

- Every function is looked at (`ModuleCompiler.CompileBodies`), and every instruction of it: an instruction that
  fails is noted with its function and its source line (`CompileProblem`), and the next one is compiled. The same
  thing in one function is noted once.
- An instruction, a type of value or inline assembly that is not supported would stop the analysis of its function
  before any code: `FunctionCompiler.CheckValues` finds those first, with the code that compiles them (`CilTypes.Of`,
  `InlineAssembly.TryParse`), so that nothing says twice what is supported.
- A function whose signature has such a type is declared as a function of nothing, so that the functions that call
  it are still compiled and report what they have themselves.
- `CompileException.Problems` has the list; its message groups it by what is not supported, the most frequent first.

## Calls that cannot work

A program can call what is there and does not work where it is going to run: `fork` in a process of .NET's is
compiled, linked and answered `ENOSYS`. The one who builds the program is to know that before it is run, so a header can
say it: clang's attributes `warning("...")` and `error("...")` on a declaration, which the IR has as the function's
attributes `dontcall-warn` and `dontcall-error`. clang leaves telling it to the code generator, which sees the calls
that are left after the optimizations, and which does not run for `-emit-llvm`; so the compiler tells it, before it
compiles the functions (`ModuleCompiler.CheckCalls`):

```text
warn: rilica[0] start (program.c:8) calls fork: it cannot work, since the process is that of .NET and cannot be copied; posix_spawn, system and popen start another program
rilica: error: 1 function has what is not supported (1 kind):
  a call of __bad_size: a buffer of this size cannot hold a record
      in parse (parser.c:120)
```

- A warning is logged once for each function and what it calls, with the line of the first such call where the program
  has lines (`-g`); an error is one more thing that is not compiled (above), and no assembly is written.
  `rilica compile --unsupported-calls error` (`CompilerOptions.UnsupportedCalls`) makes the warnings errors, and `ignore`
  says nothing of either: a call is a call then, and does at run time what it does.
- The mark is that of the declaration in the module of the call, or of what an alias of that module names, and not
  that of the definition it is linked to: a library's own calls of `fork` were compiled without the header that marks
  it, and are not told. A program that has a function of a marked name itself, and includes the header, is warned as
  well, as it would be by clang.
- An address that is taken is no call: what a program calls through a pointer or a table is not told.
- A mark that begins with `[one thread]` is of what cannot work in a program that one thread runs. It is told only where
  that is so: `pthread_create` works in a program whose pointers are addresses of the host, unless a register global or
  its state in an object keeps it to one thread (`ModuleCompiler.RunsOnSeveralThreads`). [A program that an application
  runs](#a-program-that-an-application-runs) has threads although its state is an object.
- A [call that must be a tail call](compiler-memory-and-calls.md#calls-that-must-be-tail-calls) and passes the address of a variable of the caller is
  told in the same way, without a mark, once for each function.
- Where LLVM links the modules into one (`--lto`), one module's declaration takes the place of the others'. The marks of
  all are put on it (`ModuleLoader.KeepMarks`), so there the calls of a module without the mark are told as well. Of a
  function that is defined in one of those modules (a C library given with `--whole-archive`) the marks are lost.

**An import that nobody has.** An import module is bound to a type by names alone (`--import`), and the runtime looks a
method up when the JIT first compiles a function that calls it: one that is not there is a `MissingMethodException` in
the middle of a run. With the type's assembly at hand (`rilica compile --reference FILE`, as often as there are
assemblies; `CompilerOptions.References`), the compiler reads it with System.Reflection.Metadata, without loading it, and
fails with every import that the type has no public static method of the name for, and who refers to it:

```text
rilica: error: Rilica.LinuxSyscalls.SyscallImports (Rilica.LinuxSyscalls) has no public static method for these imports of the module 'env':
  deflate (referenced by archive.bc)
```

Only names are compared, not signatures. It serves any host's type, and what no header marks: a function that was
forgotten in the link is an import too, and so is one that a library refers to by itself and does not have.

musl's sysroot has marks (below). A kernel uses the same attributes for its checks at compile time
(`BUILD_BUG_ON`), whose calls are gone after the optimizations where the check holds.
