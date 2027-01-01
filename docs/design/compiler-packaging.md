<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# The compiler: assemblies, packaging, and diagnostics (`Rilica.Compiler`)

*Part of the [Rilica design documentation](../design.md).*

## The assembly

| Type | |
|---|---|
| `State` | Program memory, base address and mask, function table, and register globals — stored in static fields or an instance object ([The state](#the-state)). In host-addressed mode, `Memory` holds the program's data address, there is no memory object or mask, and the C library's thread pointer is a per-thread field |
| `F0`, `F1`, ... | Compiled functions as static methods named after their symbols, 2,048 per class |
| `Imports` | For each import not bound to a host type: a function pointer set by the host and a method that calls it |
| `Exports` | Exported functions under their exported names and exported addresses as constants. In host-addressed mode, pointers use `void*`, each exported address is a method returning it, and the first call initializes the program. The entry point of a [standalone executable](#a-program-that-starts-by-itself) is not public. With a type description, the functions and variables have [the types of C](typed-exports.md), and the same namespace contains the structures, enumerations, and types of functions of C, the class `Constants`, and `VariableArgument` if a function has [variable arguments](typed-exports.md#variable-arguments) |
| `Program` | `Main` in a standalone executable |
| `Callbacks` | `Create` (wraps a .NET method as a function pointer for the program, one overload per signature the program calls indirectly) and `Free` ([Callbacks](compiler-memory-and-calls.md#callbacks)). Generated in host-addressed mode (except in standalone executables and hosted programs), and in linear-memory mode when `--callback-slots` is specified |
| `FunctionPointers` | For each exported function the program can call indirectly, a method of the same name returning its pointer ([Pointers to exported functions](compiler-memory-and-calls.md#pointers-to-exported-functions)). Not generated in hosted programs, nor in linear-memory mode without `--callback-slots` |
| `Module` | `Initialize(LinearMemory)` (sets state, populates the function table, copies the data image), `MemoryMinimum`, and `TableSize`. In host-addressed mode: `Initialize()`, `Base`, `ImageSize`, and `TableSize` |

## The state

`CompilerOptions.StateMode` (`rilica compile --state`) controls where program state lives. The CLI defaults to static
fields. Programs linked with shared memory and programs that
[an application can run](#one-assembly-for-both-uses) have instance state.

- **Static** (default): static fields on `State`. Each assembly load represents a single program instance, as used for a
  uniprocessor kernel.
- **Instance**: an instance object passed as the last argument to every compiled function, matching Rulidot's compiler
  for its SMP kernel. `Module.Initialize` returns the first instance and `Module.Attach` creates additional instances on
  already-initialized memory: all instances share the memory, while each has its own register globals and function table
  (in host-addressed mode, the table is part of the data image and shared with it). Multi-CPU kernels use one instance
  per CPU. Host functions do not take the state object; imports are invoked through generated wrapper methods that omit
  it.

Assemblies are emitted with `System.Reflection.Metadata` rather than `Reflection.Emit`: references are just names and
signatures, so the compiler needs no runtime capable of loading referenced assemblies and can itself be AOT-compiled.
Every method receives its metadata token before code generation begins. Compilation is deterministic: the same program
always produces an identical file.

## One assembly with all that it uses

Normally, a compiled assembly references `Rilica.Runtime` and — when using a C library — its host assembly, so consumers
ship three files and see public types from all three. `rilica compile --static-link` (`CompilerOptions.StaticLink`)
embeds the parts of those assemblies that the program uses into the output assembly. The result is a single file that
references only .NET and exposes only the program's exports, much like a native library statically linked with its C
library. Candidate assemblies come from `--reference`, with `Rilica.Runtime.dll` resolved alongside them. Without
`--static-link`, the assembly is emitted unchanged.

```sh
rilica compile ... --reference Rilica.LinuxSyscalls.dll --static-link -o ZLib.dll
```

| zlib, five functions exported | Files | Bytes | Public types |
|---|---|---|---|
| Without | `ZLib.dll`, `Rilica.Runtime.dll`, `Rilica.LinuxSyscalls.dll` | 132,096 + 74,752 + 103,424 | all three assemblies' |
| `--static-link` | `ZLib.dll` | 239,616 | `Exports`, `Callbacks`, `FunctionPointers` |

- **How it works.** The assembly is emitted into memory as usual, and `AssemblyMerger` copies it along with its
  referenced dependencies into a new assembly using `System.Reflection.Metadata`. No assembly is loaded, so the compiler
  remains AOT-compatible. The program's own types, fields, and methods come first and keep their metadata row numbers,
  so its PDB remains valid unchanged. Output is deterministic.
- **Dead-code elimination.** Starting from the program's code, the merger traces every metadata token, signature, and
  attribute. Any referenced type keeps its instance fields, virtual methods, type initializer, and parameterless
  constructor (which the runtime invokes without explicit code references); all other members are included only when
  referenced. Enums, delegates, and attribute types are copied whole. For zlib, the merged assembly pulls in 77 types
  and 597 methods from the two dependencies.
- **Visibility.** Types merged from external assemblies become `internal`, as do the program's internal helper types:

  | Public | |
  |---|---|
  | `Exports`, `Callbacks`, `FunctionPointers` | always |
  | `Module` | when the caller initializes the program: linear-memory or instance-state programs, except standalone executables |
  | `State` | when using instance state |
  | `Imports` | when there are unbound imports |

  Any type referenced by a public type's base type, member signatures, or generic constraints also stays public: for
  example, a linear-memory program exposes `LinearMemory` because `Initialize` takes it. Functions are made public via
  `--export`, as without `--static-link`.
- **Host configuration.** A self-initializing library (`--start`) creates its host as usual. When a caller needs to
  supply a custom host, `--public-type Rilica.LinuxSyscalls.LinuxSyscallHost` (`CompilerOptions.PublicTypes`) keeps that
  type and all its public members public, allowing the caller to set `LinuxSyscallHost.Default` on that assembly before
  the first call. The same applies to exception types the caller wants to catch by type
  (`Rilica.LinuxSyscalls.LinuxExitException`, `Rilica.Runtime.TrapException`); otherwise they become internal and are
  only catchable via `catch (Exception)`.
- **Multiple statically linked libraries** in one application are completely isolated: each carries its own runtime and
  host, like native libraries statically linked with their C libraries. File descriptors are not shared between them,
  and each has its own `LinuxSyscallHost.Default`. A block from `aligned_alloc` must be freed by the library that
  allocated it (all other allocations belong to the process). On Windows, where the host tracks file locks itself, locks
  held by two libraries behave like locks from separate processes. If two libraries expose the same public type, C#
  callers disambiguate them with `extern alias`. Many small libraries used together are better compiled without
  `--static-link` so they share one runtime and host.
- **`longjmp`** in one library unwinds through another library's functions like any exception and is caught by the
  matching `setjmp` in its own library
  ([Going back to a place](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp)): each library has its
  own exception type, and when libraries share a runtime, the target is identified by a per-call address. Caller code
  between the two that catches exceptions can let jumps pass through by checking for `LongJumpException`, exposed via
  `--public-type Rilica.Runtime.LongJumpException`.
- **Runtime or host updates** require recompiling the statically linked library. The assembly records the embedded
  versions via an `AssemblyMetadata` attribute for each (`Rilica.Runtime` and its informational version).
- **Version mismatches fail at compile time.** A member referenced by the program or host that is missing from the
  runtime causes a compile error rather than a runtime `MissingMethodException` as without `--static-link`.
- **Rejected assemblies**: assemblies containing native code (ReadyToRun, C++/CLI), resources, or a module initializer;
  reference assemblies; and assemblies with assembly-wide code attributes (`DisableRuntimeMarshalling`,
  `DefaultDllImportSearchPaths`), which would either apply to the program's code as well or be lost. Neither the runtime
  nor the built-in hosts have any of these. Assemblies for Rulidot's host do not use `--static-link`; they are merged
  with parts of Rulidot instead.
- **Reflection limitations.** Types looked up only by name at run time are omitted unless listed with `--public-type`.
  Likewise, a type referenced only inside an attribute argument (`[Handler(typeof(X))]`) is omitted even though the
  attribute itself is preserved, which affects callers reading the attribute via reflection. Neither the runtime nor the
  built-in hosts rely on either pattern, though a custom host might.
- **PDB line info** covers only the program's own code. Runtime and host methods still appear by name in stack traces.

**Why not ILRepack** (which merges Rulidot's kernels)? It works — the same three files merge into a working
296,448-byte assembly — but it merges whole assemblies, requires installing and running a separate tool alongside
`rilica`, and needs an external pattern file to control which types stay public. The compiler already knows what the
program uses and what callers need. The IL Linker (`ILLink`) trims unused code, but targets application publishing and
does not merge assemblies.

## A program that starts by itself

A program with `main` needs a harness to provide memory, a host, and command-line arguments, and to exit with its return
code. `rilica compile --executable` produces a standalone executable assembly that handles this: `dotnet program.dll`
runs it with no C# wrapper required.

```sh
rilica compile program.bc $MUSL/lib/crt1.o $MUSL/lib/libc.a --executable -o program.dll
dotnet program.dll ARGUMENTS
```

- **Output files.** `program.dll`, marked as an executable rather than a DLL in its PE header, and
  `program.runtimeconfig.json`, which `dotnet` requires to run an assembly. The runtime config targets .NET 10 or later
  and disables the background GC thread and globalization data, which C programs do not use and would otherwise wait on
  at startup.
- **Two forms of the assembly.** A program for Arm64 Linux has a class by which an application runs it, and carries its
  host as compressed copies ([One assembly for both uses](#one-assembly-for-both-uses)). Other programs (WASI, linear
  memory, and [some options](../usage.md#executables-in-an-application)) have no such class, and are statically linked
  with the parts of the runtime and host they use
  ([One assembly with all that it uses](#one-assembly-with-all-that-it-uses)).
- **`Main`** (`CompilerOptions.Main`, `ModuleCompiler.Main.cs`) is only a few instructions: it passes command-line
  arguments and function pointers for the program to `ProgramStart.Run` in the host assembly, and returns its exit code.

  | Address model | Host | `Run` |
  |---|---|---|
  | Host addresses, with the class | `Rilica.LinuxSyscalls` | `(string[] arguments, delegate*<ProgramInstance> create)` |
  | Host addresses | `Rilica.LinuxSyscalls` | `(string[] arguments, delegate*<void*, void> start)` |
  | Linear memory | `Rilica.LinuxSyscalls` | `(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<long, void> start)` |
  | Linear memory | `Rilica.Wasi` | `(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<void> start)` |

  All process setup lives in readable, testable, replaceable C# rather than generated IL. Passing functions as pointers
  avoids reflection-based type lookup by name, which trimming and Native AOT remove.
- **Inferred options.** The compiler infers startup options from the input modules as they are read, before linking
  (`ExecutableRequest`): the exported entry point (`_start_c` from musl's `crt1.o`, `_start` from wasi-libc's
  `crt1-command.o`), the host type bound to the C library's imports, the host, and both assemblies. Those assemblies are
  located beside the compiler tool, with assemblies alongside any `--reference` taking precedence. An explicit
  `--import` for the same module is used as given.
- **Process integration.** The program owns the process it runs in, with its arguments, environment variables, standard
  streams, and exit code. A Linux program uses the host's file paths, current directory, and network, like
  [a self-initializing library](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls). For a WASI
  program, the current directory is `/`: wasi-libc tracks no working directory and cannot distinguish relative paths
  from root-based ones, so only one can match and programs mostly receive relative paths. `argv[0]` is the assembly
  name, or the process invocation name when it is not `dotnet` — allowing multi-call binaries (such as busybox) to
  identify which command was invoked.
- **Native command behavior**, covering details .NET normally hides:
  - Exits with code 141 when stdout/stderr loses its reader (`yes | head -1`), matching shell reporting for `SIGPIPE`.
    Because .NET ignores `SIGPIPE` and its stream treats the error as success, the hosts write directly to the file
    descriptor (`StandardOutputStream`). Programs that ignore, block, or install a handler for `SIGPIPE` receive `EPIPE`
    as on native systems. WASI has no signals, and WASI programs exit the same way.
  - Standard streams closed at startup (`>&-`) appear closed (`EBADF`), and the next `open` reuses that descriptor
    number. The runtime often opens internal files (a pipe, `/dev/urandom`) on those descriptor numbers before user code
    runs, which the program must not read or write. `HostProcess.ClosedStreams` detects these via `FD_CLOEXEC`, since no
    inherited process descriptor has that flag. Any still-free descriptor is bound to `/dev/null` so runtime crash output
    does not go to whatever file .NET opens next there. (On macOS with .NET 11.0.0, closing stdin prevents `dotnet` from
    starting any .NET program: `"Failed to create CoreCLR"`.)
  - Command-line arguments preserve their raw bytes. .NET decodes them as text and replaces invalid UTF-8 bytes (which
    Unix filenames allow) with a replacement character; the OS retains the raw bytes (`/proc/self/cmdline` on Linux,
    `_NSGetArgv` on macOS), so `HostProcess.ArgumentsOf` reads arguments from there whenever that character appears, and
    always reads `argv[0]` from there. On Windows, arguments come from .NET. Host filesystem calls still treat filenames
    as text, so files with non-UTF-8 names cannot be found through them.
  - A Windows console [behaves like a Linux terminal](linux-syscalls.md#the-windows-console), including ANSI escape
    sequences (colors, bold text). Its modes are restored on exit
    ([Windows paths and console](linux-syscalls.md#windows-paths-and-console)).
  - On Linux and Arm64 macOS, the user, groups, PID, file ownership
    ([Process information](linux-syscalls.md#process-information)), and the
    [terminal's settings and size](linux-syscalls.md#terminals) come from the OS.
- **Address model.** Linux executables default to host addressing
  ([Addresses of the host](compiler-memory-and-calls.md#addresses-of-the-host)) unless `--address-model isolated` is
  specified. It is faster, and there is no caller code to isolate because the program owns the process like a native
  binary. WASI executables use linear memory.
- **Stack size.** The stack supports the 8 MiB depth Linux provides by default, which C programs expect. In
  linear-memory mode, the linker allocates 8 MiB (`--stack-size`, vs. 1 MiB otherwise). Compiled methods run on a
  dedicated thread — because the initial thread uses the OS default stack size, which is smaller on Windows — with a
  256 MiB managed stack: .NET stack frames are larger than a C compiler's, and in linear-memory mode C locals are not
  even stored on it. PostgreSQL's executor (recursing through seven functions) uses 12 times as much managed stack as
  native, and 15 times what it uses of the 8 MiB linear-memory stack. Unused stack pages consume no memory.
  `getrlimit(RLIMIT_STACK)` reports 256 MiB in host-addressed mode (since the program measures stack usage via host
  addresses), and 8 MiB in linear-memory mode regardless of `--stack-size`.
- **Custom host.** `--main TYPE,ASSEMBLY` specifies an alternate type whose `Run` method is called instead
  ([example](../usage.md#custom-entry-point---main)). It takes the same parameters as above and can delegate to
  `ProgramStart.Run`, which accepts a configuration callback as an extra argument. That host assembly is also merged
  into the output assembly.
- **Rejected configurations**: programs without their C library's entry point, self-initializing libraries (`--start`),
  programs with instance state other than [hosted ones](#one-assembly-for-both-uses), and programs for Rulidot's host
  (which launches them itself).

### Files that the system starts

`program.dll` is identical across OSes and architectures and runs via `dotnet`. Native OS executables for a specific
platform are produced by the .NET SDK via `eng/executable/Executable.csproj`:

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=program.dll -o out -p:PublishAot=true
out/program ARGUMENTS
```

All options of [any published .NET application](https://learn.microsoft.com/dotnet/core/deploying/) apply. For busybox
with 36 commands (a 682 KB `program.dll` taking 71 ms for `echo` under `dotnet`), results on Linux x64 with .NET 11:

| Options | What is in `out` | Needs .NET | `echo` |
|---|---|---|---|
| none | `program` (78 KB), `program.dll`, `program.runtimeconfig.json` | yes | 71 ms |
| `-p:PublishSingleFile=true --self-contained false` | 0.8 MB | yes | 72 ms |
| the same and `-p:PublishReadyToRun=true` | 3.4 MB | yes | 42 ms |
| `-p:PublishSingleFile=true` | 74 MB | no | 73 ms |
| the same and `-p:PublishTrimmed=true -p:PublishReadyToRun=true` | 23 MB | no | 35 ms |
| `-p:PublishAot=true` | 4.0 MB | no | 6 ms |

`-r RID` (`win-x64`, `osx-arm64`) targets another OS or architecture. Only Native AOT requires
[the target system's linker and libraries](https://learn.microsoft.com/dotnet/core/deploying/native-aot/cross-compile),
and therefore must run on that OS.

- **One project for every program.** `Executable.csproj` is a C# application project with no C# sources: instead of
  `CoreCompile`, it copies the assembly and its PDB to the compiler output path. Everything after that step is standard
  SDK machinery, so future SDK publishing features apply automatically. The project sets the same runtime properties
  that `rilica` writes into `program.runtimeconfig.json`, since the SDK regenerates that file.
- **Naming and incremental builds.** The output uses the assembly's name, and intermediate build files go into a
  directory of that name under `artifacts/executable`. Replacing an assembly with another of the same name — even an
  older one — triggers a rebuild because the project compares file contents instead of relying on SDK timestamp checks.
  Publishing two assemblies of the same name concurrently requires separate `--artifacts-path` directories. Because the
  path is an MSBuild property, special characters (`;`, `,`, `$`, `%`, quotes, parentheses) have syntactic meaning;
  programs with such characters in their name must be published under another name.
- **Relative paths** are resolved from the current working directory rather than the project directory.
- **Processors of Native AOT on x64.** The project sets `IlcInstructionSet` to `x86-64-v2` unless it is given. .NET 10's
  compiler otherwise targets every x64 processor (SSE2), and expands `Vector128.Shuffle` only from SSE4.2 on: each use
  becomes a call to a loop over the elements. Vector code shuffles often (FFmpeg has 16,958 such calls), and FFmpeg's
  H.264 decoder takes 0.85x as long with `x86-64-v2`. .NET 11
  [requires that level](https://learn.microsoft.com/dotnet/core/compatibility/jit/11/minimum-hardware-requirements) of
  every x64 processor anyway. The property is set after the SDK's targets, because the target platform is not known
  before them when `-r` is omitted.
- **Invocation name (`argv[0]`).** On Linux and macOS, `argv[0]` matches a native executable in every publishing mode
  because it is read from the OS. On Windows, it comes from .NET: Native AOT reports the invocation name; other modes do
  so [from .NET 11 on](https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/11/environment-getcommandlineargs-apphost-invocation-name).
  Before .NET 11, an apphost launcher reports the assembly name and a single-file bundle reports its full path regardless
  of which link was invoked, so multi-call binaries (such as busybox) require Native AOT there.
- **On Windows**, Native AOT requires Visual Studio's C++ tools. If linking exits with code 123 (MSB3073), a Visual
  Studio script failed to find `vswhere.exe` (which it invokes unqualified); add
  `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` to `PATH`.
- **On macOS**, the SDK ad-hoc signs the binary for the local machine. Binaries distributed to others must be
  [signed with a Developer ID and notarized](https://learn.microsoft.com/dotnet/core/deploying/macos), or Gatekeeper
  blocks them.
- **Trimming and AOT safety.** Because the program binds to its host without reflection (`Main`, above), trimming drops
  nothing required, and neither the trimmer nor Native AOT emits warnings.

**Why doesn't `rilica` emit native launchers itself?** For the first row it could — a launcher is an SDK template binary
with the assembly name patched in — but on macOS it must be re-signed, on Windows it carries a subsystem type (console
or window) and resources, each OS needs its own binary, and implementing it would duplicate what the SDK already does.
All other publishing modes require the SDK anyway. The shell script that `rilica ld.lld` writes beside an assembly is not
such a launcher: it only lets a build run the program that it has linked ([The script](toolchain.md#the-script)).

## A program that an application runs

Normally, a .NET application launches a CLI tool such as `ffmpeg` as a child process, communicates over pipes, and reads
its exit code. `rilica compile --hosted NAMESPACE.CLASS` compiles such a program into a class that runs inside the
application's own process, repeatedly and concurrently.
[In-process hosted programs](../usage.md#in-process-hosted-programs---hosted) in the usage guide has the command, the
API, and examples.

- **Generated API.** Output is a single assembly exposing one static class and nothing else (`Program`, `RunAsync`, and
  `Start`). Its methods mirror `HostedProgram`, allowing an application to pass around a hosted program without naming
  its concrete type. All implementation is C# in `Rilica.LinuxSyscalls`
  ([A program inside of an application](linux-syscalls.md#a-program-inside-of-an-application)); none of it is generated
  IL, just as with [standalone executables](#a-program-that-starts-by-itself).
- **Per-run state.** Each run has its own instance state (`StateMode.Instance`) holding its data image and function
  table. The state class derives from the host's `ProgramInstance`, so the object passed to every compiled function also
  identifies the run to the host: C library imports bind to `HostedImports`, which accept it as a trailing parameter.
  System calls and `malloc` therefore need no per-thread host lookup. Storing program data in an instance object rather
  than static fields costs 0.4% on average under the JIT ([Cost](#one-assembly-for-both-uses)).
- **Per-thread state.** Each thread of a run also gets its own object, copied from the run's state
  (`ProgramInstance.CreateThread`): all copies share the same data image and function table, while the thread pointer
  and the address of [thread-local variables](compiler-memory-and-calls.md#addresses-of-the-host) are fields initialized
  when each thread starts (in generated `RunThread`). This avoids `[ThreadStatic]` lookups used in other modes.
- **Dependencies.** The assembly references `Rilica.LinuxSyscalls`, as does the application, sharing common types (such
  as options objects constructed for multiple programs). Used parts of `Rilica.Runtime` are statically linked into the
  assembly ([One assembly with all that it uses](#one-assembly-with-all-that-it-uses)), since callers do not interact
  with it and generated code must match its runtime version. The assembly depends on only a small, stable surface of
  `Rilica.LinuxSyscalls` (`HostedProgram`, `ProgramInstance`, `HostedImports`), so previously compiled programs run with
  newer hosts.
- **Address model.** Hosted programs use host process addresses: buffers are read and written in place, and isolated
  linear memory would protect the application little, since unbounded recursion or out-of-bounds access ends the process
  either way.
- **AOT and trimming.** Hosted programs can be compiled with Native AOT and trimmed alongside the application, since
  nothing looks up types by name.
- **Rejected configurations**: everything `--executable` rejects, plus `--main`, `--static-link`, callbacks,
  linear-memory mode, and WebAssembly inputs.

### One assembly for both uses

`--executable` produces a hosted program that `dotnet program.dll` also runs as a process (`CompilerOptions.Main` and
`CompilerOptions.Hosted`), if the program is for Arm64 Linux and no option excludes it
([usage](../usage.md#executables-in-an-application)).

- **It is the default** because the class costs little where it is not needed (below), while a program without it must
  be linked again before an application can run it, which is laborious for a program that a Makefile links.
  `rilica ld.lld` always makes this form. `--static-link` of `rilica compile` selects the other one.
- **Name of the class.** Without `--hosted`, `HostedRequest.DefaultClassOf` derives it from the assembly's name, by the
  same rule as the namespace of a library. A program named `Rilica`, or `Rilica.` with anything after it, has no class,
  because the class would hide Rilica's own namespaces.
- **Only an explicit `--hosted` writes the DLLs of the host beside the assembly.** A project that refers to the class
  needs them, but a program that only starts does not. Without this distinction, every directory in which a build links
  a program would contain them, and a program would use the DLLs of an older Rilica that it finds there.
- **State.** The program's state is an object in both uses, so the compiled functions exist only once. `Main` passes the
  function that creates the state to `ProgramStart.Run(string[] arguments, delegate*<ProgramInstance> create)`. From
  there on, the program owns the process like any [standalone executable](#a-program-that-starts-by-itself). Its memory
  is never released, because threads may still be computing when the process exits, and `malloc` is that of standalone
  executables, without the per-run lists that let the host free a hosted program's blocks.
- **The host assembly is embedded, not merged.** The application, and every program it runs, must share the types of
  `Rilica.LinuxSyscalls`. If two programs each contained them as public types, C# could not tell them apart (CS0433). So
  the assembly references the host, and carries it and the `Rilica.Runtime` it needs as Brotli-compressed resources
  (`ModuleCompiler.Carrying.cs`). Assemblies that `--import` binds are carried in the same way, so `--reference` must
  name them.
- **Finding it.** `Main` calls `CarriedAssemblies.Provide` (`Rilica.Runtime`), which handles
  `AssemblyLoadContext.Resolving`, before the runtime compiles the method that calls the host. The event is raised only
  for an assembly that is found nowhere else, so a host beside the program takes precedence. Applications never use the
  embedded copies, because only `Main` calls `Provide`. They need both assemblies, as with `--hosted` alone.
- **Trimming and Native AOT.** Applications published in these ways have the host in them, because they reference it,
  and Native AOT could not load a copy at run time. An embedded `ILLink.Substitutions.xml` therefore removes the
  compressed copies.
- **Publishing the program itself.** For Native AOT, trimming, and ReadyToRun, `Executable.csproj` decompresses the
  embedded assemblies into its intermediate directory and references them there. The program therefore needs no DLLs
  beside it, and is always published with the host that it was compiled with. Without the references, Native AOT and
  trimming would produce a program that fails at startup, and ReadyToRun one that starts slowly, because its embedded
  host is not compiled ahead of time. MSBuild has no function for Brotli, so this is a task in C# in the project
  (`RoslynCodeTaskFactory`). The results start as fast as those of a program compiled with `--static-link`. With Native
  AOT, they also have the same size. With ReadyToRun (a framework-dependent single file), they are 0.8 MB larger,
  because without trimming they contain all of the host and also the compressed copies.
- **Cost** (Linux x64, .NET 11, a program that prints one line):

  | | `--executable --static-link` | `--executable` | `--hosted` |
  |---|---|---|---|
  | Assembly | 551 KB | 374 KB (in an application, also the 807 KB) | 53 KB, and 807 KB for the two host assemblies |
  | Start with `dotnet` | 63 ms | 71 ms (64 ms with the host assemblies beside it) | - |

  Across 35 benchmark cases of seven libraries, the instance state costs 0.4% under the JIT; QuickJS, the most affected,
  is 6% slower. Native AOT shows no difference.

  On Windows 11 (.NET 11), the start takes 104 ms with `--static-link` and 128 ms without it. Most of the difference is
  loading the two assemblies from memory (17.5 ms, but 0.7 ms from files), probably because they are scanned for
  malware. Decompressing them takes 4.8 ms. With the host assemblies beside the program, the difference is about 3 ms.
- **Compression** uses Brotli quality 5, which takes 22 ms. Quality 9 would save 2 KB and take 66 ms, and the maximum of
  11 would save 27 KB and take 1.5 seconds, in every compilation. A compilation takes no longer than with
  `--static-link`.

## An assembly for Rulidot's host

`CompilerOptions.Host` (`rilica compile --host rulidot`) selects the host that loads the assembly. Functions compile
identically for either host; only the surrounding scaffolding adapts to host conventions. Rulidot's host loads
assemblies matching the layout its own WebAssembly compiler produces and requires nothing beyond that layout, so an
assembly of that shape with an embedded program description boots directly as a kernel
([The conventions of the generated code](../kernel-direct-cil.md#the-conventions-of-the-generated-code-todays-at-first)
in the original study). Rulidot itself needs no changes.

| | |
|---|---|
| `Wasm.State` | State fields under Rulidot's names (`Mem`, `MemMask`, `Table`, ...), numbered globals (`G0` is the stack pointer), a delegate per import (`I0`, ...), import-calling methods, and literal fields recording compilation metadata |
| `Wasm.F0`, `Wasm.F1`, ... | Compiled functions, identical to any other host |
| `Wasm.Binding` | Rulidot's `WasmBinding` for this assembly: the host reads/writes state, binds imports, populates the table, and accesses exports through it by numeric index |
| `Wasm.Stub` | Fallback bindings for imports the host does not supply: a trap or a default value |
| Resource `Wasm.Module` | Module description giving those numeric indices their meaning |

- **Module description.** Stored as a code-less WebAssembly module — what Rulidot reads for precompiled code — detailing
  memory requirements, numbered imports and exports, table functions, globals and their initial values, initial memory,
  and custom sections (such as a kernel's initramfs, command line, and data disk via `--custom-section`).
  `ModuleDescription` generates it from the linked program in the 64-bit memory and table format produced by a `wasm64`
  linker. Every function appears by name in method order so host tools can map function indices to methods. Each
  distinct function signature appears once so its index equals its position, matching how Rulidot numbers types for
  table entries and indirect-call checks. A 128-bit integer in a signature is encoded as WebAssembly's vector type
  (matching width and distinct from other types).
- **Imports and providers.** Imports are invoked through standard `Func` or `Action` delegates matching their
  signatures, as supplied by Rulidot. Alternatively, a `--provider` assembly can implement an import module: its
  `Open()` returns an object per program instance, and compiled code calls that object's methods directly without
  delegate indirection (as Rulidot kernels call their guest CPU and drivers). Provider assemblies are read via metadata
  rather than loaded, declaring what they provide via `Rulidot.ImportProvider`. The returned object may belong to a
  class in another assembly, which is inspected the same way (from the given provider assemblies or beside the provider
  assembly). Each module has one provider; a later `--provider` overrides an earlier one.
- **C# kernel libraries** (`KernelModules`, `rilica modules`) are linked via such providers. Rulidot links C# library
  methods into a kernel as initialization hooks and procfs files, and a C# class as its input driver. `rilica` inspects
  those libraries with `System.Reflection.Metadata`, numbers hooks identically to Rulidot's linker, and writes two small
  provider assemblies using its own writer: one whose `Open()` returns Rulidot's hooks object populated with delegates,
  and one whose `Open()` returns Rulidot's input object wrapping the library's driver. On the kernel side, a C file
  linked into the kernel receives the hooks list ([Libraries of C#](../kernel.md#libraries-of-c)).
- **Post-compile merging.** The output assembly is merged afterwards with `ILRepack` (matching Rulidot's own pipeline)
  together with provider assemblies and `Rilica.Runtime`: Rulidot resolves provider types from the kernel assembly, and
  its load context resolves no external assemblies for the kernel other than its own runtime.
- **Host-owned components.** The function table is Rulidot's (matching Rilica's entry layout). Traps throw Rulidot's
  exceptions (`WasmOps.Unreachable`, `IndirectCallTrap64`), which the rest of Rulidot recognizes. Atomic memory wait and
  notify use Rulidot's helpers (`WasmOps.AtomicWait32`, `AtomicNotify`) so the host wakes waiting CPUs directly. All
  other runtime helpers remain on `Rilica.Runtime.Ops`.
- **Shared-memory initialization.** Memory shared across multiple instances is initialized once. For `--shared-memory`,
  the linker appends a flag word `__wasm_init_memory_flag` after the data; the description marks data segments as
  passive, and the compiler-generated start function `__wasm_init_memory` copies them under that flag: 0 before, 1 while
  an instance copies, 2 once initialized. This matches `wasm-ld`'s shared-memory startup convention, which Rulidot
  checks before creating instances for additional CPUs.
- **Compilation identity.** Rulidot verifies that an assembly matches its program and compiler via `__compilation`, a
  hash of the compiler source hash, the description's length, and the SHA-256 of each mebibyte of the description. The
  description embeds hashes of the code (custom section `rilica.code`) and of all providers (`rulidot.modules`: provider
  assemblies plus any separate assembly containing a class opened by a provider), so different code yields a different
  identity. The compiler source hash comes from the target `Rulidot.Runtime` (`--rulidot-runtime`): each assembly targets
  one build of that runtime and must be recompiled when it changes, just as Rulidot re-caches its own kernels.
- The assembly supports guarded memory only (`__guardedMemory`) and keeps every function intact (`__splitFunctions` is
  `false`: no method exceeds JIT limits, and `crossgen2` compiles them as-is).

## What is not compiled

When a program contains unsupported constructs, no assembly is emitted, and the compiler reports every issue found rather
than stopping at the first — so a single run shows everything a new kind of program needs.

```text
rilica: error: 3 functions have what is not supported (3 kinds):
  a value of type <16 x i64> is not supported
      in twice (vector.c), narrow (vector.c:3)
  the intrinsic 'llvm.thread.pointer.p0' is not supported
      in where (tls.c:6)
```

- Every function (`ModuleCompiler.CompileBodies`) and every instruction in it is checked: each failing instruction is
  recorded with its function and source line (`CompileProblem`), and compilation continues to the next. Duplicate
  problems of the same kind within one function are reported once.
- Unsupported instructions, value types, or inline assembly would otherwise abort function analysis before code
  generation: `FunctionCompiler.CheckValues` checks them first using the same compilation routines (`CilTypes.Of`,
  `InlineAssembly.TryParse`), so support rules are never duplicated.
- Functions with unsupported signature types are declared with an empty signature (`void()`), allowing callers to still
  be compiled and report their own issues.
- `CompileException.Problems` holds the list; its message groups entries by unsupported construct, most frequent first.

## Calls that cannot work

A program can call functions that exist and link cleanly yet cannot work in the target environment: `fork` in a .NET
process compiles, links, and returns `ENOSYS`. To report this at build time, headers can annotate declarations with
Clang's `warning("...")` and `error("...")` attributes, which appear in IR as `dontcall-warn` and `dontcall-error`. The
musl sysroot's headers use a section name with the same text, which `ModuleLoader.MarkOfSection` converts
([why](linux-syscalls.md#musl-for-linux-on-aarch64-engmusl)). Clang defers reporting these to its code generator (which
sees only calls surviving optimization) and does not run it under `-emit-llvm`; Rilica therefore reports them before
compiling functions (`ModuleCompiler.CheckCalls`):

```text
warn: rilica[0] start (program.c:8) calls fork: it cannot work, since the process is that of .NET and cannot be copied; posix_spawn, system and popen start another program
rilica: error: 1 function has what is not supported (1 kind):
  a call of __bad_size: a buffer of this size cannot hold a record
      in parse (parser.c:120)
```

- Warnings are logged once per `(function, callee)` pair, showing the line of the first call when debug lines (`-g`) are
  present; errors are treated as unsupported items (above) and prevent emitting an assembly.
  `rilica compile --unsupported-calls error` (`CompilerOptions.UnsupportedCalls`) turns warnings into errors, and
  `ignore` suppresses both so calls execute normally at run time.
- Annotations come from the declaration in the calling module (or the target of an alias in that module), not from the
  linked definition: a library's internal calls to `fork` compiled without the annotated header are not flagged. A
  program that defines a function with a marked name and includes the header is still warned, matching Clang.
- Taking a function's address is not a call: indirect calls through pointers or tables are not flagged.
- Annotations beginning with `[one thread]` apply only to single-threaded programs and are reported only in that mode:
  `pthread_create` works in host-addressed programs unless a register global or instance state restricts the program to
  one thread (`ModuleCompiler.RunsOnSeveralThreads`). [Hosted programs](#a-program-that-an-application-runs) support
  multiple threads despite using instance state.
- A [mandatory tail call](compiler-memory-and-calls.md#calls-that-must-be-tail-calls) that passes the address of a
  caller's local variable is reported the same way, without an annotation, once per function.
- Under LLVM LTO (`--lto`), one module's declaration replaces the others'. `ModuleLoader.KeepMarks` merges annotations
  from all modules onto it, so calls from unannotated modules are flagged too. Annotations on functions defined in one
  of those modules (such as a C library linked with `--whole-archive`) are lost.

**Unresolved host imports.** Import modules bind to host types by name alone (`--import`), and the runtime resolves
methods lazily when the JIT first compiles a calling function — so a missing method throws `MissingMethodException`
mid-run. When host assemblies are supplied (`rilica compile --reference FILE`, repeatable;
`CompilerOptions.References`), the compiler reads them with `System.Reflection.Metadata` without loading them and fails
with every import missing a matching public static method, along with its referencing module:

```text
rilica: error: Rilica.LinuxSyscalls.SyscallImports (Rilica.LinuxSyscalls) has no public static method for these imports of the module 'env':
  deflate (referenced by archive.bc)
```

Only method names are checked, not signatures. This works for any host type and catches issues no header marks — such as
a function omitted from the link, or an internal reference a library itself does not define.

musl's sysroot includes these annotations. Kernels use the same attributes for compile-time checks (`BUILD_BUG_ON`),
whose calls are optimized away when the check holds.
