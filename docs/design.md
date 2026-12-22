# Design

Rilica takes a program as LLVM IR and makes a .NET assembly of it. This says how, and why it is the way it is.
[kernel-direct-cil.md](kernel-direct-cil.md) is the study the design follows; [kernel.md](kernel.md) is how a kernel
is built with it.

```text
C files
  │ clang --target=wasm64 -emit-llvm          (a front end and no more)
  ▼
*.o (LLVM bitcode), archives, and a few objects of assembly
  │ rilica ld      symbols, the linker script's layout, the function table, the data image
  │ rilica compile every function to a method; the assembly
  ▼
Program.dll  →  Rilica.Runtime (the memory, the table, the helpers)
```

## A model of the IR of its own (`Rilica.IR`, `Rilica.Llvm`)

Everything after the reader works on a managed model of the IR: modules, variables with their initializers,
functions, blocks, instructions, constants, and types that carry their layout (size, alignment, the offsets of a
structure's elements).

- **libLLVM only parses.** `Rilica.Llvm` reads bitcode (or IR as text) through LLVM's C API and converts a module
  whole; nothing of LLVM is kept afterwards. Each read has an LLVM context of its own, so modules are read on
  several threads: the kernel's 1,150 files in about 4 seconds on 4 cores.
- **The linker and the compiler are plain C#.** They are tested without native code, and the native dependency is
  one project. A reader of bitcode written in C# could take its place without anything else changing.
- **Layout comes with the type.** The reader asks LLVM's data layout for every size and offset once, so nothing
  later has to know the data layout string.
- **Which libLLVM.** The version of the library must be at least that of the clang that wrote the bitcode. It is
  pinned to 22.1.8, the clang that builds Rulidot's kernel (`Directory.Packages.props`); the package of 23 needs a
  libxml2 that current LTS distributions lack.

## Objects of assembly (`Rilica.Wasm`)

A kernel port has a few files of assembly, which clang's assembler makes WebAssembly objects of. They are read
into modules of the IR like everything else, so the kernel's sources and build need no change for them:

- A data segment (an `.incbin`, a table) becomes a variable in the segment's section; a symbol inside it is the
  variable or an alias of a place in it; a relocation becomes a constant that names its symbol.
- A routine of straight-line code (`_start`, `wasm_arch_switch`, `ret_from_fork`: set the stack pointer and
  `current`, call on) becomes a function. An access to a global of the WebAssembly module becomes a call of
  `rilica.global.get.NAME` or `rilica.global.set.NAME`.
- Control flow, or an instruction outside the small set, is an error that names the function. This is no compiler
  of WebAssembly.

It is a bridge. The study's direction is C with built-ins in place of the assembly, and the same register globals
serve that: C code can call `rilica.global.get.NAME` by an `asm` label today.

## The linker (`Rilica.Linker`)

It does what a linker of objects does up to the point where that one would write code: nothing is relocated,
because the compiler runs afterwards and has every address as a constant.

- **Symbols.** Strong, weak and local definitions, declarations, aliases, the members of an archive that are
  needed. They are resolved here and not by LLVM's linking of modules, which refuses modules whose flags differ
  (the kernel is built with `-fshort-wchar`, the CPU's imports are not) and loses which module a variable came from.
- **Sections.** Bitcode does not say which section a variable is in unless the source names one. The others are
  named as LLVM's back end names them in an object: `.rodata.NAME`, `.data.NAME`, `.bss.NAME`.
- **The linker script.** The subset of GNU ld's language that lays out data: assignments, `PROVIDE`, output
  sections with input descriptions (`KEEP`, `SORT`, patterns with character classes), `ALIGN`, `ADDR`, `SIZEOF`,
  `/DISCARD/`, `ASSERT`, `BYTE` to `QUAD`. Without a script a default layout is used: constants, data, zeroed
  data, a stack.
- **Layout as wasm-ld's.** The kernel is linked today by unkernel's patched wasm-ld, and the layout follows it
  where the two could differ: the variables of one module that name a section are one chunk; a description takes
  its chunks pattern by pattern in the order of the link; what one description matches is aligned as its most
  aligned chunk; a symbol the program defines itself keeps its definition. A section that the script does not
  place is placed after everything else with a warning, as wasm-ld does (`LinkOptions.PlaceOrphans`).
- **Text has no address.** Functions are in no section: the symbols that bound text bound empty ranges, as with
  wasm-ld.
- **The function table.** A function whose address is taken gets a number, from 1, in the order the program names
  them (module by module, data before code). The same program gets the same numbers: a snapshot of the memory
  holds them.
- **The image.** Initializers are evaluated to bytes. Zeros are not stored, whatever section they are in: memory
  is zero where no segment lies.
- **Imports and exports.** A function that nothing defines is an import, of the module and name of its
  `"wasm-import-module"` and `"wasm-import-name"` attributes (`env` and the symbol without them). A variable that
  nothing defines is an error. Exports are what the command line names and the functions with a
  `"wasm-export-name"` attribute.

## The compiler (`Rilica.Compiler`)

### The assembly

| Type | |
|---|---|
| `State` | The memory's address, mask and size, the function table, and the register globals: in static fields, or in an object (below) |
| `F0`, `F1`, ... | The program's functions as static methods named after their symbols, 2,048 to a class |
| `Imports` | For each import that no type of the host is bound to: a pointer the host sets, and a method that calls it |
| `Exports` | The exported functions under their exported names, and the exported addresses as constants |
| `Module` | `Initialize(LinearMemory)`: sets the state, fills the table, copies the image; `MemoryMinimum`, `TableSize` |

### The state

`CompilerOptions.StateMode` (`rilica compile --state`) says where the state is.

- **Static** (the default): in static fields of `State`. The assembly is one instance of the program each time
  it is loaded. A kernel for one CPU is compiled so.
- **Instance**: in an object that every function of the program takes as its last argument, as Rulidot's compiler
  has it for its SMP kernel. `Module.Initialize` returns the first instance and `Module.Attach` makes a further one
  on a memory that is initialized already: each has register globals and a function table of its own, and all
  share the memory. The CPUs of a kernel for several are such instances. A function of the host does not take the
  state: an import is called through a method of the program's own that leaves it out.

The assembly is written with System.Reflection.Metadata, not Reflection.Emit: a reference is a name and a
signature, so the tool needs no runtime that can load what its output references, and can itself be compiled
ahead of time. Every method has its token before any code is generated. The same program compiles to the same
file.

### Values

| IR | CIL |
|---|---|
| An integer of up to 32 bits | `int32`; the bits above its width are not defined until an operation looks at them |
| An integer of 33 to 64 bits, a pointer | `int64` |
| An integer of 65 to 128 bits | `System.UInt128`, through helpers |
| `float`, `double` | `float32`, `float64` |
| The pair of an overflow intrinsic or a `cmpxchg` | Two locals |

A narrow integer is extended where an operation needs it and not before (`Extension`): a comparison, a division, a
right shift, a widening conversion, an argument or result that the IR marks `zeroext` or `signext`. What is known
without looking (a load, a comparison, an extension) is not extended again.

### Memory

A pointer is an offset into the program's memory. An access is
`Memory + (pointer & MemoryMask) + displacement`, checked by nothing: the memory reserves the address space that
this can reach (`LinearMemory`), so an access outside it faults instead of reaching the host. An address the layout
gave is not masked. `unaligned.` and `volatile.` are emitted where the IR says so. A function reads the memory's
address and mask into locals once.

### The stack

Variables whose address is taken (`alloca`) are in a frame on the program's own stack, which is in the memory: the
stack pointer (the register global `__stack_pointer`) less the frame's size. The frame also holds what calls pass
in memory, in one area for all the calls of a function:

- **Variadic calls.** The caller stores the variadic arguments one after the other, each aligned as its type, and
  passes the address of the first as one more argument; `va_start` stores that address. This is what LLVM's
  WebAssembly back end does, which the callee's `va_arg` code (lowered by clang already) is made for.
- **Structures by value.** The caller passes the address of a copy.

A function that calls nothing does not move the stack pointer. A frame aligned beyond 16 bytes, or a variable of a
size known only at run time, keeps the stack pointer of entry to restore it.

### Calls

- A call of a function the program defines is a `call`. Where the call's type is not the callee's own (C allows
  it), an argument too many is dropped, one too few is zero, and an integer of another width is converted.
- A call of an import is a call of a static method of the host's type bound to the import's module
  (`CompilerOptions.ImportBindings`), or of the pointer the host stored for it.
- A call through a pointer looks the number up in the function table, checks that the entry is a function of the
  type called, and is a `calli`. A null pointer, a number outside the table and a function of another type are
  traps (`TrapException`).

### Register globals

A variable of the program's state that is no part of its memory: the stack pointer, `current`, a CPU's interrupt
flags. They are static fields of `State`. The program names them in three ways, all found before code is
generated: module-level assembly (`.globaltype current, i64`), inline assembly (`global.get current`,
`global.set current`: what `arch/wasm` has), and calls of `rilica.global.get.NAME` and `rilica.global.set.NAME`.
Other inline assembly is the empty templates of C (a barrier, hiding a value from the optimizer); anything else is
an error.

### Atomic operations

`CompilerOptions.Atomics` says whether several threads run the program at once. When they do not (a kernel for one
CPU, whose tasks take turns), an atomic operation is the plain one and a fence is nothing, as LLVM's back end makes
them for a WebAssembly module without atomics. When they do, they are `Interlocked` operations through the
runtime's helpers, and a fence is a full barrier.

### Where values are held

A method should have few locals: the JIT tracks a limited number and optimizes the rest poorly.

- **On the stack.** A value used once, by an instruction of its own block, is computed where it is used, unless
  something between the two could change it: a load does not move across a write, a call not across a read or a
  write, a barrier lets nothing across.
- **Shared locals.** Values whose lifetimes do not overlap share a local. A lifetime is one stretch of the
  function's code, found by liveness over the blocks; locals are given out in one pass.
- **Phis.** A phi is a local, assigned on each edge into its block. The copies of an edge happen at once: where
  one reads what another writes, all are read first.

The UP kernel has at most 165 locals in a method (8.6 on average), and no method reaches a limit at which the JIT
stops optimizing, so no function is split. `KeepValuesOnStack` and `ShareLocals` turn the two off, for looking
into the compiler.

## The runtime (`Rilica.Runtime`)

- `LinearMemory`: the memory; guarded where the platform can reserve address space for it.
- `FunctionTable`: 16-byte entries, a method's address and the number of its type.
- `Ops`: the helpers generated code calls, small and inlined. Their names and signatures are the interface between
  the compiler and compiled assemblies: a method is added, never changed.
- `TrapException`, `AtomicWaiters`.

## What is not there yet

- **The shape Rulidot's host loads.** See [kernel.md](kernel.md).
- **Debug information.** Lines are read from the IR (`Instruction.Line`); no PDB is written.
- **Branch weights.** `!prof` metadata is not read; blocks are emitted in the IR's order.
- **LLVM's passes over the whole program.** Modules are compiled as clang's `-O2` left each of them.
- **Parallel compilation.** Reading is parallel; code generation is one thread (4 seconds for the kernel).
- **Floating point of more than 64 bits, vectors, exceptions**: the kernel has none, and they are errors.
