# IR model, WebAssembly objects, and linker

*Part of the [Rilica design documentation](../design.md).*

## A model of the IR of its own (`Rilica.IR`, `Rilica.Llvm`)

Everything after the reader works on a managed model of the IR: modules, variables with their initializers,
functions, blocks, instructions, constants, and types that carry their layout (size, alignment, the offsets of a
structure's elements).

- **libLLVM only parses,** unless it is asked for more (Link-time optimization, below). `Rilica.Llvm` reads bitcode
  (or IR as text) through LLVM's C API and converts a module whole; nothing of LLVM is kept afterwards. Each read
  has an LLVM context of its own, so modules are read on several threads: the kernel's 1,150 files in about 4
  seconds on 4 cores.
- **The linker and the compiler are plain C#.** They are tested without native code, and the native dependency is
  one project. A reader of bitcode written in C# could take its place without anything else changing.
- **Layout comes with the type.** The reader asks LLVM's data layout for every size and offset once, so nothing
  later has to know the data layout string.
- **A block ends with a branch,** and nothing but a branch, a `switch` or a return ends one. LLVM's `invoke`, a call
  that an exception may come out of, is both: it gives a value and goes to one of two blocks. It is read as the call
  between two marks and an ordinary branch (`Unwinding`), all in the block of the `invoke`:

  ```llvm
  call void @llvm.rilica.unwind.begin()
  %result = call i32 @callee(i32 %x)
  %landed = call i1 @llvm.rilica.unwind.landed()
  br i1 %landed, label %pad, label %normal
  ```

  No analysis of the ways through a function needs to know of exceptions so: the block with the landing pad is reached
  by a branch as any other, and a value it uses is live to the end of the block of the call. `landed` computes nothing.
  A pass knows neither mark, and takes both for calls that read and write memory, so it moves no load or store over
  them. What a pass puts at the end of such a block, though, is behind the call, and is not run where an exception came
  out of it, which the compiler sees to. `landingpad` (`LandingPadInst`) and `resume` are instructions of the model until the
  linker has made of them what is compiled ([Exceptions](compiler-memory-and-calls.md#exceptions-of-the-programs-language)).
- **Which libLLVM.** The version of the library must be at least that of the clang that wrote the bitcode. It is
  pinned to 22.1.8, the clang that builds Rulidot's kernel (`Directory.Packages.props`); the package of 23 needs a
  libxml2 that current LTS distributions lack. On macOS the package's library does not load: it names Homebrew's z3 by
  a version that Homebrew has no more. `LlvmLibrary` then takes the one of Homebrew's `llvm@22`, which is the same
  release, and says what to install where that is not there either.

### Link-time optimization

A C compiler inlines and simplifies what it sees, which is a file at a time. `rilica compile --lto` has LLVM see the
program: before anything is read into the model, LLVM links the modules into one (`ModuleLoader.LoadLinked`, what
`llvm-link` does) and runs the passes of `-O2` over it (`default<O2>`, what `opt` does), and that one module is
read. A function is then inlined into its callers in other files, and what follows from that is done: a kernel
runs 2.6% fewer instructions over twelve of its paths, each of them fewer ([kernel.md](../kernel.md), Counted).

- **Which modules.** Those that are certainly of the program: the objects, and the members of archives given
  whole. A member of another archive is of the program only if something refers to what it defines, which is the
  linker's to find, so those are read one by one as before, and so is an object of assembly, which is no IR. The
  one module is where the first of them was in the order of the link, under the name `lto.o`.
- **The linker is the same.** The one module goes through it like any other, with the rest. LLVM's linking
  decides among the modules it is given as a linker does (a strong definition over a weak one, one of several that
  may be merged, an error for two strong ones), and it gives functions and variables of the same name that are
  local to their files names of their own.
- **What a link of files has and this has not.** Modules whose flags differ are not linked by LLVM (a file
  compiled with `-fshort-wchar` and one without): the compilation stops and says which. A linker script that
  places sections by the names of files finds one file. The data is laid out anew and the functions are numbered
  anew, so a map or a list of symbols of the link without it (`rilica map`, `rilica nm`, a kernel's `System.map`)
  is not that of the program compiled with it.
- **The target.** The passes ask LLVM's description of the target what an operation costs and what the target
  has, as they did when the files were compiled, so the module's triple is looked up among the targets libLLVM
  has. Without that they take the target for one they know nothing of, and may make code of vectors for one that
  has none; a module of no triple, or of one libLLVM does not know, is optimized so all the same.
- **An error of LLVM is an error of the compilation.** LLVM reports through a handler of the context, and without
  one of its caller's it prints an error and ends the process.
- **Not more than `-O2`.** `-O3` gained nothing over it in a kernel (`fork` 4% more instructions, the mean the
  same, 8% more code). LLVM's own pipeline for a link (`lto<O2>`) left one function of the kernel with an
  instruction that is not compiled here (an `insertvalue` of a structure), and is made for a program of which LLVM
  is told what its host calls, so that everything else is local to it; the exports are not told to LLVM here.
  Neither is done.
- **What it costs.** LLVM's time: 80 seconds more for a kernel that is otherwise linked and compiled in under 10,
  on the machine of [kernel.md](../kernel.md), Counted. And code: the CIL of the kernel is 41% more (13.8 MB for
  9.8 MB), since a function that is inlined is still there for its other callers and for whoever takes its
  address. So it is asked for, and not the default.

## Objects of WebAssembly (`Rilica.Wasm`)

What is no bitcode in a link is an object of WebAssembly: the few files of assembly of a kernel port, which
clang's assembler makes objects of, and what a library was shipped as (wasi-sdk's `libc.a` has one object among
its bitcode, `atexit.o`). They are read into modules of the IR like everything else, so the kernel's sources and
build need no change for them, and a library is linked as it is:

- A data segment (an `.incbin`, a table) becomes a variable in the segment's section; a symbol inside it is the
  variable or an alias of a place in it; a relocation becomes a constant that names its symbol.
- A function's code is translated in one pass. WebAssembly's code is for a stack and its control flow is nested
  (blocks, loops, ifs, and branches out of them); the IR has values and basic blocks. The pass keeps the stack and
  the locals as values of the IR. Where two ways meet (the end of a block, of an if) a local that is not the same
  value on each of them becomes a phi, and so does the value that the block leaves. At the start of a loop the
  locals that the loop sets are phis, which get their values at the loop's end, when the branches back to the
  start are known. Code that is not reached (what follows a branch, up to the end of its block) is passed over.
- An access to a global of the WebAssembly module (`__stack_pointer`, a port's `current`) becomes a call of
  `rilica.global.get.NAME` or `rilica.global.set.NAME`. A call through the table is a call through a pointer: a
  function's address is its number in the table for both.
- The instructions are those of WebAssembly 1.0, the sign extensions, the conversions that do not trap and the
  copying and filling of memory, which is what clang's back end writes of C and C++ for the features it has by default,
  and the calls that return (`return_call`, `return_call_indirect`), which it writes with `-mtail-call`: each is a call
  that [must be a tail call](compiler-memory-and-calls.md#calls-that-must-be-tail-calls).
  WebAssembly's meaning is kept where the IR's is less: the count of a shift is taken modulo the width, the
  remainder of a division by -1 is zero, the smaller and the larger of two numbers with a fraction are the IR's
  `minimum` and `maximum`. A conversion to an integer of a number that the integer cannot hold does not trap, as it
  does not in code from bitcode.
- A function with anything else (vectors, threads, exceptions, references, a block that takes values or leaves
  more than one) is one that is not compiled: the object is read all the same, and the compiler tells of the
  function with everything else it does not compile if the function is in the program.
- The constructors that the object lists become the module's `llvm.global_ctors`, which the linker reads.
- The object's memory says whether its addresses are of 64 bits or of 32.

The conformance programs are run from objects too (compiled by clang's back end in place of read as bitcode) and
held against the same native runs.

For a port's assembly it is a bridge. The study's direction is C with built-ins in place of the assembly, and the
same register globals serve that: C code can call `rilica.global.get.NAME` by an `asm` label today.

## The linker (`Rilica.Linker`)

It does what a linker of objects does up to the point where that one would write code: nothing is relocated,
because the compiler runs afterwards and has every address as a constant. (With addresses of the host an address is
known but for one number, the place of the program's data, and the link says what that is to be added to: The image,
below.)

- **Archives** are read in the format of GNU's `ar` and LLVM's, thin ones included, and in that of the BSDs, which the
  `ar` of macOS writes: a member's name is there before its content. The tables of symbols that they have are not used.
  Every member is read, which says what it defines.
- **Symbols.** Strong, weak and local definitions, declarations, aliases, the members of an archive that are
  needed. They are resolved here and not by LLVM's linking of modules, which refuses modules whose flags differ
  (the kernel is built with `-fshort-wchar`, the CPU's imports are not) and loses which module a variable came from.
  (With `--lto` LLVM links what it can before the linker runs, which then has one module in place of those: Link-time
  optimization, above.)
  A name that members of two archives define is taken from the first archive, whichever member asks for it, as
  wasm-ld takes it: a library put before the C library replaces what it defines of that one's (wasi-libc's printf
  of long doubles is such a library).
  A weak reference (`extern_weak`) takes no member: a program that asks `if (hook)` finds out whether it is linked with
  `hook`, and the question must not be what links it, as it is not for lld. The name is null unless something else needs
  the member that defines it. The same goes for the functions that the linker makes in place of a library's (`setjmp` and
  the others that go with it). wasi-libc names a `main` with arguments weakly, so an archive that has the program's `main`
  is to be given whole (`--whole-archive`), as with wasm-ld.
  An exported name (`--export`, `--export-if-defined`) takes the member that defines it, whether the program names it or not.
  What a member needs of those before it in the archives is taken before anything after it. The order decides where several
  members define a name weakly: the first that is taken has it, and it is the same one as with lld.
  A variable that several files define without a value (`-fcommon`) has the largest size and the largest alignment of these
  definitions. One with a value takes its place, whatever its size, but a weak one does not.
- **Modules for one address model.** A line of module-level assembly, `.ident "rilica.address-model=host"` (or
  `isolated`), says that a module is for programs of that model (`Linker.ModelOf`). One archive can so have a function
  for either: a member for another model is left out, and one for the program's is found before those for any. An object
  for another model is an error that names it. [The `malloc` of musl's sysroot](linux-syscalls.md#a-malloc-that-is-nets) is made so.
- **The target.** The triple of the modules says which calling convention the program has (`ProgramTarget`):
  WebAssembly's (`wasm32-*`, `wasm64-*`) or that of Linux on AArch64 (`aarch64-*-linux-*`). A module of another
  triple, and modules of two targets, are errors that name the module; one without a triple takes the others'.
- **The functions an intrinsic calls.** A compiler makes `llvm.sin.f64` of a call of `sin`, and a target with no
  instruction for it calls `sin` again. The intrinsics that are such calls (`Libcalls`: the trigonometric and
  exponential functions, `pow`, `ldexp`) ask an archive for the function as a call of it would, so a program linked
  with a C library has the library's function to call. A program without one is not wrong for that. `llvm.sincos.*`,
  which clang makes of `sincos` since its version 21, is a call of both functions, as no C has one that returns the
  two; `llvm.modf.*` is none, as the parts of a number take no more than a subtraction. The thread pointer is asked of
  musl in the same way, for the intrinsic and for the assembly that reads it
  ([AArch64](compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64)).
- **Sections.** Bitcode does not say which section a variable is in unless the source names one. The others are
  named as LLVM's back end names them in an object: `.rodata.NAME`, `.data.NAME`, `.bss.NAME`. A variable is
  zeroed data (`.bss.NAME`) when the back end would make it so: its value is zero or undef, or an aggregate of
  nothing but those. clang writes an empty structure as undef, alone or inside what holds it, and the locks of a
  kernel without lock debugging are empty structures. Minus zero is not zero bits and is data.
- **The linker script.** The subset of GNU ld's language that lays out data: assignments, `PROVIDE`, output
  sections with input descriptions (`KEEP`, `SORT`, `EXCLUDE_FILE`, patterns with character classes), `ALIGN`,
  `ADDR`, `SIZEOF`, `/DISCARD/`, `ASSERT`, `BYTE` to `QUAD`. Without a script a default layout is used: a stack,
  constants, data, zeroed data, and what is left of the last page of 64 KiB for a C library's heap to begin in, under
  the names wasm-ld gives (`__stack_low`, `__stack_high`, `__data_end`, `__heap_base`, `__heap_end`, and
  `__dso_handle`, the address by which C++ names the program when it registers a destructor).
- **What is used most is first in the data of a program with addresses of the host** (`NearVariables`). Such a program has
  the place of its data in a local and adds a variable's offset to it. An x64 instruction has any offset in it. One of
  Arm64 has 4 KiB for an access of a byte and 32 KiB for one of 8 bytes, and an address is one instruction within 4 KiB; up
  to 64 KiB it is one instruction more, and further two, each time, since the JIT does not keep such numbers in registers.
  So nothing is left unused at the start of this data, as it is in a memory of the program's own, where null would point
  there: the first variable has the offset 0, which costs nothing at all. And the variables of up to 4 KiB that code uses
  by their names come before the others, constants, data and zeroed data among each other, in the order of their uses for
  each byte of their size. A use in a loop counts eight times one outside of it, by the order of the blocks alone, and an
  access eight times an argument, which is mostly a message's text. A linker of machine code has small data in one place
  for the same reason (`.sdata`). Zeroed variables stay where they were if the program asks for `edata` or `__bss_start`,
  and what the program names a section for stays there. With a memory of the program's own the stack is before the data, so that
  all of it is far, and the order is that of the link.
- **The ends of the program.** `etext`, `edata` and `end`, each also with a `_` before it, are what linkers of machine code
  call the end of the text, of the data that is not zero and of everything, and `__bss_start` the start of the zeroed data.
  They are there where a program refers to one as a variable and defines it nowhere. mruby finds out by the first two whether
  a string is a constant of the program, which it need not copy. Text has no address, so `etext` is where the constants
  begin. A thread's own variables lie behind `edata`, as they are not before it in machine code either. So does what a
  program puts in sections of its own, which a linker of machine code has before `edata`.
- **The stack is before the data** (wasm-ld's `--stack-first`). It grows downwards, and nothing checks how far. A program
  that needs more than it has (1 MiB, and 8 MiB for an executable, or `--stack-size`) goes through the 64 KiB before it,
  which nothing is in, and out of the memory: where the memory is guarded the process ends there, with the function that
  recursed in the stack trace.
  Behind the data the stack would be written over that, and the program would go on with what it finds there.
- **The bounds of a section.** A program that makes a table of what its files put in a section finds it by
  `__start_NAME` and `__stop_NAME`, which a linker defines where the section's name could be one of C's. Where a
  program refers to one of the two and defines it nowhere, the default layout gives the section a place of its own, so
  that the pieces of all modules lie together; without that they lie with everything else that is in a section of its
  own name, in the order of the modules. With a script the two bound the output section of that name, and a symbol the
  script defines itself is the script's. A weak reference to a section that is not there is null, and another is an
  error. The variables that are a thread's own have no such bounds with addresses of the host.
- **Layout as wasm-ld's.** The kernel is linked today by unkernel's patched wasm-ld, and the layout follows it
  where the two could differ: the variables of one module that name a section are one chunk; the patterns of a
  description that stand next to each other (`*(.data .data.*)`) are one, and take the chunks that match any of
  them in the order of the link, where a sort and `EXCLUDE_FILE` begin other patterns (`*(.a SORT(.b.*) .c)` is
  three); what a sort holds is sorted as one, and chunks of one name keep the order of the link; what one
  description matches is aligned as its most aligned chunk; a symbol the program defines itself keeps its
  definition. A section that the script does not place is placed after everything else with a warning, as wasm-ld
  does (`LinkOptions.PlaceOrphans`). With this the kernels have every piece of data at the address wasm-ld gives
  it ([kernel.md](../kernel.md), Against wasm-ld).
- **The map.** The link keeps every chunk it placed with its module, its section and its members
  (`LinkedProgram.Chunks`), and `LinkMap` writes them with the columns of wasm-ld's `-Map`: an output section, the
  pieces in it, each piece's symbols (a name where it is defined: a definition that lost to another keeps its place
  and has no symbol), then the table of functions by their numbers. `rilica ld -Map=FILE` writes it at the link
  (what Kbuild passes with `CONFIG_VMLINUX_MAP`), and `rilica map BUNDLE` of a link that was kept, with the memory
  the program starts with (`--image`) and a comparison with another linker's map (`--compare`).
- **Text has no address.** Functions are in no section: the symbols that bound text bound empty ranges, as with
  wasm-ld. `__start_NAME` and `__stop_NAME` of a section that has functions are the exception, since a program compares
  them with the address of a function: libc++ puts its own `operator new` in a section to find out whether the program
  has another, and refuses `new (std::nothrow)` then. The address of a function is its number, or that of its entry in the
  table, so the functions of such a section get the last numbers, one after another, and the two names are what is around them.
- **The function table.** A function whose address is taken gets a number, from 1, in the order the program names
  them (module by module, data before code). In a program for Linux it is from 3: Linux says with 1 and 2 in place of a
  handler that a signal is ignored or held (`SIG_IGN`, `SIG_HOLD`), and a handler with such a number would never be called. The same program gets the same numbers: a snapshot of the memory
  holds them. They are not wasm-ld's numbers, which follow the relocations of each object (its code before its
  data, in the order of the machine code): the two tables hold the same functions in another order, and nothing
  outside a link reads a number. Where pointers are addresses of the host, one to a function is the address of its entry
  ([Pointers to functions](compiler-memory-and-calls.md#pointers-to-functions)), and the number only says which entry that is.
- **The image.** Initializers are evaluated to bytes. Zeros are not stored, whatever section they are in: memory
  is zero where no segment lies.
- **Relocations**, for a program whose pointers are addresses of the host only (`LinkOptions.AddressModel`,
  [Addresses of the host](compiler-memory-and-calls.md#addresses-of-the-host)). The image has the addresses of the layout, and
  `LinkedProgram.Relocations` lists the words of it that are addresses, to which the place of the data is added when
  the program is initialized. `ConstantEvaluator` finds them by computing with two numbers: a constant is a number
  and so many times the place of the data, each modulo the constant's width. An address and an offset have the place
  once and are relocated; a distance between two addresses has it no longer and is a number, also one that was cut to
  32 bits (the tables of distances that clang makes for AArch64); null never had it. The entries of the functions are before
  the data, so a pointer to a function is an address too, of a negative number.
  What has it otherwise (an address cut to 32 bits, two addresses added, one with bits turned by `xor`) cannot be
  written as a relocation, and the link says in which variable it is. In code, where the place is added when it runs,
  one cut to fewer bits is a value like others, and sums and `xor` of addresses are computed there. A word may be at any
  address: that of a packed structure is not aligned.
- **Constructors.** The functions the modules list in `llvm.global_ctors` (C's `constructor` attribute, the
  initializers of C++'s static objects) are called by a function the linker makes, `__wasm_call_ctors`, by priority
  and then in the order of the link, as wasm-ld's is. Nothing calls it but the program (the start of its C
  library) or its host, and a program with constructors that can do neither gets a warning. The functions of
  `llvm.global_dtors` (C's `destructor` attribute) are not called, and the linker says so.
- **Imports and exports.** A function that nothing defines is an import, of the module and name of its
  `"wasm-import-module"` and `"wasm-import-name"` attributes (`env` and the symbol without them). A variable that
  nothing defines is an error. A function that C declares without its parameters (`int sched_yield()`, as wasi-libc
  does) is variadic in the IR for WebAssembly, with the mark `no-prototype`. As an import it has the type of a declaration
  that says more, or else that of its first call, as wasm-ld's has, since the host has no variadic function for it.
  Exports are what the command line names and the functions with a `"wasm-export-name"` attribute.
