# Design

Rilica takes a program as LLVM IR and makes a .NET assembly of it. This says how, and why it is the way it is.
[kernel-direct-cil.md](kernel-direct-cil.md) is the study the design follows; [kernel.md](kernel.md) is how a kernel
is built with it.

```text
C files
  │ clang --target=wasm64 -emit-llvm          (a front end and no more; or wasm32, or aarch64 for Linux)
  ▼
*.o (LLVM bitcode), archives, and a few objects of assembly
  │ (--lto)        LLVM links the modules into one and optimizes them as one
  │ rilica ld      symbols, the linker script's layout, the function table, the data image
  │ rilica compile every function to a method; the assembly
  ▼
Program.dll  →  Rilica.Runtime (the memory, the table, the helpers), or in itself what it uses of it (--static-link)
                and, for a program with a C library, Rilica.Wasi or Rilica.LinuxSyscalls (the hosts of WASI and of
                Linux system calls, below)
                or, compiled for it, Rulidot's host (An assembly for Rulidot's host, below)
```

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
  linker has made of them what is compiled ([Exceptions](#exceptions-of-the-programs-language)).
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
runs 2.6% fewer instructions over twelve of its paths, each of them fewer ([kernel.md](kernel.md), Counted).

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
  on the machine of [kernel.md](kernel.md), Counted. And code: the CIL of the kernel is 41% more (13.8 MB for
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
  that [must be a tail call](#calls-that-must-be-tail-calls).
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

## Machine code for AArch64 (`Rilica.AArch64`)

Libraries of C have functions in assembly for AArch64: FFmpeg, dav1d and OpenSSL do for whole inner loops. Their builds
make ELF objects of it, beside the bitcode of the C. They are linked like the rest, and what the program uses of them is
translated: code that calculates, with integers and floating point, in general registers and in vectors, the
instructions for ciphers, and those for other threads and the system ([What is translated](#what-is-translated-of-it)).

**A program can be linked without them** (`rilica compile --machine-code skip`, and the same option of `rilica ld`). The link
says of each object how many functions it has, and a function that is only there is undefined, which matters only to a program
that calls it. That is for programs that the objects keep from being linked, such as one whose C defines a name that an object
has too. Where a function has an instruction that is not translated, `--machine-code-missing trap` is the smaller step: the
rest of the objects is in the program then. An error that is of machine code alone names the option that helps.

**A library of C that is compiled already**, as a distribution of Linux with musl has it (`libz.a`), is machine code in whole
and goes the same way. zlib, bzip2, expat, SQLite and mbedTLS were taken from such a distribution and give what they give on
a processor. It is for where there is no source: the CIL of it is 17 to 45 times as long as the machine code, since every call
hands registers over, and the types that the compiler goes by are gone. What such libraries have and this does not is
[at the end](#what-is-not-there-yet).

An object counts as much as a module of C, as with any linker, and nothing is said of what that decides: its definition is
taken before a weak one of C, a member of machine code that comes first in the archives before a later one of C, and a weak
reference finds it (`if (fast) fast();`).

Left out in any case, and told of:

- objects for AArch64 among those of a program for WebAssembly, and any object for another processor
- the objects that a C compiler puts at the start and the end of a link by itself (`crti.o`, `crtbegin.o`, `crtend.o`, `crtn.o`
  and the variants of them), which are known by their names. They have the beginnings and the ends of functions that a linker
  puts together, for a start in machine code; the start of a program here is its C library's, which calls the constructors
  itself.

`rilica inspect` counts the instructions of such objects by the names of their encodings, and the features that they need,
so that one can see what a library asks for.

Assembly that is written into C goes the same way ([Assembly in C](#assembly-in-c)).

What is read is the machine code and not the text of the assembly: that comes in several dialects, and its macros and
conditions are the assembler's work, which a build has done already.

### Reading it

- **Reading an object** (`ElfObject`): its sections, symbols and relocations, with the names that the ELF supplement for
  AArch64 has for them. A damaged file is an `ElfException` that says what is wrong. So are relocations in the forms
  without an addend (`SHT_REL`) and in LLVM's compact one (`SHT_CREL`), which no build makes unless it is told to: an
  object that was read without them would be another program.
- **What is code** (`MachineCode`): constants and tables stand between instructions, and the assembler marks where each
  begins (`$x`, `$d`). What comes before the first mark is code.
- **An instruction** (`A64Instruction`) is a word, the encoding it has and the encoding's fields by Arm's names
  (`add.Rn`). To ask for a field that the encoding does not have is an exception, since it is a mistake in what asks.

**The table of the encodings is made from Arm's own.** `eng/aarch64/encodings.sh` writes `A64Encodings.g.cs` from Arm's
machine readable description of the instruction set (AARCHMRS, whose open source edition is under the BSD license; its
notice is in [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)). For each of the 4,485 encodings it has the bits that
are fixed and the features that a processor needs to have it, and for all but those of SVE and SME, which are only
named, the fields. The description has 118 MB and is fetched by the script; what the script writes is in the repository,
so a build needs neither it nor a network.

That edition does not say what the instructions do, and so lacks what Arm says in those parts: which values of the fields
are reserved, and which features only some values need (`scvtf` of half floats, `smstart` as a value of `msr`). `eng/aarch64/encodings/omitted.txt` has
these, written by hand, for the instructions of the processor that programs are to find:

| | |
|---|---|
| Always | Armv8.0 with FP and AdvSIMD, and CRC32, LSE, RDM, DotProd, I8MM, FP16 |
| Where the host has it | AES, PMULL, SHA1, SHA256 |
| Not | All else, SVE and SME among it: a program asks for these before it uses them |

For the rest the decoder knows the encodings too, so that a message can name them, but may take a reserved word for an
instruction. It makes no difference: the processor has neither.

`Rilica.AArch64.Tests` holds the decoder against LLVM's disassembler, whose table is from elsewhere: 1,000 words of each
encoding and two million of any kind have to be the same instruction for both, or none for both. The few kinds of words
where LLVM is the one that is less strict are named in the test (`IsLessStrict`), as are loads and stores whose registers
overlap, of which Arm leaves open what they do.

### Machine code as a part of a program

An object of machine code becomes a module like any other (`MachineCodeObject`): its data are variables, its names are
symbols, and its functions are there without content. What the linker does with archives, weak definitions and aliases
goes for it as for the rest. Nothing that is not supported is an error at that point, since most members of a library's
archive are in no program.

**Its functions are translated within the link** (`MachineCodeBinder`, which the linker is given as
`LinkOptions.MachineCode` and calls when the symbols are resolved and before the table of functions is built). Not
earlier, because machine code has no types: which registers have the arguments, and whether there is a result, only the
declarations of the C that calls it say. And not later, because the compiler reads the table.

- A function is translated to IR, once for **each type that C has for it**. The arguments are where AAPCS64 puts what the
  type says, and the result is taken from there; the function that C calls has C's type, and so nothing stands between a
  caller and it. For a declaration without a prototype (`int f();`) or with any number of arguments (`int f(int, ...);`),
  which are where others are, the types are those of the calls.
- **A function is all that branches reach** from its entry. Code that several functions share (a tail that they jump to)
  is translated with each of them. But a function of 200 instructions or more that others branch to
  (`SeparateFunctions`) stays one, and the branch is a call and a return: OpenSSL's `bn_mul_mont` leads to four such
  functions, and with all of them in one method the JIT keeps little in registers. Whether that is the same shows once both
  are translated (`FunctionLifter.FindParts`). It is not, and the long one is part of the other, where a way leads back,
  which would be calls within each other without an end; where the other has left something on the stack, or something
  else than the way back in `x30`, or an exclusive load without its store; and where the long one needs what only the other
  knows, such as where its frame began.
- **Registers and flags are values** and nothing in memory: the arguments are what the registers have at the start, and
  where ways meet a register that differs is a phi. A function is translated twice for it: what a register has in a loop
  is known only when all of the loop is translated, though most have what they had before, and until then nothing can be
  said of it, not that it is a constant or half of an address. The second pass knows from the first which they are, and
  looks at the end whether it is so in what it wrote; if not, it is done once more with a phi there.
- **A vector register is a value of 128 bits** (`FunctionLifter.Vectors.cs`), and what its elements are is a matter of
  each instruction. So it has one type for all of them, `<2 x i64>`, into which what is computed is turned. An
  instruction that reads it looks through that: if it asks for the elements that were computed, it gets that vector
  itself, and the compiler sees one step follow the other. Instructions for bits only (`eor`) take the elements as they
  were computed. What writes 64 bits or a single number makes the rest of the register zero, as a step of its own (a
  shuffle with zero, as clang has it for `vcombine_u8`), and what reads only those bits again takes them from before
  that step.
- **What becomes of an instruction for vectors** is what clang makes of the function in `arm_neon.h` for it:
  instructions of the IR where they say it (`add`, `icmp` and `sext`, `shufflevector`), and one of LLVM's intrinsics
  where not (`llvm.aarch64.neon.ld3`). The compiler [knows those](#vectors) already.
- **A comparison and the condition that asks for it are one comparison** (`Flags`): what set the flags is kept beside
  them, and `cmp` with `b.lo` is an `icmp ult`. The flags as numbers are made only for what needs them (`mrs` of `nzcv`,
  a carry that is added), and what nothing uses is not written. The carry of a sum with a carry (`adcs`, `sbcs`) is computed
  from the highest bits of what is added and of the sum, which takes fewer steps than two comparisons.
- **Addresses.** `adrp` gives the start of a page, of which nothing here has any. The two instructions that make an
  address are followed instead, through what is between them, and are one constant that names the variable. The address of
  a function is that function, as in C.
- **What an instruction does** is written by hand from what Arm documents of it. No code of an emulator was used for it.

A function that uses what is not translated yet is one that is not compiled, if it is in the program: the error names each
kind of instruction once, with the functions that have it and the first place in each (`memchr+0x18`).
`--machine-code-missing trap` makes such instructions ones at which the program ends, for a program that has the function
and does not call it. An instruction of a feature that [the processor](#reading-it) does not have is
that in either case, with a warning: libraries have code for processors that they ask for first.

### Its calls and its stack

**Functions of machine code call each other with their registers** (`FunctionLifter.Calls.cs`). They need not do it by a
convention (dav1d's keep to none), so nothing is taken for granted: a function that machine code calls is translated
once more, as one that takes a block of memory with a place for each register (`Function.TakesRegisters`). What is in
the block is only what the call needs. Each such function has a summary (`CallSummary`) of the registers that it reads
before it writes them and of those that may be others when it returns; the caller writes the former before the call and
reads the latter after it, and all others stay values of its own. A register that a function saves and puts back is not
among them if its values show that. Of what a function changes, its callers use little: once all functions are
translated, `PassedRegisters` takes out of each what no caller reads, and out of the callers what is then not taken, with
all that was computed for it (flags, mostly). A function that a pointer may lead to keeps everything.

- The block belongs to the function that C calls first, as one of its variables, and goes from one function to the next.
  So in the isolated model a function that C does not call has no variables in memory, which would lie on the stack that
  the machine code itself uses.
- Where functions call each other in a circle, one of them is asked for its summary before it has one. It is taken to
  read and change everything then, which is always right: what a function does not change is in the block what it was.
- **The way back** (`x30`) has a number that is a mark. A return by `x30` goes to the caller, as what was loaded into it is
  what was saved. One by another register, in which assembly may keep the way back (`mov x15, x30`, `ret x15`), is an
  error where the register may have anything else. That what is loaded from the stack into `x30` is what was saved there is
  taken for granted: code that puts an address of its own on the stack and returns by it would go back to its caller.
- **A function of C** gets its arguments from the registers and the stack as its type says, and what it need not keep
  (`x0` to `x18`, `v0` to `v7`, `v16` to `v31`, the flags) is lost after it. The type is that of its definition, or of a
  declaration in C if it is the host's. A name that nothing defines and no C declares is an error.
- **A function of C with variable arguments** (`printf`, `open`) has them in the registers that its type leaves and on the
  stack, and only it knows of which type they are. So they cannot be put one after the other, as C passes them here
  ([Aggregates](#aggregates-and-the-calling-convention-of-aarch64)). The function gets the address of a `va_list` instead, of
  the kind that it would make itself of registers that it has saved: the block of registers has them in just that order. The
  address has its lowest bit set, by which `va_start` tells it from that of arguments on the stack, and copies the list. That
  look is only in programs in which machine code calls such a function.
- **A branch to another function** is a call and a return. A tail call it is not, but the machine's stack does not grow
  by it.
- **A call through a register** (`blr`) of an address that is known is a call of that function, and one by a table of
  the object's own functions is a `switch` with a call of each (below). Of any other it is known neither whether machine
  code or C is behind the address nor how that is called. The type's number in the table of functions does not say it: a
  pointer in `x0` and one in `x8` (where a structure is to go) are the same there. So each function of C whose address
  the program takes gets the number of its shape, which is its type and what is said of the parameters, in its entry of
  the table (`Function.CallShape`), and one function of the program calls by it: with a call of that type for each
  shape, or with the registers for a function of machine code.
  A function of assembly that C declares has the shape of its type there, so what it gives in other registers is lost.
- **C's call through a pointer** of machine code that C does not declare: OpenSSL's assembly chooses a function for the
  processor and stores its address in a structure of C. The caller's type is all that a processor would go by, so each type
  of such a call has a function that puts the arguments in registers and on the stack (`CallInst.ForMachineCode`). It is
  called where the type of the table's entry is not the call's and the entry is machine code. This is a second way out of the
  check, which costs the other calls something (`qsort` 1 to 3% with host addresses, 5 to 7% in the isolated model), so
  only a program that has the address of such a function is compiled with it.
  A function that C declares as `void f(void)` and does not call by its name counts as one that it does not declare. FFmpeg
  has such declarations for functions that take arguments, and converts the pointer.
- **A function that two files of C declare with different types** is one function for each type, and its address in the one
  file is not equal to that in the other. With one address for both, calls by one of the types would go through registers
  in memory. No program was met that compares them.

**The stack** (`FunctionLifter.Stack.cs`). A function that uses the stack finds what others left there, takes as much as
it computes, and gives addresses of it away. So it is one piece of memory for all functions of machine code, and the
stack pointer is a value like the other registers. In the isolated model it is the program's own stack, below the frame
of the function that C called. With host addresses it is one for each thread, which is made when a function needs it
(`Rilica.Runtime.MachineStack`), with addresses before and behind it that nobody may touch. A page above the first position may be
read, as the frame of a caller is there on a processor.

- **It has 8 MiB, and 1 MiB on Windows.** Linux and macOS take memory only for what is used of it. Windows counts all of it
  as used, among what all programs together may have: 100 threads with 8 MiB each would be 800 MiB there. Only what was
  machine code is on it, and the most that was met in a library is some tens of KB: all checks of FFmpeg pass with 64 KiB.
  The setting `Rilica.MachineStackSize` of the process says otherwise, in bytes: a `RuntimeHostConfigurationOption` of the
  program, or `AppContext.SetData` before the first call. A function that needs more than there is ends the process: the
  64 MiB below are addresses that nobody may touch, since it takes all of it in one step and may store at the far end first.
- Four functions that only the compiler knows stand for it in the IR (`MachineCodeFunctions`): one that begins to use
  it, one that says up to where it is used, one that sets this, and one that calls by a number of the table. The last
  position is written only before something is called that may ask for it.
- A function of C's type that uses the stack, or calls one that does, puts it back in a `finally`, so that an exception
  or a `longjmp` that leaves the function does not leave it lower.
- **What a function takes for itself is no matter of this stack** (`FunctionLifter.Frame.cs`). Most functions move the
  stack pointer by numbers that are in the code, and nothing that they call looks for the stack. Such a function does not
  ask where the stack is and puts nothing back. What it stores in one place of the code and loads after that is the value
  that was stored, so a register that it keeps for its caller is neither a store nor a load. What is left is a variable of
  the function with host addresses. In the isolated model a function that needs one stays on the program's stack as it was,
  since a variable would lie there too. On x64, a call of a function that keeps four registers and computes two steps takes
  about 0.5 ns with this, and 2.6 to 3.6 ns with the machine's stack.
- **A function stays on the machine's stack where somebody could tell the difference.** What it calls may look for the
  stack: a function in assembly that finds arguments there, one that is called through a pointer, or one of a circle of
  functions that call each other. (What a function calls is translated before it, so that is known.) It may move the stack
  pointer by what is in a register, or to a multiple of 64, say. Or it does more with an address in its frame than load and
  store at a place that the code names: it hands it on, returns it, stores it, compares it or adds an index to it.
  Interpreters compare such addresses to see how deep their calls are, and those have to be of one stack.
  **A limit:** what such a program measures leaves out the functions between that are not on the machine's stack. With host
  addresses that are those of C, and those in assembly whose frame is a variable or nothing. Where one function in assembly
  calls another by way of C, and only that is between them, both have the same stack pointer, which on a processor they never
  have. No two frames overlap by this.
- **Arguments of C that are on the stack** are values where the function only reads them, as most do. Else they are
  written to where the function looks for them.
- A function of machine code that calls itself also takes of .NET's stack, about 280 bytes each time: a thread with 8 MiB
  of it ends after about 29,000 calls within each other, whatever the machine's stack has left.
- The stack pointer may only have what is computed from what it was, or was kept on the stack itself. One from elsewhere
  is another stack, of a coroutine that is resumed, and an error.

**Jumps to an address in a register** (`FunctionLifter.Jumps.cs`) are those of a `switch`, by a table of distances or of
addresses. The register's value shows how the address is computed from an element, and the same is done here with every
element of the table: what comes out are places in the code, and the jump is a `switch` by the number of the element. An
element that the table does not have ends the program. The places are more code of the function, so it is translated
again until there is nothing new. The table ends where its symbol does, or before the next one, or before the first
element that is neither a place in the code nor 0, which may stand for what there is not.

- **A table without a name** is what compilers of C write, one after the other, so that what comes after its end is a place
  in the code as well, of another `switch` or another function. Its end is what the code before the jump says of the
  element's number: a comparison on each way there, or a mask. (Code that is not optimized puts the number into the frame
  before it compares it, and takes it from there for the jump. That is the same number only if no call, and no store through
  a pointer, comes in between. A plain load does not say that C reads a `volatile` or relaxed atomic variable: where another
  thread writes one in the frame just between a store and a load of the same function, and a `switch` goes by it, the
  program may end.) A comparison counts only if it is of all the bits that the number is of:
  `if ((signed char)x > 5) return;` before a `switch (x)` says nothing of the cases above 255. Where nothing is said, what
  is after the end only makes the function larger.
- **The table's address may be older than a call**, since compilers compute it once before a loop, and have it in a register
  that a called function has to leave as it was, or in the frame. Of a call through a pointer nobody knows what it does to
  either. So where a jump is not understood otherwise, it is looked for as if calls left what the calling convention says
  (`x19` to `x29`, and what was stored in the frame last on every way there). What was found by that is not taken on trust:
  after the call the register is compared with what it had before, and what is loaded from the frame with the address that it
  should be, and the program ends if they differ. After that the value is the known one. The jump leads to more code, which
  may store another table's address in the same place of the frame. Then the function is translated anew without this, and
  the jump is one to another function: pieces of the code are functions of their own, which is slower, but right.
- **The place that the distances of a table are from** is an address in the code that is no function, though it goes to
  other functions in a register like any other value. So it gets one that ends the program in place of code from the middle of
  a function, which would be translated with registers that nobody set. Only if data has this address as well, such as a
  table of addresses, the code there is a function.
- **What only data has the address of** is translated before the data is put in its place, since only the code that jumps
  by a table shows that the addresses in it are not functions.

- A register may have the address by one of several ways: by one of two tables, or by a choice between two places. Each
  place has a number then, and these are joined as the addresses are. The same is done where not the address but that of
  the element is one of several.
- **A call by a table** (`blr`; dav1d has functions of a few instructions in one) is found the same way and is a branch to
  a block with a call for each function. So it is known what these change, and that they can be in the table by a distance,
  by which nothing could be called at run time. A call that nothing is known of may change every register, also the one
  with the table's address, which the next call in a loop goes by. So the calls are looked for as if such calls changed
  none, and then the function is translated with what was found, which shows whether it holds. Where it does not, and where
  one of the table's elements is no function of the object, it is a call through a pointer. So it is where a table of
  addresses has something else in it, or more than 16,384 elements.
- The table itself has zeros in the place of what jumps go by, as code has no place in memory, and in that of distances by
  which calls go. (The addresses of functions in a table of calls stay: the program may read them for something else.) So has
  other data with a distance to code, of which a warning tells.
- What comes after a table whose end does not show may be other data, such as the addresses of functions that C calls. So the
  zeros are only put where an element is the jump's for certain: up to the first 0, and up to the next place that something
  in the object has the address of. What comes after that stays as it is, though the jump could go there. So does a table of
  addresses if the function has another jump, by an address that it loads, which is not understood: it may go by this table.
- `adr x30, 1f` and a `ret` elsewhere in the function is a jump of this kind.
- **Nothing runs after a call that does not come back**: of `abort`, `exit` and such, if the program has no others by
  these names, of `__stack_chk_fail`, of a function that C says it of, or of one whose every way ends in such a call.
  Compilers write nothing after it, so that another function follows, or a case of a `switch` for which the registers
  have something else.
- **A jump to another function** is a call through a pointer and a return, if the address is from the caller, from
  another function, from a variable, or from constants that have addresses of functions: as with a branch, the arguments
  stay where they are, also those on the stack. What is loaded from memory may be where the caller goes on as well,
  saved on the stack and loaded into any register. That shows only when the program runs, so such a jump looks for it
  first and is a return then.
- A jump that is not understood is an error: one to an address that is computed, or is from a table that nothing writes. In
  twelve libraries in assembly (dav1d's 169 tables among them) there is none but musl's `longjmp`, which is
  [another matter here](#going-back-to-a-place-setjmp-and-longjmp). In 21 libraries in C that a distribution has compiled
  (SQLite, curl, zstd, mbedTLS and ncurses among them) there is none either. One was met in Oniguruma's matcher, which writes
  addresses of its own code to a table in memory.

**An instruction that the processor does not have** tells the program, if it can be told: a function `void
__rilica_fault(int signal, int code)` that the program defines is called with `SIGILL` and `ILL_ILLOPC`. Libraries find
out what a processor has by trying it, and leave the handler of the signal by a `longjmp`. Without such a function, or
when it returns, the program ends, and the exception says why.

### Assembly in C

A module of IR has assembly in three forms. LLVM's own assembler makes machine code of each when the module is read
(`AssemblyOutliner` in `Rilica.Llvm`), and the rest is as above: the machine code is a module beside that of the IR
(`Module.AssemblyPart`), and as the two were one file, the linker has both in a program or neither.

- **Inline assembly** (`asm`). A piece becomes a function that has only it as its content, which LLVM compiles, and the
  module calls that function. What the text means depends on the registers that the operands get, by their constraints,
  and on what else it says it changes. That is LLVM's work here as it is in a build for a processor; the function
  has its arguments and results where AAPCS64 puts them. (Results may be more than any of C's: numbers in both kinds of
  registers, or more than eight of a kind. They are where LLVM puts them then, the first in the registers of each kind,
  the second all in memory, whose address the function gets in `x8`.) Pieces that are the same in a module are one function,
  but for those that put something in another section, which is a variable of each.
- **Operands that have to be known** (the constraints `i`, `n`, `S` and those for the numbers that an instruction has room
  for) stay in the function, as LLVM takes no argument there. So the call is made anew without them, and the same text
  with another number is another function.
- **`asm goto`** may go on at a label of the C. Its function gives the number of the place, and what calls it goes there
  by a `switch`.
- **A function that is nothing but assembly** (`naked`) is taken as it is, with the returns that it has in it.
- **Assembly between the functions of a file** (`asm` at the top) defines names, as a file of assembly does, and is
  linked like such a file. With `--machine-code skip` it is passed over, but for the `.set` that the linker reads itself
  ([The linker](#the-linker-rilicalinker)). The versions of a shared library's functions (`.symver`) are passed over always:
  they mean nothing in a program that is linked as a whole.

Names that only the file knows are in both of its halves. The object that LLVM makes asks for the IR's as for any that
is defined elsewhere, and no other file is to see them: they get names of their own in the link, which end with a part of
the hash of the file. A line of the source is that of the call.

What the compiler knows by its text (`Compiler.IsCompiled`: empty templates, barriers, the instructions for a CRC, and a
few others, [The calling convention](#aggregates-and-the-calling-convention-of-aarch64)) stays in the IR. It is code in its place, where a translated piece
is a call.

What LLVM refuses is an error with its words; what is not translated names the text of the assembly. What is not there:

- An address of a label of C (`&&label`) as an operand, and assembly after which an exception may leave (`invoke`).
- Assembly that notes its own place in another section (the kernel's tables of alternatives), as code has no place here.

mbedTLS (its products of large numbers, and choices that take one time whatever the values are) and the arithmetic of
PHP's engine, which notices an overflow by `asm goto`, were run so, with the results of a native build in both address
models.

### What is translated of it

- **General registers**: loads and stores, arithmetic, logic, fields of bits, products and quotients, conditions, branches,
  calls, jumps by a table, the stack, barriers, the CRC32 instructions, and the relocations of addresses, literals and
  branches.
- **Atomic instructions**: loads and stores with an order, exclusive ones, and those that change a number in memory in one
  step (`cas`, `swp`, `ldadd` and their like), of 1 to 8 bytes ([below](#other-threads-and-the-system-in-machine-code)).
- **Vector registers**: loads and stores of all kinds (`ldr`, `ldp`, `ld1` to `ld4` and `st1` to `st4` of whole registers and
  of single elements, `ld1r` to `ld4r`), moves of elements and between the kinds of registers, constants, logic,
  comparisons, the orders of elements (`zip1`, `uzp1`, `trn1`, `ext`, `rev64` and their like), and the arithmetic of
  integers: sums and products, also with one element for all, those that stay in their range or round, shifts, wider and
  narrower elements, sums and extremes of all elements, tables (`tbl`, `tbx`), sums of products of bytes (`sdot`, `usdot`,
  `smmla` and their like). Arguments and results of C in them are those of floating point, vectors, and structures of up to
  four of a kind.
- **Floating point** of 16, 32 and 64 bits, one number or a vector ([below](#floating-point-in-machine-code)).
- **Instructions for ciphers**: the rounds of AES, SHA-1 and SHA-256, and the products of GCM
  ([below](#the-processor-that-a-program-finds)).
- **System calls** (`svc`), and **registers of the system**: the flags, the thread pointer, the count of the time with its
  frequency (`cntvct_el0`, `cntfrq_el0`), which are those of `Stopwatch`, `fpcr` and `fpsr`, which have nothing, and those
  that say what the processor is and has.
- Not yet: the lines of the source (`.debug_line`).

Some of it is as it is because of what a program here is:

- C cannot call a function of machine code that it does not declare as one that takes any number of arguments. Such a call
  ends the program.
- Machine code cannot call functions of C that return twice (`setjmp`, `vfork`), or functions of the host that take any number
  of arguments, of which `Rilica.LinuxSyscalls` has none. A call of the latter through a pointer ends the program.
- Of `v8` to `v15` a function of C keeps the lower halves for its caller, and nobody may count on the upper ones. Here they
  stay as they were.
- `ABS32` and `ABS16` relocations of an address take its lower bits without a check, which an ELF linker makes: the
  addresses of the host are not known when the program is linked.
- The bits that say what happened to some result, that it was kept in its range or rounded, are not kept: `fpsr` is always 0.
- The distance from data to a function (`R_AARCH64_PREL32` of its name) is an error, where it is one of another object,
  and zero with a warning for code of the same object.

`Rilica.AArch64.Tests` has a small function for each instruction with each kind of its operands (1,570 of them,
`Instructions/IntegerInstructions.cs`), 2,715 for those of vectors (`VectorInstructions.cs`,
`VectorArithmeticInstructions.cs`), 1,121 for those of floating point (`FloatingPointInstructions.cs`), 386 for atomic ones
(`AtomicInstructions.cs`), 55 for those of ciphers (`CipherInstructions.cs`), and 47 that use the stack, call and jump
(`CallInstructions.cs`), which it runs translated and by a processor, with numbers at the edges of what they can be, and
compares all results and flags. Where no such processor is at hand (qemu's user mode on Linux, or a host that is one and has
the instructions) it compares with the record of such a run.

### Floating point in machine code

`FunctionLifter.FloatingPoint.cs` has each name of an instruction once, for one number and for vectors of all sizes: the IR's
instructions are for both, and what it has none for is LLVM's intrinsic for the vectors of AArch64 with the instruction's
name, which the compiler knows from `arm_neon.h`. So a function of assembly and one with the same intrinsics become the same
code.

- **What a register has** is the number that was written last, whatever its type, and it is taken for another only where an
  instruction asks for another. A loop that adds up one number has it in one local as a number, and one in an FFT has its
  vectors of `float` as such.
- **`fmla` and `fmadd` are rounded once**, by `llvm.fma`. That is one instruction on Arm64, and on x64 where that has FMA; else
  it is computed by several, or by the C library's function ([Vectors](#vectors)).
- **A comparison** (`fcmp`) sets the four flags, and what is asked of them is asked of the numbers instead, as for integers:
  `b.gt` after it is a jump that compares. `NumberFlags` has which question each condition is, also where one of the two is no
  number (NaN): `b.lt` is then taken and `b.mi` is not.
- **The least and greatest**: `fmax` gives NaN where one is that, `fmaxnm` the other. Where one of the two is a NaN that
  signals, `fmaxnm` gives a NaN on AArch64 and the other here.
- **Which NaN** comes out of a sum or a product is the host's choice: x64 makes one with the sign, AArch64 one without, and
  of two they take different ones. The tests take all for one.
- **Halves** are computed with as floats, one operation at a time ([Values](#values)). Between them and an integer of 32 or 64
  bits with digits behind the point (`scvtf h0, x0, #12`) it goes by a double, and one of more than 53 digits is first
  made one that has zeros at its end and is rounded to the same half.
- **How numbers are rounded** cannot be set. `mrs` of `fpcr` gives 0: to the nearest, no flush of small numbers to zero, NaNs
  as they are. `msr` of 0, or of what was read there, does nothing, and another constant is not translated: a library that
  has small numbers flushed to zero for speed has to be built without that. What is no constant (it was kept on the stack, to
  be put back) is looked at when it is set, and ends the program where it is not 0.

OpenBLAS (its kernels for Neoverse N1) passes its tests of the C interface, and FFmpeg's functions for sound and its
transforms pass its `checkasm`. Loops of vectors are as fast there as those of a build for x64 with vectors of 128 bits, and
products of matrices take 1.1 to 1.3 times as long. Each of those functions has all sizes of blocks unrolled, some 2,400
instructions, and is [several methods](#a-function-as-several-methods): as one it is more than the JIT optimizes, and took 4 to
9 times as long.

### Other threads and the system in machine code

- **An exclusive load** (`ldxr`, `FunctionLifter.Atomics.cs`) is a load that notes the address and the value, and the exclusive
  store after it is a compare and exchange with that value. What is noted is like two registers more, so the two can be in
  different blocks. It differs from a processor in one thing: where another thread changed the number and changed it back in
  between, the store is done, which a processor refuses. An algorithm that relies on that (a list from which elements are
  taken with nothing but `ldxr` and `stxr`) can go wrong. A store to another address than that of the load is not done, and
  one with no load before it in its function is an error. `clrex` clears what the function has noted, and not what its caller
  has.
- **Orders** are not told apart: `ldar` and `stlr` are sequentially consistent, and what changes a number in one step
  (`Interlocked`) orders all that is before and after it.
- **Pairs of 16 bytes** (`ldxp x0, x1`, `casp x0, x1`) are not translated, since .NET has nothing that changes 16 bytes in
  one step. Pairs of 8 bytes are one number.
- **A loop that waits** for another thread may do so with a plain load. The JIT does a load once, before the loop, if nothing in
  the loop stores and the address stays the same, and the loop would never end. `WaitingLoops` finds these loads and makes them
  volatile, and those of a function that consists of little else, which may be in a loop of its caller. That is one with no
  more than four loads: a loop in C around a function that comes to the place through more pointers than that does not end.
  A loop may wait for the handler of a [signal](#signals) as well, for which the program looks before volatile loads. So where
  a loop stores something, a load is volatile if a branch of the loop goes by it and by nothing else that changes in the loop,
  such as a number that the loop counts, be it in a register or in memory. A loop that computes and loads the number of its
  rounds each time (`i < c->limit`) would take twice as long with volatile loads. Of a function that stores something, the
  loads are volatile that it gives back, for a loop of its caller. A loop that stores something does not see what a
  handler has written if it looks at another place in each round, through a table of flags for instance, or compares the flag
  together with a number that it counts (`stop & mask`, where the mask changes).
- **A system call** (`svc #0`) is the call of the C library's `__rilica_call_host`, or of `__rilica_syscall` where there is no
  C library ([The host of Linux system calls](#the-host-of-linux-system-calls-rilicalinuxsyscalls)), with `w8` and `x0` to
  `x5`. The other registers stay as they were.
- **The thread pointer** (`tpidr_el0`) is what `__builtin_thread_pointer` gives. It can be read and not set.
- **`dc zva`** makes 64 bytes zero, as `dczid_el0` says. The operations on caches do nothing: they are for code that a program
  writes, and it cannot write any here.
- Registers and operations that need a feature which the processor lacks (`dit`, `rndr`, `dc cvap`) are illegal instructions
  like others of such a feature (`A64Processor`). The counter of cycles is one too, since Linux does not let programs read it.

### The processor that a program finds

Libraries have more than one function for the same: for any processor, and for one with instructions that not all have.
They find out in one of two ways what there is, and both have to come to one answer: by asking the system
(`getauxval(AT_HWCAP)`), and, where nobody can be asked, by running such an instruction and seeing whether the signal of an
illegal one comes (OpenSSL does that with any C library but glibc and a few others). `Rilica.Runtime.MachineCpu` decides
it for a process, and the auxiliary vector and the machine code both ask there.

- **What is there always** is what costs little without an instruction for it: vectors, the CRC, rounded products
  (`sqrdmlah`), sums of products of bytes (DotProd, I8MM).
- **The instructions for ciphers** are there if the host's processor has some for the same: AES and the products of GCM on
  Arm64 and on nearly all of x64 (AES-NI, `pclmulqdq`), SHA-1 and SHA-256 on Arm64 only, as .NET has no method for x64's.
  Without them the library's other code is the faster one: SHA-256 step by step takes longer than OpenSSL's in vectors.
- **What is slow** is not told of. Arithmetic with halves (FP16) is the processor's, but each vector of them is made one of
  floats and back: code that asks has another way, which is that with fewer such conversions.
- **The registers of the processor** (`id_aa64isar0_el1` and those beside it) say the same as the auxiliary vector
  (`MachineCpu.Identity`), as they do on Linux, which answers for the processor when a program reads them. `midr_el1` has no
  maker (0), so that nobody takes it for one whose instructions are known to be slow or fast.
- **The setting** `Rilica.MachineCpu` of the process adds and takes away: `+crypto`, `+aes`, `+sha2` and the same with `-`,
  several with commas, of which the last one counts. `rilica compile --executable --machine-cpu=+sha2` writes it into the
  program's `runtimeconfig.json`, and as `MachineCpu` it is a property of `eng/executable`. For a library it is a
  `RuntimeHostConfigurationOption` of the program that uses it, or `AppContext.SetData` before the first call. Code
  that was built for a processor with SHA-2 and never asks needs `+sha2` on x64, and with it runs there step by step.

**The instructions** are methods of `Ops` (`Ops.Ciphers.cs`), to which the intrinsics of `arm_neon.h` go as well
(`FunctionLowering.Ciphers.cs`): the translation of machine code makes the same calls of LLVM's intrinsics. On Arm64
each is itself. x64's rounds of AES add the key at the end and AArch64's at the start, so `aese` is x64's last round
with the key added before and zero for its own, and `aese` with an `aesmc` after it, which is what every other round
consists of, is one instruction too (`FusedOperations.WholeRound`). Where one round follows another in a block, or
something is added to the last one, that key (or what is added) is what x64's round adds (`CipherRounds`): then there is
neither a zero nor an instruction for the key, but for the first round. What goes from round to round is the state with
the key of the next one on x64 and the state alone on Arm64, and only the methods of `Ops` know which. Of the products
of 64 bits x64 has one instruction for any halves, so that the halves which C takes out of vectors first stay where they
are. Where the processor has nothing, `SoftCiphers` computes the same without a table and without a branch on what it
computes on, since the time that these take would tell of the key. (That holds where the processor has vectors for .NET
at all, as all of x64 and Arm64 have. Without them .NET compares element by element, and may branch.) It is slow (12 MB
of AES in a second, 90 MB of SHA-256), and no library comes to it that asks before.

**Before the first of them** in a function (`FunctionLifter.Ciphers.cs`) it is checked that they are there, and not again on
the ways on which it was. The check is a call of a small function, so that the code around it stays one block, and what
it asks is a field that is written once, which the JIT takes for a constant. Where they are not there, the program gets the
signal (`SIGILL`, with the position of the machine's stack as it is there), if it has asked for signals at all; otherwise it
ends with an exception that names the setting. The intrinsics of C have no check: who compiles for a processor with
AES says that it has it.

An instruction that this processor never has (SVE, random numbers by `rndr`) is an illegal one in the same way, and what
follows it is not looked at.

The tests of OpenSSL 3.5 for its ciphers, hashes, elliptic curves, RSA and TLS, those of wolfSSL's `testwolfcrypt`, those
of mbedTLS for its ciphers and hashes, and the functions for ciphers and hashes of libgcrypt and BoringSSL were run with
these instructions, and gave what a native build gives; those of the ciphers in both address models, and with the
setting both ways where the library asks. On an x64 processor AES-128-GCM of OpenSSL is 12 times as fast with them as
without (1.9 GB/s for blocks of 16 KB; native code for x64 with AVX-512 comes to 15.6 GB/s).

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
  for another model is an error that names it. [The `malloc` of musl's sysroot](#a-malloc-that-is-nets) is made so.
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
  ([AArch64](#aggregates-and-the-calling-convention-of-aarch64)).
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
  it ([kernel.md](kernel.md), Against wasm-ld).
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
  ([Pointers to functions](#pointers-to-functions)), and the number only says which entry that is.
- **The image.** Initializers are evaluated to bytes. Zeros are not stored, whatever section they are in: memory
  is zero where no segment lies.
- **Relocations**, for a program whose pointers are addresses of the host only (`LinkOptions.AddressModel`,
  [Addresses of the host](#addresses-of-the-host)). The image has the addresses of the layout, and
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

## The compiler (`Rilica.Compiler`)

### The assembly

| Type | |
|---|---|
| `State` | The memory, its address and its mask, the function table, and the register globals: in static fields, or in an object (below). With addresses of the host, `Memory` is the place of the program's data, there is neither a memory object nor a mask, and the thread pointer of a C library is a field that each thread has for itself |
| `F0`, `F1`, ... | The program's functions as static methods named after their symbols, 2,048 to a class |
| `Imports` | For each import that no type of the host is bound to: a pointer the host sets, and a method that calls it |
| `Exports` | The exported functions under their exported names, and the exported addresses as constants. With addresses of the host: pointers as `void*`, an exported address is a method that returns it, and the first call initializes the program. The start of a [program that starts by itself](#a-program-that-starts-by-itself) is not public |
| `Program` | In a program that starts by itself: `Main` |
| `Callbacks` | `Create`, which makes a method of .NET a pointer to a function for the program, once for each type that the program calls through a pointer, and `Free` ([Callbacks](#callbacks)). It is there with addresses of the host, unless the program starts by itself, and otherwise with `--callback-slots` |
| `FunctionPointers` | For each exported function that the program could call through a pointer, a method of its name that returns the pointer ([Pointers to exported functions](#pointers-to-exported-functions)). It is there where `Callbacks` can be |
| `Module` | `Initialize(LinearMemory)`: sets the state, fills the table, copies the image; `MemoryMinimum`, `TableSize`. With addresses of the host: `Initialize()`, `Base`, `ImageSize`, `TableSize` |

### The state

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

### One assembly with all that it uses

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
  its own that called `setjmp` ([Going back to a place](#going-back-to-a-place-setjmp-and-longjmp)): the exception is of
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

### A program that starts by itself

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
  itself](#the-host-of-linux-system-calls-rilicalinuxsyscalls) does. To one of WASI the current directory is `/`: wasi-libc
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
    ([The host of Linux system calls](#the-host-of-linux-system-calls-rilicalinuxsyscalls)).
  - To a program of Linux the user, the groups and the number of the process are the system's, as is whose a file is
    ([The host of Linux system calls](#the-host-of-linux-system-calls-rilicalinuxsyscalls)), and a terminal has its
    size.
- **The pointers of a program for Linux are addresses of the process** ([Addresses of the host](#addresses-of-the-host))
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

#### Files that the system starts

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

### A program that an application runs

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
  application](#a-program-inside-of-an-application)), and none of it is generated, as with [a program that starts by
  itself](#a-program-that-starts-by-itself).
- **Each run has a state of its own** (`StateMode.Instance`), with its data and its function table. The class of the
  state is derived from the host's `ProgramInstance`, so the object that the program passes to all of its functions is
  what the host knows a run by: the functions that the C library imports are those of `HostedImports`, which take it
  as one more parameter at the end. So a system call or a `malloc` looks for no host by its thread. That a program's
  data is in an object and not in static fields costs no time that could be measured (zlib, LZ4, SQLite, Lua).
- **Each thread of a run has an object too**, a copy of the first one's (`ProgramInstance.CreateThread`): the data and
  the function table that the copies refer to are the same, and the thread pointer and the address of [the thread-local
  variables](#thread-local-variables) are fields that each thread sets anew as it begins (`RunThread`, which is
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

### An assembly for Rulidot's host

`CompilerOptions.Host` (`rilica compile --host rulidot`) says which host starts the assembly. The functions are
compiled the same for either host; what is around them is what the host asks for. Rulidot's host starts an assembly
of the shape that its own compiler of WebAssembly writes and asks it for nothing but that shape, so an assembly of
the shape, with a description of the program in it, is a kernel that host starts as it is
([the study](kernel-direct-cil.md), The conventions of the generated code). Nothing of Rulidot is changed for it.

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
  kernel, and gets the hooks as a list ([kernel.md](kernel.md), Libraries of C#).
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

### What is not compiled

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

### Calls that cannot work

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
- A [call that must be a tail call](#calls-that-must-be-tail-calls) and passes the address of a variable of the caller is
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

### Values

| IR | CIL |
|---|---|
| An integer of up to 32 bits | `int32`; the bits above its width are not defined until an operation looks at them |
| An integer of 33 to 64 bits | `int64` |
| A pointer | `int64`, or `int32` in a program of 32-bit pointers (The width of a pointer, below) |
| An integer of 65 to 127 bits | `System.UInt128`, through helpers |
| An integer of 128 bits | Two `int64`; `System.UInt128` as an argument, a result, and for the operations that are helpers |
| An integer of more than 128 bits | An `int64` for each 64 bits of it |
| `float`, `double` | `float32`, `float64` |
| `half` (`_Float16`, `__fp16`) | `int32` with the number's 16 bits; floats while it is computed with |
| `fp128` (a `long double` for WebAssembly and AArch64) | `System.UInt128`: the number's bits, through helpers |
| The pair of an overflow intrinsic or a `cmpxchg` | Two locals |

A narrow integer is extended where an operation needs it and not before (`Extension`): a comparison, a division, a
right shift, a widening conversion, an argument or result that the IR marks `zeroext` or `signext`. What is known
without looking (a load, a comparison, an extension) is not extended again, and neither is a phi whose values are all
known to have zeros above their width (`FindZeroExtendedPhis`). A loop's phi takes its own value back over others, so all
are taken to be such first, and those that take a value that is not are struck out until none is left that does. A loop
that carries a byte it has loaded, as zlib's search for a match has two, extended it at every turn before.
A condition is 0 or 1, so all bits of it (`sext i1`, which every choice without a jump is made with) are its negative: two instructions
less on Arm64 than shifts up and down and a widening.

**An integer that no processor loads.** clang reads the bit fields that lie next to each other at once: those of a DNS
header, 12 bytes, are an `i96`. Such an integer is loaded and stored by just its bytes, since those behind it may be
another's, or on a page that is not there. One of 5 to 7 bytes is its first four and its last four, which have some in
common (`Ops.LoadBytes`), one of 9 to 15 its first eight and its last eight (`Ops.LoadBytes128`), and one of 3 is two and
one: two moves and a shift. A copy to a local that is read there as a whole is as few instructions, but the processor
has the whole only once both parts are in its cache, which a loop that looks colours up waits for each time.

**The intrinsics of integers** (counts of bits, `bswap`, shifts of two words joined, saturating sums, sums that say
whether they overflowed) are there for every width up to 128 bits. clang makes them of plain C, by what a program computes
and not by what a processor has: a number of six bytes that a header has in the network's order is a `llvm.bswap.i48`,
and a loop that counts the bits of an `__int128` a `llvm.ctpop.i128`. One of a width that is no CIL type is that of the
type with what is above its width taken away before or after: the bytes of an `i48` are those of 64 bits turned, and
shifted down by 16. A product of 33 to 63 bits can have more than 64, so whether it fits is asked of 128.

**One of two values.** A `select` is a move over a jump: the value for where the condition does not hold is
stored in a local, and where it holds, the other is stored over it (`FunctionCompiler.EmitSelect`). The JIT makes a
conditional move of that, and only outside a loop: inside one it keeps the jump, since a conditional move there may
make each turn wait for the turn before (`optIfConversion`, "Skipping if-conversion inside loop"), and it has no
other way to a conditional move (some choices in loops are arithmetic instead: Where values are held, A choice in a loop). So the code is what the JIT made of the helper that a `select` was
(`Ops.Select32`) where it inlined the helper, and it is that everywhere: a method that is at the JIT's limit of
locals has no helper inlined any more (Inlining, The JIT's limits), and a `select` was a call there, in the largest
functions of a program. All three operands are computed before the jump, since one that is computed in place may be a
call. `llvm.umin`, `umax`, `smin` and `smax` of 32 and 64 bits are compiled the same way, and a shift of two words
joined by a constant (`llvm.fshl`, `fshr` with two values) is two shifts and an `or`. Those of 8 and 16 bits have no
jump: the difference as a number of 32 bits is cleared by its sign (`d = a - b; min = b + (d & (d >> 31))`). They are
the points of an image and the samples of a sound, of which the greater cannot be foretold: a filter that sorts nine
points takes 0.35 of its time.

The local is that of the value itself (`FunctionCompiler.TryEmitChoice`), and a value that is chosen so is never computed
where it is used (Where values are held). What is on the stack at a jump the JIT stores in variables before it and loads
again behind it (`impImportBlock`, "If the stack is non-empty, we might have to spill its contents"), and a local that all
selects of a method share is one variable with many places where it is assigned. Where the value's local has one of the two
already, as that of a variable has which is assigned under a condition, only the other is assigned. An operand that is
computed in place goes through a local that the instructions of a method share (`RentScratch`), and so does the value where
an operand is read from its local. A method that is a part of a function hands none of the shared ones on.

A `select` between two conditions that is not branched on (`select a, true, b`, what `a || b` is where `b` might be poison)
is an `or` or an `and` of the two: all is computed by then, and a jump would be one that data decides. The JIT compares
under a condition for it (`ccmp` on Arm64). libwebp asks so whether any of 16 coefficients is too large for a short way to
quantize them.

A select without a jump at all (`f ^ ((t ^ f) & -c)`) was measured and gained nothing over the programs of
[programs-benchmark.md](programs-benchmark.md): the selects that a processor predicts well cost more that way than
the others gain.

**A subtraction that stops at zero** (`llvm.usub.sat`, what a compiler makes of `a > b ? a - b : 0`) of fewer than
64 bits is the difference of the two as numbers of 64 bits, cleared by its own sign (`d & ~(d >> 63)`), and of 64
bits it is cleared by a comparison (`d & ((a < b) - 1)`). Here a jump was one that data decided: zlib moves every entry of its
table of positions by such a subtraction when its window moves, and `deflate` at level 1 takes 0.80 of its time
without it. A sum without a sign that stops at the greatest number (`llvm.uadd.sat`) is made in the same way, with all bits set.

**With a sign** (`llvm.sadd.sat`, `llvm.ssub.sat`, which a compiler makes of a limit to 32 bits in C, and of `vqaddq_s32`'s
relatives for one number) there is a jump, over the furthest number: `s == (long)(int)s ? s : (s >> 63) ^ int.MaxValue`, where `s`
is the sum in 64 bits. A number that does not fit is the exception, so a processor predicts the jump. A sum of 64 bits does not fit
where its sign is that of neither number. These were calls of a helper that computed with .NET's `Int128`, some 30 instructions:
of what Opus ran to encode speech, a seventh was that. `llvm.fptosi.sat` and `llvm.fptoui.sat` to 32 or 64 bits are .NET's own
conversions (`conv.i4` and so on), which give the furthest number and 0 for NaN since .NET 9.

**Such subtractions of neighbors in memory are one of a vector.** A loop over a table of unsigned shorts
(`*p = *p > by ? *p - by : 0`, as zlib has it) has several of them in a turn where clang unrolled it. The target it was
told of has no vectors, so it made none, but the processor that runs the assembly has an instruction for eight at a
time. `SubtractionPacking` finds them before a function is compiled and puts IR of a vector in their place, which is
compiled as any other ([Vectors](#vectors)). An element is a load of 16 bits, `zext`, `llvm.usub.sat.i32`, `trunc` and a
store to where it was loaded from, each used by the next alone. Eight, four or two of them become one:

```text
load <4 x i16>, llvm.usub.sat.v4i16, store <4 x i16>
```

- **What is beside each other is computed.** Each target and version of clang writes the addresses in another way. For
  wasm32 it unrolls the loop four times, and the addresses are one pointer less 2, 4, 6 and 8. For AArch64 without
  vectors it interleaves two turns, and each address is made from the number of the turn, as `last - 2 * i` and
  `last + (~i << 1)`. So an address is taken apart into a sum: values, each so many times, and a constant
  (`getelementptr`, `add`, `sub`, `mul`, `shl`, and `xor` with -1). Two whose values are the same are as far apart as
  their constants are.
- **Nothing else may touch memory between the first load and the last store**, but the other elements of the same sum.
  They are at other places. The amount is the same value for all. It may be more than an element can be, and is cut to
  65535, which takes every element to 0 as well. The vector of it is made before the loop, where the loop is one block.
- **The bytes read and written are those of the scalar code**, so nothing faults that did not. For that no address may
  wrap around between two neighbors. With 32-bit pointers it has to be `inbounds`. Addresses of the host do not wrap. A
  masked pointer may be at the end of the memory where its neighbor is at the start, so a program with 64-bit pointers
  and a memory of its own (a kernel) is left as it is.
- **Other threads** may see the accesses in another order, or as one, as they may those of any code that is not atomic.
  Volatile and atomic ones are left alone.

The times are in [the benchmark](programs-benchmark.md#packed-subtraction-and-jit-timing). (An assembly compiled before
this was done so calls `Ops.SubtractSaturate16x4`.)

Where the target has vectors, clang makes the loop one of them itself, with what the C says left in it: the shorts are
widened to 32 bits, subtracted there and cut, and since the loop goes down the table, each vector is turned round when it
is loaded and again before it is stored. LLVM's back ends find that neither is needed, and so does `VectorNarrowing`,
before the lowering splits the vectors that are too wide: a subtraction that stops at zero, from numbers that were widened
for it, is one of the narrow ones (of an amount that is cut to the most they can be), and what is computed element by
element between two turns of a vector is computed without them. zlib's loop takes 12 instructions for 16 shorts, as the
host's own does, where it took 48.

**A rotation.** C has no rotation, and LLVM makes `llvm.fshl` (a shift of two words joined) with one value for
both words of `(x << n) | (x >> (32 - n))`. For that the helper is `BitOperations.RotateLeft` or `RotateRight`
(`Ops.RotateLeft32`, ...), which the JIT compiles to the processor's instruction. Of the helper of two words, which
has to give the first word back for a shift by nothing, it makes two shifts, an or and the copies around them: a
kernel has 1,900 rotations (hashes, checksums, ciphers), and its code is 0.18% fewer instructions with them. Of
the kernel's work that is `fork`'s, which runs 1.6% fewer instructions ([kernel.md](kernel.md), Counted).

**An integer of 128 bits.** `System.UInt128` is a structure whose operators are methods, and the JIT stops inlining in a function that has
many of them. That is where C has such integers: a product of two numbers of 255 bits, as the curves of signatures have them, is
25 products of `uint64_t` as `unsigned __int128` and their sums, and most of those operators were calls. So before its function is compiled
(`IntegersOfTwoWords`), such an integer is taken apart into two words of 64 bits. A sum is two sums, with the comparison of the lower one
for what it carries; a shift by a constant is of whole words and then of the bits that are left; the word above a number
that was made wider is a zero or its sign, and what is computed with a zero is nothing. A product is `Math.BigMul` of the lower
words, which is `mul` and `umulh` on Arm64, and of the others only what is not zero. A load is two loads. What nothing takes of all that is
dropped, as the lower word of a product is of which only the upper is taken.

The integer is put together (`Ops.Create128`) where it is an argument or a result, and for what stays a helper: a division, a conversion from or to
floating point, an intrinsic, an integer of another width. What comes from there is taken apart after it. libsodium's signatures and key
exchange run 0.5 to 0.6 of the instructions on Arm64 that they did, 1.41 to 1.49 of native code's.
There is no carry flag in CIL, so a sum of 128 bits is five instructions there and `adds` and `adc` are two. Most such sums are of four numbers
or more, the products of one digit, and what they carry can be found at once in the end. Beside the lower words themselves, each without its lowest
*k* bits is taken from 0, and the sum of the lower words without its lowest *k* bits is added to that. All that carried is missing in that sum, a
multiple of 2^(64 - *k*) here, while the bits that were left out come to less than one for each number: so the highest *k* bits are the number of
carries, negative. That is three instructions for each number, for a shift is part of a subtraction on Arm64. What one digit hands on to the
next does not count as one of the four: the digits wait for each other there, and with three products and such a carry the longer way through the sum
costs more than the fewer instructions save (Poly1305, 2% on the Apple M4).

LLVM has all products of such a function before the first sum, for its back end puts them in another order; the JIT keeps the order that it is
given, and 24 words of the 25 products went through memory. So a product that such a sum takes is put where it is first used. With both,
signatures and key exchange run 1.20 to 1.26 of native code's instructions on Arm64, in 0.90 to 0.92 of the time before on the Apple M4.

**An integer of more than 128 bits.** No C for WebAssembly or AArch64 has one (clang's `_BitInt` ends at 128 bits
there), but LLVM makes them of vectors: where `--lto` has inlined functions into each other, a part of a `<32 x i32>`
that is half of another becomes the vector as an `i1024`, shifted by 928 and cut to an `i64`, or one of the four
`i256` that the vector is as well (Zstandard at `-O3`). And it makes one of the upper half of a product of two numbers
of 128 bits, which code computes of four smaller products: an `i256` that is shifted by 128 (Rust's standard library,
to print a `u128`). Before its function is compiled (`FunctionLowering`), such an integer is taken apart into words of
64 bits, as an aggregate is into its leaves: a parameter, a load, a phi, a `select` and the bitwise operations are one
for each word. A bitcast takes the words out of the bits of a vector or puts them there; a shift is of whole words and
then of the bits that are left, by a count that is no constant in steps of 1, 2, 4 and so on words; an addition and a
comparison go from word to word (`WordArithmetic`, which an integer of 128 bits has as well); a product is computed as
by hand, each word by each, but for those that are known to be zero, as most of a constant are and the upper half of a
number that was made wider. The result is cut to a few words as a rule, and what computes the others is dropped. A
constant is its bytes (`ConstantBytes`). Divisions, conversions from and to floating point, a `switch` and the
intrinsics of such integers are reported as not compiled: nothing was seen to make them.

**A number of 128 bits.** CIL has no binary128 and .NET no type for it, so an `fp128` is its 128 bits and every
operation on it is a call of the runtime (`SoftFloat`). It is all of IEEE 754's arithmetic: the four operations, the
remainder, the square root, `fma`, the roundings to an integer, comparisons, and conversions to and from every other
number. The digits are in two integers of 64 bits with the first in the highest bit, and what is below them sets the
lowest bit, so that a result is rounded once, to the nearest. A sum takes ten nanoseconds and a quotient forty, where a
double takes one. Nothing is allocated, but for `fma` and the square root, which compute with integers of any length: they
are seldom used, and the time of the others was a hundred times this when all did so. musl has a
long double in every conversion of a double to digits and back (`printf`, `strtod`), so this decides how fast a program for
AArch64 writes and reads numbers; wasi-libc converts and prints doubles without one.

A format is a type (`IBinaryFormat`, with the numbers of its digits and its exponent's bits as static members) and the
arithmetic is generic in it, so the JIT and Native AOT compile it for each with those numbers as constants. That is also how it
is checked: the same code, given the format of a double, against the processor's own doubles; for 128 bits, against
integers of any length (`QuadArithmeticTests`) and libgcc's and glibc's (the conformance program `quad.c`). The target's back
end would call compiler-rt for the same operations; here nothing of compiler-rt is linked. The long doubles of other
targets and `bfloat` are not supported.

**A number of 16 bits.** CIL has no `half` and .NET's `Half` is a structure whose operators convert to `float` and back,
so Rilica does the same without it: a `half` is its 16 bits, and before a function is compiled every operation on one is
made an operation on floats between two conversions (`FunctionLowering.Halves.cs`). For one operation that is exact: a
float has more than twice the digits of a half, so a sum, a difference, a product, a quotient or a square root that is
rounded to a float and then to a half is what one rounding gives. `fma` and AArch64's steps for a root and a quotient
(`vrsqrts_f16`, `vrecps_f16`) need more digits than a float has and are computed as doubles. Each operation is rounded
by itself, as C asks for `_Float16` where the processor computes with halves; LLVM does the same for a processor that does not.
A conversion between a half and a float is .NET's for one number, which RyuJIT compiles without jumps. For vectors .NET
has none (`Vector128<Half>` is not a type that it computes with), so the runtime computes one with integers for all elements
at once (`Ops.Halves.cs`: some twenty instructions a vector); a NaN keeps its bits and becomes a quiet one, as AArch64's
`fcvt` has it. A double becomes a half with one rounding: in vectors, by a float that is rounded to odd. A function of
`<math.h>` is that for floats (`sinf` for `llvm.sin.f16`). For WebAssembly clang has halves in memory only (`__fp16`) and
converts their bits by intrinsics (`llvm.convert.from.fp16`), which are compiled as the same conversions.

**The functions of `<math.h>`.** What is exact is compiled to .NET's: `sqrt`, `fabs`, `fma`, the roundings,
`copysign`, the lesser and greater, `ldexp`, `lrint`, the conversions that saturate (`llvm.fptosi.sat`), a number's
kind (`llvm.is.fpclass`). `llvm.powi` multiplies in the order of compiler-rt's function, so that its last digit is
that one's. The functions that are not exact (`sin`, `exp`, `log`, `pow`, ...) are the program's own where it is
linked with a C library (The linker, above): the digits are then the library's, the same on every host and as a
WebAssembly runtime has them. Without a library they are .NET's `Math`, whose last digit is the host's. For a
number of 128 bits only the library's are there, and without it the intrinsic is reported as not compiled.

### Vectors

A vector of LLVM (`<4 x i32>`, a loop that clang vectorized, a type of `vector_size` in the source) is one value
of CIL: a `Vector128<T>`, `Vector256<T>` or `Vector512<T>` of `System.Runtime.Intrinsics`, and its operations are
calls of its operators and of the static methods of `Vector128`, `Vector256` and `Vector512`, which the JIT makes the
processor's instructions of where it has them and code of narrower ones or of scalars where it has not
(`FunctionCompiler.Vectors.cs`). Nothing is asked of the machine when a program is compiled, so one assembly runs
everywhere. The module's target does not matter either: clang makes such IR for WebAssembly with `-msimd128`, and
of more than 128 bits as well where the source has the types or the vectorizer is asked for a width.

| IR | CIL |
|---|---|
| Integers of 8, 16, 32 or 64 bits | The narrowest of the three that holds them all, of `byte`, `ushort`, `uint` or `ulong` |
| `float`, `double` | The same of `float` or `double` |
| Pointers | As integers of the pointer's width |
| `i1` (what a comparison makes) | Elements of all ones or of none, as wide as what was compared |
| More bits than the widest vector (`--widest-vector`, 256) | Several, of so many bits but for the last |
| `fp128`, and integers of any other width | Each element a value of its own |

- **A vector narrower than its container** (`<2 x i32>`, `<3 x float>`, `<4 x i8>`) is in the lower elements, and
  the others have no meaning: an operation by elements may leave anything there, and what looks at the whole
  (a reduction, the bits of a mask, a load or a store) looks at the vector's own elements only. A load reads the
  vector's bytes and no more, and a store writes those, in moves of the sizes that a processor has: 48 bytes are 32 and
  16, and 12 are 8 and 4. (They went through a local with a block copy before. The processor then waits for the pieces
  that were written to it before it can read them as one, which was most of the time of a loop over pixels.)
- **The elements have no sign**; an operation that has one (a comparison, a shift to the right, a division, a
  widening) sees the same bits as signed elements (`As`), which costs no instruction.
- **A vector of `i1`** has its elements as wide as those the comparison compared, since that is what
  `ConditionalSelect` and the processor want; `PlanMaskLanes` decides the width for each such value before any
  code (a comparison and a truncation by their operands; `and`, `or`, `xor`, a phi and a `select` by theirs), and
  where a mask is used at another width it is widened or narrowed with its sign. As an integer (`bitcast` to
  `i16`) it is `ExtractMostSignificantBits`. An element is all ones or all zeros, whatever its width: what counts,
  shifts, saturates or divides integers of one bit (`llvm.ctpop.v16i1`) is the logic that it comes to, not the operation
  of the elements, and a sum of all is whether the number of those that hold is odd.
- **Elements of any other width** come from C as well: clang reads a structure of three `uint16_t` as one `i48`, and a
  loop over such, a lookup of colours, has vectors of them, as one over `_BitInt(12)` has `<8 x i12>`. An operation of
  these is one for each element. The loop is no slower than without vectors where only some of its values are such, and
  half as slow again where all are (`_BitInt(7)`). Those of no whole bytes are not loaded or stored, which no C does.
- **Direct calls**: the arithmetic, the bitwise operations, shifts by one count, comparisons, `select`, the conversions
  between widths and between integers and floating point, the least and greatest, the saturating sums, `abs`, `sqrt`,
  the roundings, `fma`, the sums and the other reductions, the elements taken and put, and a `shufflevector` that is a
  splat, a part, a concatenation or a `Shuffle` of one or two vectors. A change of the container's width is `GetLower`,
  `GetUpper`, `ToVector256Unsafe` and the like. What has an operator is the operator: `Vector128.Add` and the others
  that do the same are ordinary methods that the JIT has to inline, and in a method with hundreds of them it stops at
  its limit and calls the rest, while it has the operators' code by itself.
- **A shuffle** is made for each 128 bits of its result, by what a processor has as one instruction where the places are
  such (`ShufflePlan`, `Ops.VectorShuffles.cs`): the elements of two vectors in turns (`punpckl`, `zip1`), every other
  one (`packuswb` of masked elements, `uzp1`), those of a transposition, a stretch out of two vectors behind each other
  (`palignr`, `ext`), halves (`shufps`), a choice by place. Any other is a `Vector128.Shuffle` by constant places of each
  128 bits that it has elements of, and their union. A shuffle of one vector whose halves
  would be taken in turns is that of the vector with itself (`Ops.VectorPermutes.cs`), and any other of two vectors one
  lookup on Arm64 (`tbl`). Before that `ShuffleCombining` makes one of several that follow each other. An intrinsic of
  `arm_neon.h` is often two or three in the IR (`vtrnq_s32`, `vcombine` of two `vget_low`), with bitcasts between them, and
  a truncation of a vector of 128 bits or less is a shuffle as well. It takes the shuffles behind each other for the bytes
  that they take, of two vectors at most, and leaves them where the one is no fewer instructions. The bits of a vector as a
  number that is made the first element of another are a shuffle too: newer versions of clang have vectors of one element
  (`int64x1_t`) so, and each had gone through a general register and back. The upper half of a vector counts for nothing
  where all that takes it widens its elements, since the instructions that do so take it from there (`uxtl2`, `uaddw2`):
  without that a stretch from a vector's middle over two vectors was made for it. A shuffle of vectors wider than 128
  bits is written in both ways, for all of it and for each 128 bits, with `Vector256.IsHardwareAccelerated` between them
  (`EmitByWidth`): the JIT knows the answer and compiles one of them. Where the processor has no such vectors, as Arm64
  has none, the runtime's `Vector256.Shuffle` is a loop over the elements.
- **Vectors of 64 bits that are stored side by side** are one store of 128 (`JoinedStores`, with addresses of the host). A
  load gets what a store wrote before it is in the cache, but from one store only on many processors of x64: a row of
  coefficients that was written in two halves and is read whole waits for both there (an Apple M4 does not wait, and runs an
  instruction less). The JIT makes a pair (`stp`) of two stores that follow each other, but
  here the second one's value was computed between the two. On Arm64 it is the pair of the two registers
  (`Ops.VectorStoreHalves`), and on x64 they are put together first.
- **What the IR says with wider elements** (`VectorIdioms`, `Ops.VectorProducts.cs`). The IR has no operation for the
  product of two vectors of 16 bits as one of 32: it is a `mul` of two that were widened, for which x64 takes two
  multiplications of 32 bits, ten cycles each. Such a product is found and made of those of 16 bits (`pmullw` and
  `pmulhw`, or `pmaddwd`; `smull` on Arm64), and so are the higher halves of products (`pmulhw`), the rounded ones of
  AArch64 (`vqdmulh`, `vqrdmulh`), and elements cut in half with saturation, which are a least, a greatest and a
  truncation in the IR (`packsswb`, `packuswb`, `sqxtun`). The products of the upper halves of two vectors take those
  halves where they are (`punpckh` of the same two products as for the lower ones; `smull2`). Two products that are added
  are one operation (`pmaddwd` of the operands in turns; `smull` and `smlal`), also with a number for rounding between
  them, or where the second is subtracted and has a constant whose sign can be changed. Half a sum, with one added before
  or not, is `pavgb` or `pavgw` (`urhadd`, `uhadd`).
- **What needs no more than 16 bits is computed in 16** (`NarrowComputations`, before the lowering). C computes with bytes
  and shorts in 32 bits, and clang keeps those where it does not see that fewer do: it asks which bits are known to be zero,
  and of a difference (`abs(left - right)`, the edges in an image) none are. Here it is known of each vector between which
  numbers its elements are, and how many of their lowest bits come out right in 16. A sum, a difference or a product has all
  16 right whatever is lost above them, so `(77 * r + 150 * g + 29 * b) >> 8` cut to a byte needs no range at all; a shift to the right has
  as many fewer as it shifts, unless the number was one of 16 bits; limits, comparisons and quotients need such numbers, with a
  sign or without one for both sides. The computation between the widening and the cut is changed as a whole, or left if
  something takes a vector of it in 32 bits. That is half the vectors, and `pmullw` for `pmulld`. Vectors of 128 bits or fewer
  are left, of which it would not be fewer.
- **Loops that add everything up** (`ElementSums`, before the lowering; `Ops.VectorSums.cs`). `sum += bytes[i]` is 16 sums of
  32 bits in the IR, one for each byte of a vector, which are added together after the loop: each byte is widened twice, and
  added in one of four vectors. Since all of them are added up in the end it is no matter which sum a byte is added to, so
  there is one vector of four sums, or of two of 64 bits, for each 16 bytes, and one instruction that adds them: `psadbw`,
  `udot` with ones, or `uadalp` of `uaddlp`. The absolute differences of bytes are summed by `psadbw` too, products of 16
  bits by `pmaddwd` or `smlal` and `smlal2`, products of bytes and squares of their differences by `udot`, `umlal` or
  `pmaddwd`, and shorts with a sign by `sadalp` or `pmaddwd`. What comes into the sum has to be of these kinds alone, and
  nothing else may look at one of the sums on the way. In 64 bits it is done where four of the numbers do not get out
  of 32. LLVM's back ends do the same (`X86PartialReduction`), and from version 22 on clang says in the loop that the place is no
  matter, for a processor that has `udot` (`llvm.vector.partial.reduce.add`), which is compiled in the same way.
- **What Arm64 has as one instruction and x64 has not** (`FusedOperations`, the last of the passes on vectors;
  `Ops.VectorFusions.cs`, `Ops.VectorNeon.cs`). Most of what a program compiled with `arm_neon.h` runs more than the
  same program in machine code were such steps: elements that are widened to be added, subtracted, multiplied or shifted
  (`uaddw`, `usubl2`, `umull`, `ushll`), a product or shifted elements that are added to something (`mla`, `smlal`,
  `usra`), shifted elements that are cut (`shrn`, `sqrshrun`), higher halves of products with a constant (`sqdmulh`),
  and what NEON has names for, which the lowering keeps now where it took it apart before (`shadd`, `uabd`, `uaddlp`,
  `addp`, `urshr`, `tbl` of two vectors). Each is a call of a helper that has the instruction for Arm64 and the same
  steps as before for any other processor, so nothing changes for x64: there the products of bytes and of 16 bits with
  their sums stay as `VectorIdioms` has found them. A constant that such a step widens is given in both widths, since
  the JIT does not compute it.
  Shifts by a count in a register, to the left or to the right as its sign says (`sshl`, `urshl`, `sqshl`), are among them
  too (`Ops.VectorSignedShifts.cs`). x64 shifts to one side, and leaves nothing of an element where the count is more than
  its bits: so it is two shifts, one of which leaves nothing, and no limits for the counts. It has a shift of all elements by
  one count for each size, which is taken where the counts are seen to be the same.
  (.NET 11.0.0 and 11.0.1 compile `AdvSimd.AddWideningLower` of two `Vector64` that `GetLower` makes as `uaddw` for `uaddl`. The
  helper widens the first by itself.)
- **What only NEON has** (`FusedOperations.OnArm.cs`, `ArmInstructions`, `FunctionCompiler.OnArm.cs`). A product by one element of a
  vector (`mla v0.8h, v1.8h, v2.h[3]`), a rounded shift that is added (`ursra`), a choice of bits (`bsl`), elements that are cut into
  the upper half of a register (`xtn2`, `addhn2`, `sqrshrun2`), `rev64`, `uzp1` and `ins`, or the shifts that saturate are
  two to twenty steps elsewhere, and too many different ones for a helper of each. For them the code asks where it stands which of
  the two it is:

  ```
  call AdvSimd.get_IsSupported; brtrue arm
  ...the steps, as for any other processor...; stloc result; br end
  arm: ...the operands...; call AdvSimd.ShiftRightLogicalRoundedAdd; stloc result
  end:
  ```

  The JIT and Native AOT know the answer and compile one of the two. In the IR it is an intrinsic of the compiler's own,
  `llvm.rilica.vector.arm.u.ShiftRightLogicalRoundedAdd`, with the operands of the method of .NET and, last, the value of the steps.
  The method is found by its name and the types of the operands in `System.Runtime.Intrinsics.Arm`, so there is no list of
  them. What only computes the steps stands behind the question too (`PlanSteps`): the JIT would drop most of it on Arm64 by
  itself, but no call that it does not inline. Each such place has three blocks, and the JIT optimizes no method with more than
  2,000, so a block of the program of which no parts can be made has a sixth as many of them at most, and computes the rest by the steps.
  Of the 3,512 functions of `arm_neon.h` that take and give vectors, each by itself, Arm64 runs 7,423 instructions for 14,204
  before, and 3,921 in machine code.
- **What is asked of all elements** (`Ops.VectorTests.cs`): whether each is other than zero, or has a bit in common with
  another's (`cmtst`), and the least and the greatest of them (`umaxv`), are one instruction on Arm64 as well.
- **Points of three or four elements** (`VectorGroups`, before the lowering, while the vectors are whole). A loop over an
  image reads 64 bytes and takes every fourth of them for each colour, in the IR a shuffle of the whole for each, and one
  that puts the colours together. LLVM has `ld4` and `st4` for AArch64 and finds the steps for x64. Here all colours are
  taken apart together, in steps that they share: what is left is read and stored in parts of 128 bits, whose elements
  go to other places, and then pairs and halves of two parts are joined (`ElementGroups`). Points that are read or written
  one at a time (`ld4` and `st4` of a lane, the pixels of a column) are numbers of 16 to 64 bits first (`PointLanes`).
  Where points are read or stored whole and for nothing else, that is one step (`Ops.VectorLoadPoints`,
  `Ops.VectorStorePoints`): Arm64 has `ld3`, `ld4`, `st3` and `st4`, for which the shuffles took three to four times as many
  instructions, and any other processor does the same shuffles as before. `VectorGroups` finds these in loops that clang
  has made vectors of, and the lowering uses them for the intrinsics of `arm_neon.h`, also for one point of three elements
  (`st3` of a lane, `Ops.VectorStorePoint`).
- **One element between a vector and memory** is moved without a register of numbers (`pinsrw`, `ld1` and `st1` of a
  lane) where nothing else takes it, and stays where it is loaded if a store follows. A number that is put into every
  element is not made a vector for that before.
- **A division by a constant**, the same for all elements of 8, 16 or 32 bits, is a product of which the higher half is
  kept (`VectorDivisions`, before the idioms), or a shift; a remainder is what is left of it. No processor divides vectors
  of integers. clang leaves that to its back ends, so its IR has the division: a mean of nine points is `udiv <8 x i16>`
  by 9.
- **Intrinsics that are two or three operations** are written as those before the lowering takes wide vectors apart
  (`VectorExpansions`), since the elements of one may be wider than those of the other. `lrint` and `lround` of vectors, which
  clang makes of a loop that calls them, are the rounding and then the conversion that saturates: a number that is too
  great for the integer gives the furthest one, and NaN gives 0, as AArch64's instructions do (C leaves it open). A
  comparison of three outcomes (`llvm.scmp`, `llvm.ucmp`, of `(a > b) - (a < b)`) is the difference of the two masks.
- **Elements cut to a half, a quarter or an eighth** out of a vector of more than 128 bits are a helper
  (`Ops.VectorCuts.cs`): one instruction with AVX-512, and the runtime's `Narrow` of the halves without.
- **Elements that become four or eight times as wide** and are more than one vector then (`zext <16 x i8> to <16 x i32>`)
  are widened in steps for all of them (`FunctionLowering.ComputeInSteps`): 16 bytes to two vectors of 16 bits, and each
  of those to two of 32. Each quarter by itself would take its bytes out of the vector and widen them twice. The upper half
  of 128 bits is widened where it is (`uxtl2`, `punpckhbw` with zeros), and no step makes a vector of more than 128 bits
  that the next would take apart, since x64 moves the upper half of 256 bits by an instruction of three cycles. Cutting
  goes in steps as well where 128 bits are the widest, and so does what a comparison of narrower elements gives.
- **A scalar as the first element** (a load of 4 or 8 bytes, `insertelement` into nothing) leaves zeros in the others
  (`CreateScalar`). They have no meaning, but Arm64 puts an element into a register by an instruction that waits for what
  the register had before.
- **The first element as an integer** is taken out by a helper (`Ops.VectorFirst`), which asks for x64's instruction by its name
  (`Sse2.ConvertToInt32`), and not by the runtime's `ToScalar` or `GetElement`. The JIT of .NET 10.0 for x64 compiles
  `Vector128.CreateScalarUnsafe(x).AsInt64().ToScalar()` of a `double` that is in a register to `mov rax, xmm0`, which is a move of
  another register: small vectors are read as floating point, so what a function without optimization copied from one variable
  to another was wrong. .NET 11 does not do that. `GetElement` by an index in a variable is that `ToScalar` where the JIT finds the
  index to be 0, so such an element is a shift of the whole of a small vector, taken out as an integer, and is read from
  memory (`Ops.VectorElement`) of a larger one. The index is kept within the vector: LLVM lets it be anything where the
  result is not used, and an exception would be seen.
- **By the processor's instructions, in the runtime** (`Ops.VectorElements.cs`): shifts whose counts differ by element,
  the counts of bits (`ctpop`, `ctlz`, `cttz`), their opposite order (`bitreverse`), and the nearest integer where a half goes away
  from zero (`round`). .NET has no operation on `Vector128<T>` for them, so a helper that
  is generic in the element takes the instructions of AVX2, AVX-512 or Arm64 where the machine has them, and computes
  the same by operations on the whole vector where it has not. An x64 processor without AVX2, which is what Native AOT
  compiles for unless it is told, shifts all elements by one count: 32 and 64 bits are shifted by the count of each
  element in turn, and the elements put together. Those of 16 bits are multiplied by powers of two, which a table of
  bytes has (`pshufb`). A shift by the width or more gives 0, or the sign (LLVM's result is then
  poison, and an operator of .NET's takes the count modulo).
- **A product and a sum that are rounded once** (`llvm.fma`, which `vfmaq_f32` of `arm_neon.h` is) are one instruction on Arm64
  and on an x64 processor with FMA. Native AOT compiles for x64 processors without it unless it is told
  (`IlcInstructionSet`), and does not ask when the program runs either: `Fma.IsSupported` is a constant there. .NET's
  method is a call of the C library for each element then, with the elements in memory on the way. So the runtime does it otherwise
  (`Ops.VectorProductsAndSums.cs`):
  - Vectors of floats are multiplied and added as doubles, which have all digits of the product. The sum is rounded twice so, to a double and
    to a float, which is another number only where the double is just between two floats. The digits that a float has not say so, and
    those few are left to the C library, as are results so near to zero that a float has fewer digits.
    A float alone goes there as well: the function of glibc asks the processor when it runs, and one call takes less time than the
    conversions and the tests of one.
  - Doubles whose factors are both floats, or integers of up to 24 bits, have all digits of the product too, so that an ordinary
    product and sum is the same number, and .NET's `MultiplyAddEstimate`, which does one or the other, is exact. The compiler finds them
    (`FloatsAsDoubles.cs`), also where a loop moves them from one vector to the next, as FLAC's autocorrelation does.
  - Other doubles go to the C library in registers.
- **By elements** (`FunctionLowering`): what no processor does with all of a vector at once is computed of one element after
  the other, each taken out of its vector, and the results are put into one. These are division and remainder by what is not such a
  constant, `frem`, integers of 64 bits that become floats (a way through a double would round twice), and the functions of the C
  library (`llvm.pow.v2f64`), which clang makes of a loop that calls them. A sum or a product of floating point
  (`llvm.vector.reduce.fadd`) is rounded after each element, in their order, so it is a chain of them as well; clang makes
  such of each loop that adds up. The runtime had loops for all of these before, which took the vectors by their addresses. An assembly that was
  compiled then still calls them (`Ops.Vectors.cs`), but no program is compiled so any more: a sum of four products was
  a call and a loop with a switch in it, some 40 instructions for 4.
- **A reduction of integers** (`llvm.vector.reduce.*`) of as many elements as are a power of two folds the vector's
  upper half onto its lower until one element is left; a sum is `Vector128.Sum`. The least and the greatest of floating
  point are found in the same way, by the runtime's operations on vectors, and of any other number of elements the last ones
  are taken one by one.
- **Where a vector is held** is as for other values: a local of its type, or the stack of CIL between the
  instruction that makes it and the one that uses it. A function may take and return vectors; one that is
  called by the host of Rulidot may not (its description of a signature has no such type).
- **The first truth value that holds** (`llvm.experimental.cttz.elts`, which LLVM 22's vectorizer makes of a loop that
  ends at an element it looks for, and `--lto` runs that one whichever clang compiled the program) is the number of
  trailing zeros of the mask as an integer.

- **A vector of more bits than the widest that the program is compiled for** (`<16 x i64>`, which the vectorizer makes of a loop over bytes with indices of 64
  bits at a width of 16, and `<64 x i64>` where it takes 64 bytes at once) is taken apart before its function is
  compiled (`FunctionLowering`), so that nothing after knows of it. It is there as the leaves of an aggregate are: for
  a parameter, a result, a load, a store, a phi and a `select` as a whole there is one for each 256 bits. What computes
  each element from the same element of its operands is done in stretches of as many elements as the widest of them has
  in 256 bits: `zext <32 x i8> to <32 x i64>` is eight times one of 4 elements, each of a part of the one vector that
  the bytes are, and the `trunc` back puts eight parts together. A comparison of wide vectors makes its truth values in
  the same stretches, and they stay so for a `select` of vectors as wide, for `and`, `or` and `xor` of them, for their
  bits as an integer and for a reduction; one vector is made of them only where something else wants it. A shuffle
  takes, for each 256 bits of its result, what it names of two operands' parts at a time. A reduction combines the parts
  element by element and then reduces one, but for sums of floating point in order. An element at an index that is no
  constant is looked up in each part and chosen. A function without such a vector is not touched.

- **The widest vector** is an option (`--widest-vector`, `CompilerOptions.WidestVector`): 128, 256 or 512 bits. The IR's
  own widths say little about the machine. clang makes vectors of AArch64's 128 bits, and wider ones appear where a loop
  widens its elements (`<16 x i8>` to `<16 x i32>`), as several registers to its back end. The runtime computes an
  operation of a width that the processor has not by a call for each, with the vectors in memory, and that is several
  times slower than narrower vectors would be. So the width that is best is the processor's own:

  | The assembly runs | |
  |---|---|
  | Under the JIT on x64 | 256, the default. A processor without AVX-512 calls methods for 512 bits: 256 take 0.89 times as long there over the paths of `image`, and 0.96 over those of `vector` ([programs-benchmark.md](programs-benchmark.md)). One with AVX-512 gains by 512 in sums of bytes and loses in shuffles and products: 512 take 0.98 and 1.09 times as long over those paths. 128 take 1.05 to 1.16 times as long |
  | Compiled ahead (Native AOT) on x64 | 128, since there are no more unless the SDK is told so (`IlcInstructionSet`): 0.76 times as long as 512 over the paths of `image`, 0.92 over those of libwebp |
  | On Arm64 | 128, which is what that has |

Not compiled, and reported as such: the masked loads, stores and gathers (`llvm.masked.*`), a vector of `i1` that is
loaded, stored or made of an integer, vectors of elements of other widths (`<4 x i24>`), those whose
length is the processor's (`<vscale x 4 x i32>`, of SVE), and of more bits than the widest what the intrinsics do that are
not by elements (`llvm.vector.splice`, `llvm.sadd.with.overflow`). Of a vector whose length is the processor's LLVM can say
no size, and ends the process that asks for one: the reader finds such types by their kind, before it asks
(`UnsupportedType.IsScalable`).

What is known and not done:

- **The width is one for the assembly**, and it is chosen when the program is compiled, not where it runs.
- **A load of every fourth byte** (a loop over pixels of four bytes) is taken apart by clang's vectorizer for
  WebAssembly into sixteen loads of a byte with their addresses out of a vector of indices, which is slower than
  the loop of scalars, on Wasmtime and on Node.js too ([programs-benchmark.md](programs-benchmark.md)).
- **`tbl` of three or four vectors and `addhn`** as the instructions of Arm64, and `ld3` of a lane.
- **An address that a loop steps** (`p += 3`) in place of one that is computed from the counter at each turn: LLVM's back
  end does that after the IR, and the JIT only where the counter is scaled by a constant and nothing else.

### Memory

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
See [Zstandard level 9](native-aot-comparison.md#zstandard-level-9-and-prefetch) for the measurements.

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
bytes there are is the runtime's ([The library](#the-host-of-linux-system-calls-rilicalinuxsyscalls)). The bytes of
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
as it is: the JIT fills by a loop that only writes. What it gained in a kernel is in [kernel.md](kernel.md), Speed.

### Addresses of the host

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
`Rilica.LinuxSyscalls.LibraryStart` is such a type, for a library with musl ([below](#the-host-of-linux-system-calls-rilicalinuxsyscalls)).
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
first time that it does ([below](#musl-for-linux-on-aarch64-engmusl)); a function that needs nothing of it (`strlen`)
costs no more than in a program without the library. musl's locks are real ones, so `malloc`, a `FILE`,
`pthread_mutex_lock` and `pthread_once` are for several threads what POSIX has them be, and a library that is made for
several threads (SQLite as it is configured by default, a zlib stream for each) is used as it is from .NET's. A call of
an export costs what it does without a C library, 0.4 to 2 ns on a Xeon of 2.1 GHz, and what the function then does
costs what it does natively: an uncontended lock of a mutex and its unlock 16 ns, `malloc` and `free` between 180 and
200 (musl's own, for the host's processor: 16 and 200). musl's `malloc` has one lock for all threads, and is the slower
the more of them allocate; a library can have .NET's instead ([below](#a-malloc-that-is-nets)).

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
  runs](#a-program-that-an-application-runs) is none of these: its state is an object for each thread.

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

### Pointers to functions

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

### Threads that the program starts

A thread that C code starts is one of .NET's (`System.Threading.Thread`), and runs the program's methods as any thread
of the caller's does. There is nothing between: a mutex of musl's is a word in memory and a futex of the host's,
whichever threads contend for it. This is for programs whose pointers are addresses of the host. One with a memory of
its own has its stack pointer and its thread-local variables in one place, so its `pthread_create` answers `EAGAIN`,
and the compiler [warns of the call](#calls-that-cannot-work). [A program inside of an
application](#a-program-inside-of-an-application) has threads as well, which end in a way of their own.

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
[signals](#signals). One that waits in a read or for a connection ends when that is over, and a loop that does neither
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

**Cancelling a thread** (`pthread_cancel`) is musl's own: a [signal](#signals) (`SIGCANCEL`) to that thread, which ends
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
is scheduled is [the system's matter](#the-host-of-linux-system-calls-rilicalinuxsyscalls). It has a mask of
[signals](#signals), which is that of the thread that started it.

**What it costs**, on a Xeon of 2.1 GHz with four processors, against the same C with glibc natively: to start a
thread and join it 200 µs (45), to lock a mutex and unlock it 19 to 24 ns (16), and 235 with four threads that all
want it (58), to wake another thread by a condition and be woken 15 µs (11), to ask for the time 52 ns, and 62 with
four threads (27 and 30).

CPython's tests of `threading`, `queue` and thread-local data give what they give natively, but for those that call
`fork` or `setrlimit`. So do FFmpeg's command with its threads, llama.cpp, Valkey with four threads for its
connections, and libuv's thread pool.

### Callbacks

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

### Pointers to exported functions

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

### The width of a pointer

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
([kernel.md](kernel.md), Counted). The pointers are as wide as before, in the data and in the registers: the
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
fewer cycles, which is as much as the cycles can tell ([kernel.md](kernel.md), Counted).

### The stack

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
- **A function that is several methods** ([below](#a-function-as-several-methods)) has the frame in the method that is
  called, and its parts are given the address.
- **A variable of a size known only at run time** takes its bytes from a region that `localloc` gave, from its end
  downwards. `llvm.stacksave` is how far that has gone and `llvm.stackrestore` goes back there, so an array in a loop
  has the same bytes in every round, where a `localloc` for each would use the stack up. Where the region has not enough
  left a new one is begun, at least twice as large. Going back to a place in one before it means that nothing in the new
  one is in use any more, since it was begun after that place was noted.
- **Inlining.** A caller has the frame of what is inlined into it for as long as it runs, and one that calls itself has
  it each time. So a function with a frame of more than 1 KiB (`InliningOptions.Frame`) is not inlined, and one that
  comes to more with what is inlined into it is left to the JIT.

### Calls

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

#### Calls that must be tail calls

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
  of it ([Calls that cannot work](#calls-that-cannot-work)), since C can come to it with nothing wrong in the source: for
  AArch64 clang 22 passes a structure of more than 16 bytes as the address of a copy in the caller's frame, also in
  such a call, and native code reads what is left of it as well.

clang ignores the attribute for WebAssembly without `-mtail-call`.

CPython 3.14 for AArch64 takes half the time with its interpreter of tail calls for a script of loops, calls and objects,
against the interpreter that is one function (0.8 s for 1.7, with addresses of the host).

#### Going back to a place: `setjmp` and `longjmp`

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
- **Such a function is one method**, inlined nowhere, and has no [parts](#a-function-as-several-methods): its frame is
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

#### Exceptions of the program's language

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
  memory across the call, and a method with a `try` is not inlined unless it is asked for ([Inlining](#inlining)).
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
  [reported](#what-is-not-compiled) for these targets.
- **An unwinder that finds more**: `_Unwind_Backtrace` sees no frames, and `_Unwind_ForcedUnwind` (by which glibc ends a
  thread) fails. `_Unwind_RaiseException` does not come back where nobody takes the exception, so a runtime that does something
  else than to end the program then does not get to it. musl, libc++abi and Rust's `std` need none of this.
- **Landing pads in machine code.** An exception passes a function that an object of machine code has. One in which it would
  destroy something is refused with its object: compilers put the address of its personality in a group of which a program has
  one (COMDAT), which is an [error](support-status.md#objects-of-other-compilers).

### Aggregates, and the calling convention of AArch64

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
[translated from its machine code](#assembly-in-c).
clang vectorizes for AArch64 by itself, also to vectors of more bits than a processor has ([Vectors](#vectors)), and no option is
needed for that. `-march=armv8-a+nosimd` has it make none. The results are the same, and so is the time of a library
that computes little by loops, while loops of arithmetic take several times as long without
([programs-benchmark.md](programs-benchmark.md)). A plain `char` is unsigned, as everywhere on AArch64.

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
well](#the-processor-that-a-program-finds). (`vcvth_n_f16_s32`, `vcvth_n_s64_f16` and the others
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

zlib's times by the length of the data are in [programs-benchmark.md](programs-benchmark.md) (The CRC of zlib).

**The instructions of threads** are compiled as assembly and as what clang has for them (`arm_acle.h`,
`__builtin_thread_pointer`). A template has one of them and no operand but the result of `mrs`; any other is reported.

| Instruction | What it is here |
|---|---|
| `yield`, `wfe`, `isb` | `Ops.Pause`: `yield` on Arm64, `pause` on x64, elsewhere nothing |
| `sev`, `sevl`, the other hints of `arm_acle.h` | No instruction |
| `dmb`, `dsb`, of any kind | The full barrier, as `fence seq_cst` ([Atomic operations](#atomic-operations)) |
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

### Inlining

The JIT inlines next to none of a program's functions into each other by itself. In a kernel it inlined at 6% of the
places where one function calls another, 1% of the calls made: it takes a method of up to 100 bytes of CIL if its
estimate finds that worth it, and an access of memory alone is a dozen bytes here. Five in six calls go to a
function that is too large for it, and most of the rest to one it finds not worth it (`mutex_lock`, 66 bytes).
The C compiler has inlined what it could see, which is a file at a time; what is left is what a linker's
whole-program pass would do, and what Binaryen does for a WebAssembly kernel. (`--lto` is such a pass, by LLVM,
and makes other code of the functions as well: Link-time optimization. The methods say the same of what it leaves,
and the two add up.)

So the methods say (`InliningPlan`, `CompilerOptions.Inlining`, off with `--no-inlining`):

| | The method | |
|---|---|---|
| A function the IR says not to inline (`noinline`) or says seldom runs (`cold`), or that [must make a tail call](#calls-that-must-be-tail-calls) | `NoInlining` | The JIT would inline the smallest of them by itself, and what it inlines counts against what else it can |
| A function of up to 100 bytes of CIL, that stays under 300 with what is inlined into it | `AggressiveInlining` | Wherever it is called |
| A function of up to 1,000 bytes with one call, that nothing points to and the host does not call, and stays under 3,000 | `AggressiveInlining` | No second copy of it is made |
| Any other | | The JIT chooses, as before |

A function that calls itself, directly or through others, is left to the JIT. The sizes are those of the CIL,
which is what the JIT goes by, so the plan is made once every body is compiled.

**The JIT's limits** are what the plan keeps away from, since a method that is told to be inlined is inlined until
one of them stops the JIT:

- A method with more than 32 locals is not inlined at all (33 were refused, and the same is taken to hold for
  parameters), so it is not asked for.
- A method that the JIT compiles may come to nine tenths of the locals that the JIT tracks (1,024 of them, so
  922: `lvaHaveManyLocals(0.9f)` where it inlines a call), counting what it inlines: the locals of each method
  inlined, temporaries for its arguments, and the temporaries the JIT makes for itself. Past that it inlines
  *nothing* more into that method, the runtime's helpers included, so what a helper does becomes a call (a
  `select` and the least or greatest of two are not helpers for that reason: One of two values). This is the
  limit that was reached; the time the JIT allows itself for inlining ("inline exceeds budget") never was.

What a method comes to is estimated as the JIT's events showed it (`MethodJitInliningFailed` with its reason, in a
run with `DOTNET_EventPipeConfig=Microsoft-Windows-DotNETRuntime:0x1010:5`): its own locals and parameters, 3 for
each helper it inlines, four tenths of the locals and parameters of each function inlined. The JIT stopped at 540
to 620 by that estimate, which has none of the JIT's own temporaries in it. A method is kept under 400
(`InliningOptions.RootLocals`): where it would come to more, the functions with one call that take most are left
out of it, which changes nothing anywhere else. A small function with several callers is not given up for one of
them; a method that stays over is named in a warning (in a kernel, one or two of some 23,000, of a Bluetooth
protocol).

With this, in a kernel: 5,058 functions are to be inlined and 1,234 never; the JIT inlines at 4,963 places instead
of 948 in the same run, stops for its count of locals nowhere new, and the code it makes for the methods that run
is 12% larger. Larger sizes (200 and 2,000 bytes) were measured and gained nothing more: the code was 55% larger,
the limit was reached in the paths of `fork` and `ioctl`, helpers included; with 400 bytes the machine (16 GB) went
down while the Native AOT compiler generated code.

What the methods say is part of what an assembly for Rulidot's host is identified by (the hash of its code): code
that a host compiled ahead of time for one must not be taken for the other's.

A function that the JIT inlines has no frame of its own in a stack trace, as a method of .NET that it inlines has
none: the frame is its caller's, at the line of the call (The lines of the source). `--no-inlining` keeps the
frames that the functions have by themselves.

### Register globals

A variable of the program's state that is no part of its memory: the stack pointer, `current`, a CPU's interrupt
flags. They are static fields of `State`. The program names them in three ways, all found before code is
generated: module-level assembly (`.globaltype current, i64`), inline assembly (`global.get current`,
`global.set current`: what `arch/wasm` has), and calls of `rilica.global.get.NAME` and `rilica.global.set.NAME`.
Other inline assembly that the compiler knows is the empty templates of C and a few instructions
[of AArch64](#aggregates-and-the-calling-convention-of-aarch64). The rest is translated from its machine code for AArch64
([Assembly in C](#assembly-in-c)) and an error for WebAssembly. An empty template is a
barrier, or hides values from the optimizer: each output, a result or in memory, has the value of the input that is tied
to it, wherever that is among the operands. An output without one has no value that anything says, and is an error.
Comments are taken out first, and a `;` is the end of a line, as for LLVM's assembler (`InlineAsm.Statements`), so a
template that only says what it is for (`"# forget that %0 is const"`) is an empty one.

### Atomic operations

`CompilerOptions.Atomics` says whether several threads run the program at once; a program with addresses of the host
whose exports hold no lock is compiled as if it did. When they do not (a kernel for one CPU, whose tasks take turns), an
atomic operation is the plain one and a fence is nothing, as LLVM's back end makes them for a WebAssembly module without
atomics. When they do, they are `Interlocked` operations through the runtime's helpers, and a fence is the barrier of
its ordering:

| | | In a function of a few accesses and a return (x64) |
|---|---|---|
| `fence seq_cst` | An atomic operation that changes nothing, on a word of the state (`Ops.FullBarrier`): each instance has its own | 5 ns |
| `fence acquire`, `release`, `acq_rel` | `Volatile.ReadBarrier()`, `WriteBarrier()` or both: loads stay before it, stores after it | nothing: the processor orders them so itself |

An atomic load is a volatile one of CIL. One whose value nothing uses is there for its order alone (a program that has read
a number without an order reads it once more with one, in place of a fence), and the JIT does not keep that: on Arm64 it makes
the plain `ldr wzr` of it, and not `ldapr`. So a load with an order whose value is dropped has the barrier of `fence acquire`
after it (`StoreResult`).

**More than 8 bytes** (`_Atomic __int128`, a structure of a pointer and a counter, `_Atomic long double`) are not compiled where
several threads run the program: .NET 10 and 11 have nothing that reads, writes or changes so many in one step, and a load in two
halves can be half of what one thread wrote and half of what another did. A lock of the runtime's would not do either. Programs read or
change one half of such a value alone, with a counter beside a pointer for instance, and another library in the process may have
the value as well: none of them would ask for the lock, and nothing would say so. For one thread a load and a store are those of
any number. And a load or a store in a function that nothing calls, exports or has the address of is no error: Rust's library has
a function that prints an atomic number of 128 bits, in an object that every program takes others from. Such a function ends the
program in place of the access, should it be run after all.

The same goes for machine code, whose `ldxp` and `casp` are refused. But clang writes a load of `_Atomic __int128` as `ldp` for
processors from Armv8.4 on (`-march=armv8.4-a`), where one of 16 aligned bytes is one access. That is the instruction for any two
registers, so nothing tells it from others, and it is two accesses here. Such an object has to be compiled for an older
processor, or to bitcode, to be refused.

`Interlocked.MemoryBarrier()` is not used for the first: its operation is on the top of the thread's stack, where
the return address is, and measured 10 ns there.

A full barrier is also written as an atomic operation that changes nothing on a variable of the function's own
(`atomicrmw or ptr %word, i32 0`), where no instruction says one, and a kernel whose WebAssembly toolchain drops
fences writes all its barriers so (Rulidot's patch `0012`). Such a word, which is otherwise only stored to, is
recognized (`FindBarrierWords`): the operation is compiled as the full barrier above, or as nothing for one thread,
and the word is no variable, so that a function with no other needs no frame for it.

An operation that `Interlocked` has no method for is a loop of compare and exchange in the runtime (`AtomicReadModifyWrite`):
`nand`, minimum and maximum, one of 1 or 2 bytes, and those of floating point (`atomic_fetch_add` of a `double`, OpenMP's
`atomic`). The loop compares the bits of such a number. As a number NaN is not equal to itself, and the loop would not end.

For one thread a `cmpxchg` is a load, a comparison that jumps, and a store on the way where they were equal (A
branch on a comparison, below).

### Where values are held

A method should have few locals: the JIT tracks a limited number and optimizes the rest poorly.

- **On the stack.** A value used once, by an instruction of its own block, is computed where it is used, unless
  something between the two could change it: a load does not move across a write, a call not across a read or a
  write, a barrier lets nothing across. It goes a hundred values deep at most, and the next one has a local (`MaxDepth`):
  the compiler goes as deep into its own stack, and ten thousand numbers added one after the other used that up.
- **Nowhere.** An instruction that nothing uses and that only computes a value is not emitted, nor is what is computed in
  its place. That must not be a call, a volatile load or an atomic one, which are there for more than their value: it stays
  where it is, and its value is dropped. The same goes for the few operands that an instruction has no use for (`LeavesOut`):
  the condition of a branch whose two ways are one, an index of elements that have no size. Optimized IR has next to none
  of them. Clang's `-O0` has many: `(void)!write(…)` is a comparison that nothing uses.
- **At each use.** The IR has a value once, where every use can take it from, and that may be far from some. With addresses
  of the host four kinds are computed again at each use instead (`ValuesAtUses`): a comparison, the lower 32 bits of a
  number, a pointer as a number of 64 bits or such a number as a pointer, and a pointer and a constant. None of them costs more there
  than a copy: a jump compares by itself, half a register is there with the whole, a pointer is the number, and the last is one
  `lea`. (A pointer and its number are one value in two registers where both are held. Where the pointer is needed no more its number
  stays the value: LZ4's best compression ran 3% more instructions with the pointer held for it.) Between its place and its uses
  each took a register, or went to the stack and back where the JIT had none left. LLVM's back ends do the same before they allocate
  registers (CodeGenPrepare). A value that is called stays, and so does a pointer that an index is added to, as the start of a table
  in a structure is: AArch64 has no address of a pointer, an index and a constant, and one load of LZ4's tables had become
  four instructions. It is computed at each use all the same in a loop that calls often and holds more than the ten registers that a
  call keeps, if the structure's pointer is held there for something else or for several of its tables: it would be loaded from the stack, by one instruction too,
  and the loop's variables lay there because of it. The two functions of libjpeg-turbo that code numbers arithmetically run 0.85 of the instructions so. What several phis take from one block is computed there once. bzip2 runs a ninth fewer instructions to
  compress, Zstandard and SQLite 2 to 6%, zlib as many. In a memory of the program's own it is not done: an address that
  several accesses are near of is masked once for all of them there.
- **In each access.** The address of an element (`&p[i]`) that is loaded and stored, as `count[symbol]++` does, is made there
  too, by the same class, as CodeGenPrepare does: a load has the pointer and the index in it (`ldr w5, [x0, x3, lsl #2]`), and
  the address held for both is an instruction more. The index is held in the place of the address, and the pointer longer. So
  the element has to be of the access's size, the pointer needed there for something else, and the block entered with no more
  numbers and pointers than there are registers for (`MostHeld`): LZ4's best compression ran 3% more instructions with 35 to
  42 of them. On Arm64 progressive JPEG runs 3.2% fewer to decode, Zstandard and Brotli 1 to 2%, OpenJPEG 1.2%; Zstandard's
  loop that counts bytes takes 0.86 of them.
- **Before the loop.** The address of a table of the program that a loop looks numbers up in (`TablesBeforeLoops`, with addresses of the
  host): `crc_table[k][byte]` is at a constant distance from where the program's data begins, which a method has in a register. x64
  loads `[data + 4 * index + distance]`. Arm64 has no such address and adds the distance first, which the JIT does not take out of the
  loop, since it puts the distance behind the index (`fgMorphSmpOp`). So the address is a value that is computed at the end of the last
  block that every way into the loop leads through, on Arm64 alone: elsewhere it would only take a register. One assembly is for all
  processors, so the code of each look-up has both, the held address times `AdvSimd.IsSupported` and the computed one times its
  opposite. The JIT knows the question's answer as it reads the code, and leaves the product with 0 out. That is done while the blocks
  of the loop are entered with at most 26 numbers and pointers, these addresses among them (with 29 xz ran 4% more instructions), and
  those with calls with at most 10, if the loop calls often. On an Apple M4 zlib's CRC-32 takes 0.76 of the time, xz's 0.89, and WebP's
  encoder 0.99; LAME runs 1 to 5% fewer instructions. The machine code for x64 is the same as without it but for a few methods.
  Where the JIT does not optimize (tier 0, and methods past its limits), both products are computed at each look-up.
- **In the branch that uses it.** What only one way behind a jump uses is computed on that way (`ValuesInBranches`, with
  addresses of the host): the last block that all its uses are behind, unless that is in a loop that the value is not in, or
  one that every way leads through. The optimizer computes ahead what is cheap, to join two conditions or for both ways, and
  LLVM's back ends put it where it is needed (MachineSink), which the JIT does not. What a loop computes for behind it leaves
  the loop. A load goes over one jump if nothing is written behind it in its block. LZ4 runs 2.8% fewer instructions on Arm64
  and Zstandard 1.7%: they look at several places for a match, and find none in most of them. What a value is computed from is
  held longer for it, and to leave it where that takes more registers was no better.
- **Not at all.** What a load gives is a number of the code where its address is that of a variable that is never written
  (`constant`) and an offset that is known (`ConstantsInPlace`). LLVM does so within a file, but the coefficients of a C
  library's `pow`, `exp` and `log` are in files of their own; here the whole program is known. The JIT has such a number in
  one instruction, or as an operand of one, while Arm64 makes the variable's address first. Integers that take more than two
  instructions there are loaded as before, and so are addresses, which are known only when the program is loaded, what is not
  a number (its bits need not stay), and variables with a section of their own. On Arm64 musl's `pow` runs 6 to
  11% fewer instructions, and its `exp` 12%.
- **An index that leads to the next.** A loop that goes from element to element by what it finds, as zlib's search for a
  match does (`cur = prev[cur & mask]`), waits for each load before the next. Arm64 extends an index of 32 bits and
  multiplies it by the element's size in the instruction that loads. The JIT has that where the index is the second operand
  of the addition, but it computes the operand first that takes more registers, and swaps the two for it: `cur & mask` took
  an instruction of its own, `ubfiz`, that every turn waited for. An index that is a local is not swapped. So it is stored
  in the local that the load is about to write (`TryEmitElementAddress`), whose old value was what it is computed of. The JIT
  would put it back in its place where the next statement is the only one that uses it, so there is one more between the two
  that leaves no code: `conv.ovf.u8.un; pop`, a conversion from 32 to 64 bits, which cannot overflow. It is done with
  addresses of the host, where the local that is read and the one that is written are the same. Elsewhere it saved an
  instruction that nothing waited for, and took another on x64.
- **A product of a loop's counter.** What an innermost loop computes at each turn as a multiple of its counter (`&p[i * 3]`, a
  field of `a[i]` where an element has 24 bytes) is a variable of the loop that goes up by that much instead
  (`SteppedProducts`), as LLVM's back ends have it (loop strength reduction). An index times 1, 2, 4 or 8 is part of the
  instruction that loads, and times another power of two a shift, but any other factor is a product, for which a processor
  has two or three places and takes three cycles. The JIT does the same where all that is computed of a counter goes by one
  step (`StrengthReductionContext`), and not where a loop reads the points of a row and writes those of a column. A variable
  takes a register for the whole loop. Doing it for every address, as `opt`'s `loop-reduce` does before Rilica sees the
  bitcode, had SQLite and libwebp take longer on an Apple M4. So it is for products alone, at most four in a loop, and not
  where the loop calls a function or where more than 16 instructions would be computed before it (what several products take is
  computed there once). With addresses of the host only: in a memory of the program's own each access masks its address anew.
- **A product without its lower bits.** Code for speech and sound multiplies fixed-point numbers, `(int)(((long)a * b) >> 16)`, in filters where each product
  waits for the one before. Arm64 widens and multiplies in one instruction (`smull`), and the JIT uses it where both are widened in the product. The
  widening of a factor that is the same all through a loop it takes out of the loop, and nothing in CIL keeps it from that: a widening, a product
  of 64 bits and a shift were left. With `a` taken 31 bits higher and `b` the 33 less those that are cut off, what is asked for is the upper half of the product of 128 bits
  (`CutProducts`, `Ops.MultiplyAndCut`): `sbfiz; smulh`. `b` is prepared once, where it is computed. Opus runs 0.984 of the instructions for speech,
  and on an Apple M4 its encoder takes 5% less time. On other processors the helper is the product and the shift, as before.
- **The order of a sum.** Numbers that are all added, or combined by `xor`, `|` or `&`, may be so in any order, and the program has them in the
  order of its source: a checksum that looks its next value up in eight tables (xz's CRC-32) begins with the four entries that are found by the value
  before. Of that a processor waits in each turn of the loop, while it has the other four long before, and then it has all eight still to combine. So
  what comes late is put last (`LateNumbersLast`): one chain in the order in which the numbers are there. LLVM does that in its back ends
  (`MachineCombiner`), the JIT keeps the order that it is given. When a number is there is estimated by going through each loop four times
  with a processor's usual times: what each turn hands on to the next is later each time by as much as a turn takes, and an address that moves on
  hardly so. A sum stays as it is where another order gains no cycle. It stays a chain, for the JIT makes one of a tree in any case (`fgMoveOpsLeft`);
  constants stay last, where the JIT puts them too; and the first is a number that is neither a product nor shifted, if there is one, for those are part of the
  instruction that adds them on Arm64.
- **Some bits of a number at another place.** LLVM shifts first and cuts then: `(x << 1) & 0x1fffffffe` is twice the lower half of `x`. The JIT has one
  instruction of Arm64 for the two (`ubfiz`) only where the number is cut first, by a conversion. So a cut to 8, 16 or 32 bits is one here, before the
  shift (`EmitCutAndShift`): Argon2 runs 0.91 of the instructions. An index that is a part of a number, `table[(x >> 8) & 0xff]`, is
  taken to where the size of an entry puts it by one shift and one mask (`EmitScaledBits`), where the JIT cuts, extends and shifts it. That is so
  for entries of more than 8 bytes, as the variables of an interpreter are, and for smaller ones where the address has a constant as well, as in the second of
  several tables: without one the shift is a part of the access. The lowest bits of a number stay as they are there, since x64 has
  the shift and the constant in the access, and would have an instruction more.
- **A choice in a loop.** Processors have an instruction that takes one of two values (`csel`, `cmov`). The JIT makes it of a
  jump over an assignment, but not where a way leads back to that (`optIfConversion` leaves out the blocks that reach
  themselves), so each `select` of a loop was a jump, which is often predicted wrongly where data decides. A jump that
  is costs as much as fifty instructions. With addresses of the host some choices are computed instead (`ChoicesWithoutJumps`):
  the other value, and what the one is more, kept or cleared by a mask, `b + ((a - b) & mask)`. For two numbers of up to 32
  bits the mask is the sign of what they are apart in 64 bits. It is two or three instructions more than a jump that is
  predicted well, as most are, so it is for the kinds that are cheap this way and that programs decide by data: the amount of
  a number (`llvm.abs`), a value or 0, one of two constants, and of two pointers of which a loop around does not change one,
  as a compressor has them that looks for a match in one of the two halves of its window. What the
  two are apart is computed before a loop that changes neither, and otherwise where one is chosen. Where only a place in what the
  chosen one leads to is taken, that place in the other is computed beside the choice, and what is kept or cleared is added to it. The least and the greatest
  of two numbers stay jumps: with 65535 it had LZ4's best compression run 1.7% longer. So do two pointers that both change,
  which took 0.8% there.
- **The end of a loop.** LLVM's loops have one end, where the counter is stepped and compared, and each `continue` goes there. A C compiler places it
  in front of the loop's start, so that a turn takes one jump: to the end or back to the start. The JIT takes a condition for true half of the time
  and places blocks by that (`ThreeOptLayout`). Then the end follows one of the ways to it, and each of the others takes two jumps, to the end and
  from there to the start. That was four times as often as natively, and an Apple M4 starts no more than one jump that is taken in a cycle.
  Likelihoods cannot be told in CIL. With addresses of the host a way that always leads to the end has a copy of it (`EndsOfLoops`), of at most four
  instructions and the jump, unless the end is the start of a loop within that one. The conditions share what is left, and the JIT places that before
  the start, for no way is left that it would have to follow. It does not where the way back needs a block of its own, for a value that has to be
  loaded into its register. So the loops are chosen: a way has to be taken about as often as the likeliest condition (`BlockFrequencies`), or half of
  what the other conditions gain has to make up for it in a loop that is entered with no more than 24 numbers and pointers. A copy for every loop had
  Brotli's search for a match take 1.3 times the jumps, and in LZ4's best compression, which holds 42 values and more, other values were in registers
  then, and 5% more instructions ran: a loop that is entered with more than 36 stays as it is, unless no condition leads to its end. Then nothing is weighed:
  each way but one has a copy, and a jump less. The copy keeps the phis of the end, of one value each: they are stored before its condition then, not on
  the way back.
- **Shared locals.** Values whose lifetimes do not overlap share a local. A lifetime is one stretch of the
  function's code, found by liveness over the blocks; locals are given out in one pass. A value is followed from the blocks that
  read it back to the one that defines it, and what is kept is the stretches of blocks that are entered with it (`Liveness`): most values
  of a long function are gone after a block or two, and those that stay are in thousands of blocks one after another. A function of
  32,000 branches takes 5 seconds so, and took 3 minutes with a bit for each value in each block. A value with a gap at each of
  thousands of early returns has bits all the same.
- **A local for each value** instead, with addresses of the host. A local that several values share is written at several
  places, and the JIT treats it as one thing: it has one weight, whichever value is in it, and where the JIT takes its
  register away it stores it, also in a loop that only reads it. What is written at one place it stores there, once, if it
  has no register for it all the time (`lvSingleDefRegCandidate` in `lsra.cpp`), and takes the register away for nothing
  after that. A phi and its values (below) are one value to this. Programs run up to 1.6% fewer instructions on Arm64, and
  on an Apple M4 libwebp's lossless decoder takes 9% less time and Zstandard's decompression 3 to 4%. More locals than the
  JIT has room for are worse than shared ones, so a function is compiled again with shared locals where its method would come
  to more than 450 (`InliningOptions.RootLocalsNotShared`) by the estimate of Inlining, the JIT's limits (`HasTooManyLocals`).
  So is one that the JIT would refuse to inline, past 32 locals with its own and within them with shared ones
  (`IsInlinedWithFewLocals`): if its code is as short then as the plan asks, it stays so, and has its own locals again if not.
  A function that calls itself by name shares them always: until the JIT optimizes a method, which takes some calls and a
  moment, each local is a place in its frame (368 bytes for forty values, and 64 with shared ones), and a function that goes
  deep right at the start would have thousands of those. Functions that call each other in a circle are not looked for: they
  have the larger frames until then.
- **A copy of what several ways choose.** The phi of a variable that is set on several ways before a loop, and that the loop reads, is written at several
  places all the same. So its block copies it, once, and all that comes after uses the copy (`ValuesWrittenOnce`), which has one definition. PCRE2 runs up
  to 2% fewer instructions on Arm64, and takes up to 2.5% less time on an Apple M4. A phi of a loop has no copy: that would be a move and maybe a
  store at each turn, and xz ran 4% more instructions with it. Nor is there one where a method's values share locals.
- **Phis.** A phi is a local, assigned on each edge into its block. The copies of an edge happen at once: where
  one reads what another writes, all are read first.
- **A phi and its values in one local.** A variable of the source that is assigned on several ways is a phi where
  the ways meet, and each edge would copy its value to the phi's local. A phi and a value it takes are held in
  one local instead where neither is needed while the other is written, and so on for all that each is held
  with: the variable comes back, and the edge copies nothing. In SSA form two values are in each other's way
  exactly where one is live at the place the other is defined, and a phi is defined where its block begins (an
  edge writes it after the block's last instruction has read, on the way to the phi's block alone); that is told
  by what the blocks carry in and out and where a block reads a value last, not by the one stretch that the
  sharing takes for a lifetime. Only values in the same block can be in each other's way, so where both locals hold many values
  only those that share a block are asked. The values a loop carries around are united first. A function that carries
  thirty variables through hundreds of blocks was copies for the most part before: bzip2's decoder, which can
  stop and go on at every read of its input, was 105,029 bytes of CIL with 2,086 locals and is 21,295 with 88.

The UP kernel had at most 246 locals in a method before phis shared theirs (9.7 on average, of which 1.7 are the
offsets of pointers: The offset of a masked pointer is kept), and no method of it reaches a limit at which the JIT
stops optimizing. `KeepValuesOnStack` and `ShareLocals` turn all of it off, for looking into the compiler.

### A function as several methods

The JIT compiles a method without optimizing it, at every tier, when the method is past one of its limits: 60,000
bytes of CIL, 20,000 instructions, 2,000 blocks, 8,000 instructions that name a local, 2,000 locals
(`DEFAULT_MIN_OPTS_*` in its `compiler.h`). The loop of an interpreter is such a function: SQLite's
`sqlite3VdbeExec` is 65,014 bytes in 3,257 blocks. A function whose method is past a limit is compiled again, as
several methods (`MethodPlan`, `CompilerOptions.MethodLimits`; `--whole-functions` leaves it one):

- **A part is what one block dominates**: the blocks that every way reaches through that block, the part's
  entry. So a part is entered at one place, and it is a method that the function's method calls there. An interpreter keeps its loop
  and what is short or likely, and what is long and less likely are methods.
- **A part costs a call as often as it runs**, and takes its size off the function's method. How often is estimated from the function
  alone (`BlockFrequencies`): a branch goes each way half of the time, one that leaves a loop does that an eighth as often as it stays, one to
  where the program only ends never, a `switch` goes to each case as often as to another, and `__builtin_expect` or a profile says more
  (`!prof`). Then size is given a worth, the least at which what is left fits (19 twentieths of each limit): of a block's part and of
  the parts in it together those are taken that are worth more, for their size less what they cost. So where a likely
  instruction of an interpreter has an unlikely way, that way is the part and not the instruction. A part of fewer than 96
  instructions is not worth its call, and those that turn out to be needless stay in the function's method, the likeliest first.
- **A chain of blocks**, each of which leads to all the rest, has no parts that fit but its last blocks, and is taken apart
  from there: the largest part is taken out, then the largest that there is without it, and so on. What several of these
  lead to (the end of an outer loop, what handles an error) is a part as well, since a part is entered at one place. FFmpeg's
  Fourier transforms are such functions, with the code for every size in one. Where no choice makes every method fit (a
  function that is one long block), the function stays one method.
- **A value has the same local in every method** while the function is compiled, and a part's method has only those of the locals that its code
  names. It takes the arguments of the function that its code reads and, after them, the locals that hold something where it is entered and that it may read, or hand back,
  before it has written them. It returns a number: 0 where the function returned, and otherwise in which way it did. A way is a block
  outside it that the code goes on at, with the locals that the part wrote before it came there and that hold something at that
  block. It writes those to a place in the function's frame (so the value the function returns), and the function's method reads
  them after the call and jumps to the block, or calls the part that the block is the entry of. The phis of that block whose values the
  function's method has too, constants and values from before the call, are assigned there, and not handed over. Where the
  code leaves for one block in more than three ways, the two likeliest stay as they are, and the others are one, which hands over what
  any of them wrote. The likeliest way of all is asked for first, by a comparison, and the others by a `switch`. Nothing is in memory
  but on the way between two methods: inside a method a local is a register wherever the JIT has one. The places follow each other
  without gaps, so that the frame has room for all of them. `__builtin_frame_address(0)` is such a place as well in a function that is
  split: a part's own memory is gone when the part returns.
- **What a local holds at a block** is known of the locals that values share (the values live into the block, and
  its phis), and of the offsets that are kept (those that the code of a block reads again, whatever takes the address: a load,
  an atomic instruction, `memset`). Of any other local (the frame's address, a
  temporary) it is not, and such a one is handed over wherever it was written or may be read; but one that only the code of a
  single instruction writes and reads never is.
- **The methods are measured** once they are made, and where one is still past a limit the function is planned
  again with smaller methods, by as much as that one was too large, and at last left whole. The parts are methods of the
  assembly's last class, named as the function with `$` and a number.
- **The JIT puts the likeliest parts back.** It looks at its limits before it inlines, so a method that is just below them may become a larger one
  that is optimized all the same. The parts that run most often are marked `AggressiveInlining`, as many as make the function three times the limits
  (`MethodLimits.InlinedParts`), and the others `NoInlining`. The JIT inlines in the order of the code until the method has about 920 locals, so the calls
  are in the order in which the parts are likely to run. What is inlined needs no call and hands nothing over in memory, and the JIT takes longer for it the
  first time: PCRE2's `match`, 2.5 times the limits, takes 0.62 to 0.95 of the time on x64 and 0.84 to 0.97 on an Apple M4, and its first call 0.12 s instead of 0.06 s.
  A function that calls itself, or something that comes to call it (`ModuleCompiler.IsRecursive`), has fewer and larger parts, and none of them put back
  (`MethodCostOfRecursive`): it is entered as often as it does something, and each entry pays for the registers and the frame of all its code. Each level of the
  recursion has that frame as well, which was 2,700 bytes instead of 500 in two functions with 37 and 104 parts put back: a parser would come to the end of the
  stack in a fifth of the depth. (A recursion through a pointer is not seen.) QuickJS's calls took 1.10 to 1.13 of the time with them on the M4. (Some 0.06 of that is chance:
  the same program with stores that never run at the begin of `JS_CallInternal` takes 0.94 to 1.03, whichever way it is divided.)

A frame whose size is known only when the function runs (a variable-length array, `alloca`) is split as any other where the
stack is in the program's memory: the stack pointer is the program's, and a part may move it. With addresses of the host such
memory is the method's own (`localloc`) and gone when that returns, while the function may go on to use it. So a block that
allocates, and each block that dominates one, stays in the function's method. The loop of QuickJS's interpreter needs this
(`JS_CallInternal`, whose stack is an `alloca` at its start): without its parts a script of calls runs 26 times the instructions of
native code on Arm64, and 1.7 times with them, together with
[what is done for an interpreter's loop](#from-one-instruction-of-an-interpreter-to-the-next).

A function that [calls `setjmp`](#going-back-to-a-place-setjmp-and-longjmp) is not split, and neither is any function of an
assembly for Rulidot's host, which says of itself that its functions are whole.

A function of [machine code](#machine-code-for-aarch64-rilicaaarch64) that C calls is split like any other: its first method
notes where the machine's stack is and gives it back, and its parts, which it calls in between, go on with that stack. One that
only machine code calls is not where the program has a memory of its own, since it has no frame that the values could be handed
over in.

The limits are the JIT's where it compiles while the program runs; a compiler ahead (Native AOT, crossgen2) does
not apply them. An assembly that is only ever compiled ahead is better given `--whole-functions`: SQLite's paths
take 0.93 of their time then ([programs-benchmark.md](programs-benchmark.md), Compiled ahead).

### The JIT's tiers

Nothing that the compiler writes says how the runtime is to come to a method's optimized code, so a method goes
the runtime's way: compiled without optimizing at first, counted where it is called often, and compiled again
with what was counted (the profile); a method that stays in a loop is taken over meanwhile by code compiled for
that loop (on-stack replacement). A method can be marked to be optimized when it is first compiled
(`MethodImplOptions.AggressiveOptimization`), which takes it out of all of that, the profile included. No method
is marked, for what the programs of [programs-benchmark.md](programs-benchmark.md) showed (The JIT's tiers and a
function, there):

- **The profile is worth more than it costs.** With it the JIT keeps in registers what the blocks that run use:
  in LZ4's compressor 14% of the samples are on instructions that touch the frame, and 27% without it; the loop
  that runs SQLite's bytecode costs 5 ms of a pass of inserts with it and 24 ms without.
- **It costs in a function that is called a few times and stays in loops, one after another**: bzip2's sort of a
  block. Its method leaves the first loop for code that is optimized with what was counted until then, which is
  that loop and nothing of the loops after it, where the time is. Marked, bzip2's five such functions compress
  in 0.86 of their time.
- **Nothing in a function's shape tells the two apart.** With every function that has a loop marked, or every
  one that has loops one after another, bzip2 compresses as fast as that, and LZ4 takes 1.10 to 1.14 times as
  long, Zstandard up to 1.07.

What has both is an assembly precompiled for the runtime (ReadyToRun): a method has optimized code from its first
call, is counted in code that is optimized as well, and is compiled again with the profile of whole calls, with
no loop taken over. bzip2 compresses in 0.82 of its time so and the other programs are as fast as they were, so
that is what a program with such a function is to be given; Rulidot precompiles a kernel so for its containers
([kernel.md](kernel.md), Speed).

For a JIT-only run, the timing of call counting and loop replacement can also be varied independently.
[The measurements](programs-benchmark.md#packed-subtraction-and-jit-timing) include a configuration that
changes both without disabling dynamic PGO. These settings affect the entire process.

### Where a `switch` goes

A `switch` of the IR is one of CIL, with a table of places, from ten runs of cases on (a run is cases that follow each other and go to one
place), if the values that have one lie close enough together. The JIT's code for one is a comparison with the table's length, a load from the table
and a jump to an address: nine instructions on Arm64 and seven on x64. So fewer runs are comparisons, of which each halves what is
left (`FunctionCompiler.EmitSwitchRuns`): two or three find one of four. LLVM makes a table on AArch64 from ten on too. A
run at the end of what the comparisons before have left is one comparison and not two, and where the program says that there is no other
value (`default: __builtin_unreachable()`) the last run is not asked for (`SwitchInst.IsAlwaysACase`: LLVM's `unreachable` says so, while
WebAssembly's is a trap). Zstandard's search for matches asks at each position which of four
hashes it uses: with this 3% fewer instructions run there.

### A jump to the address of a block

GNU C has the address of a label (`&&label`, LLVM's `blockaddress`) and a jump to one (`goto *`, `indirectbr`), by which
interpreters go from the code of one instruction to that of the next. CIL has no address of a place in a method, so a
block's address is a number: 1 for the first block of the function whose address is taken, 2 for the next, and so on
(`BasicBlock.Number`), and the jump is a `switch` over them. The numbers are given as the addresses are met when the module is
read, since the program's data holds them; blocks whose address nothing takes get none, so the table has no gaps. No address
is null, and the difference of two, which some programs keep in their tables instead, is that of the numbers. Another value
than the address of one of the blocks that the jump names is undefined in C. Here it is a trap, unless its lower 32 bits are such
an address: those are what the `switch` looks at.

### From one instruction of an interpreter to the next

The code of each instruction ends with `goto *labels[*pc++ & mask]`. As it is written that is a load of a number from the program's
table, and a jump by the JIT's table of these numbers; and what an interpreter carries from one instruction to the next is
assigned in between. LLVM's back ends take much of that out of the code, and the JIT nothing. So the compiler does, before
a function is compiled:

- **The jump is by the index** where the program's table is constant (`BlockTables`): the `switch` has the blocks in the order of
  the table, and nothing is loaded. `gcc`'s and clang's `static const void *labels[]` is such a table, and one that the program
  could change is read as before. An index outside the table is undefined in C, and a trap here as above: by its lower 32 bits.
- **Each instruction jumps by itself** (`WaysToSwitches`). LLVM has one block with the jump and one that leads back to it from all
  instructions, and copies the first into the place of the second when it makes machine code. Here a block that does nothing
  but lead to one with a `switch` is left out, which is one jump and one assignment of all variables fewer.
- **A pointer that is always as far from another is computed from that** (`PhisApart`): `pc`, where the next instruction is known to be at
  `next = pc + 4`. It is the constant part of a load's address then, and no variable. Only pointers that something is loaded or
  stored by are left out so.
- **What is known to be 0 is not assigned 0** (`ValuesKnownOnWays`): after `if (trap) trap = f();` LLVM has 0 for `trap` on the way where
  it was 0.
- **The size of an element is part of the mask** where an index is some bits of a value: `&base[(code >> 16) & 0xff]` with 16
  bytes for each is `base + ((code >> 12) & 0xff0)` (`FunctionCompiler.EmitScaledBits`). The JIT shifts twice, and its instructions for Arm64
  cannot have the size in the addition as LLVM's have. Sizes of up to 8 bytes are left, being part of an access.

What stays more than native is the JIT's own: a `switch` compares its index with the length of the table, though the mask says
that it is less, and its table has offsets that are added to an address: 10 instructions on Arm64 where native code has 5.

### The registers of an interpreter's loop

The JIT gives a local one interval for the whole method. What an interpreter carries from one instruction to the next, its
program counter and its stack pointer, is needed after the calls that the long instructions make, so it wants one of the registers that
calls keep (ten on Arm64, five to seven on x64), and so does everything that the loop only carries along: the context, the frame, the
constants. With more of them than there are registers, the JIT puts what does not fit into memory and back in each
instruction, and in QuickJS's `JS_CallInternal` those were the two that every instruction uses. LLVM splits the interval around the
calls. `FunctionCompiler.Interpreters.cs` gives the JIT the same in CIL, for a `switch` of 16 ways or more in a loop that more than
ten integers and pointers live through:

- **What changes with each instruction is set aside around calls**: it is stored to a place in memory before a call, and loaded
  from there after it. The local itself is needed after no call then, and may be in any register. It is not stored
  again until it changes, and it is loaded where on some way a use is next, not where another call is. The call of a
  part (A function as several methods, below) is such a call too, unless the part hands the value back. So is what was computed for
  the one instruction before the `switch`, its number above all, where one needs it after a call.
- **What the loop only carries along is at rest in memory**: each use loads it. Another loop that goes on from such a value, once the interpreter has
  come to its end (`for (p = buffer; p < top; p++) release(p)`), has a local of its own for it, and does not store and load it at each turn.

A copy to a common local would do nothing: the JIT sees that both are the same, and drops the copy. So these places are locals whose
address is used as a number, in a sum that nothing needs. The JIT takes such a local for one that others may know the address of,
keeps it in memory, and leaves nothing of the sum in the code.

Loops with fewer values stay as they are (Lua's has seven, which the JIT keeps in registers), and so do those in which more than four
change with each instruction: SQLite's has eight, nearly all of its instructions call something, and the copies were 8%
more instructions in its function.

### The registers around a call that a loop seldom makes

Other loops call something now and then: a decoder asks for more of its input, a search tells of what it found. More values may be
needed after such a call than there are registers that calls keep. The JIT stores the others once, where they were
read or written last before the call by the order of the code (`LinearScan::spillInterval`), and for a call off the loop's
own way that is in the loop itself. Its counter is stored in each round then and, where registers are short, loaded again by the next. LLVM
puts the store into the block that calls.

The compiler sets such values aside around the calls, as those of an interpreter's `switch`
(`FunctionCompiler.SeldomCalls.cs`). That costs a store and a load at each call for each, so it is done for a value only where the
estimated frequencies say that these are at most 0.3 of its reads and writes in loops, and that each of the calls is made at most 0.3 times as often as
a block runs that has one. A half would not do: an `if` of which nothing is known counts for a half, and if its call is made each time the loop
takes twice as long (x64, 12 values). Reads and writes in blocks that fewer than a quarter of a loop's rounds come through do not count, and nor do those of an
interpreter's loop: what runs there is not to be told from the code. A value that is needed after more than 32 calls of one loop stays as it is,
for the estimate of each may be right and that of all together wrong. A function in which no call has more values across it than calls keep
registers (ten on Arm64) is left as it is.

The estimate knows of one condition more than LLVM's: a count that goes down by one (`if (--left == 0)`) is 0 once in 6 times, unless one of the two
ways ends the loop (`BlockFrequencies.CountedDown`). So coders count the bits that are left of a byte or the bytes of a buffer, and call something when
there are none. That is more often than any of them do: a value has to be read or written twice in a round then to be set aside. A count that the loop sets to less than 7 again is none of these. What a variable sets it to is not known. Of 80 loops
with 9 to 24 values, those that call at every 8th round take 0.85 of the time on x64 with this, and at every 64th 0.82, though one in eight takes longer at every 8th, up to
a third. If the variable is 1 they take 1.11 times as long, at worst 1.55. A loop that changes each of 12 to 40 values in every round takes longer:
more than twice as long at 1, and 1.25 to 1.4 times at 8. The same estimate says where a large function is divided (`MethodPlan`).

`decode_mcu_AC_refine` of libjpeg-turbo, which calls for more bits now and then, runs a fifth fewer instructions with
this on Arm64, and the coder of OpenJPEG (`opj_t1_cblk_encode_processor`, with 44 such calls and up to 38 values across them) 7% fewer.

### A branch on two conditions

`if (a == 0 && b < c)` reaches the compiler as one branch where the second comparison costs little and does
nothing: LLVM computes both and branches on `and i1`, or on a `select` between the two where the second might be
poison, and likewise `or` for `||`. Compiled as it is written, each comparison becomes a 0 or a 1 in a register,
the two are combined, and the result is tested: eight instructions on x64, where the two comparisons and two jumps
that the source meant are four. The JIT makes no jumps of such a value. So a conditional branch whose condition
is computed where it is used (Where values are held: its only user is the branch, in its block) and is an `and`,
an `or` or such a `select` is a jump for each half (`FunctionCompiler.EmitJumpIf`), and so are the halves that are
such conditions themselves; an `xor` with `true` is the jump the other way.

```text
br (and (icmp eq a, 0), (icmp slt b, c)), then, else
                              ldloc a; brtrue else;  ldloc b; ldloc c; bge else;
                              then: ...
```

(Each half is the instruction that compares and jumps, and `then` is the block that follows: A branch on a
comparison, below.)

The second half is then computed only where the first leaves the branch open, which the IR did not say. So a
branch is taken apart only if nothing that is computed in place for its second half does anything: no call, no
store, no atomic operation and no volatile load. A load that is not run is not missed: it changes nothing, and the
IR has it there only because it could be run safely. The first half is computed first, which is not the order of a
`select`'s value (its condition comes last); that changes nothing either, since of two values that are computed
where they are used, neither changes what the other reads (Where values are held). A condition that has other
users is a value in a local, and is branched on as before.

A kernel for at most 4 GiB runs 1.7% fewer instructions over the twelve paths for it, in 2% fewer cycles, and 1.3%
more branches, of which no more are mispredicted; one that masks 1.5% fewer, in as many cycles
([kernel.md](kernel.md), Counted).

### A branch on a comparison

CIL has two ways to branch on `a < b`: `clt` and `brtrue`, which make a 0 or a 1 of the comparison and test it, and
`blt`, which compares and jumps. The first is what compiling the IR instruction by instruction gives (`icmp`, then
`br`), and it needs a second comparison with zero for what has no instruction of its own (`ceq; ldc.i4.0; ceq` for
not equal, and likewise for not less and not greater). The JIT makes the same machine code of both, optimizing or
not: the UP kernel's 23,450 methods come to the same bytes at tier 0 and to 3,044,000 instructions for 3,043,000
fully optimized. The second is shorter, and a method's size in CIL is what the inlining plan and the JIT's own
limits go by. So a conditional branch whose condition is a comparison computed where it is used
(`TryEmitCompareJump`):

- **compares and jumps in one instruction**, with the comparison turned around where the jump is taken when it
  does not hold (`bge` for not `slt`), and with `brtrue` or `brfalse` on the value itself for a comparison with
  zero or a null pointer;
- **tests one bit for the sign of a narrow number**: whether a byte is less than zero is its highest bit, whatever is
  above it (`x & 128`, `test` or `tbnz`), and it is not extended to 32 bits for that. SQLite's numbers of variable length
  ask that of each byte;
- **is one jump where its true target is the block that follows**: to the false target where the condition does
  not hold, in place of a jump over a jump (`brtrue next; br other`). (Where the false target follows, that was so
  already; where the other target has phis, their copies sit between the two jumps as before.)

A kernel is 5% less CIL for it (10.31 MB to 9.78 MB for one CPU, 11.65 MB to 11.06 MB for several), and 106 more
of its functions are at most 100 bytes and so marked to be inlined (Inlining).

**A truth value as it is.** An `i1` is an `int32` whose bits above the lowest are not defined, so a branch on one
that is not a comparison's result tests `value & 1`. That is known to be 0 or 1 without looking (`KnownExtension`)
for whether a `cmpxchg` exchanged and whether an overflow intrinsic overflowed, both of which the compiler computes
by a comparison, and for a phi or a `select` of values that are. No mask is written for those, which is what lets
the JIT see a second test of the same value as the first one again.

**An exchange where one thread runs** (Atomic operations) is a load, a comparison and a store. Whether it
exchanged was the comparison's result in a local, tested for the store and tested again by the branch that nearly
always follows (`if (!try_cmpxchg(...))`, a lock's fast path): the JIT made a number of it and tested that twice.
It is now a jump on the comparison, with the local set to 1 on the way that stores and to 0 on the other, and the
JIT follows a constant to the branch that tests it. A mutex taken where it is free:

```text
cmp qword ptr [rax], 0; sete cl; movzx rcx, cl; test ecx, ecx; je L1; mov [rax], rdx; L1: test cl, 1; jne done
cmp qword ptr [rax], 0; jne slow; mov [rax], rdx
```

Of the UP kernel's code as the JIT makes it (every method, fully optimized, x64) that is 0.97% fewer instructions
(3,043,633 to 3,014,252), and 6,300 of the 8,600 places where a flag was made a number to be tested are gone. Of
what a system call runs it is 0.2 to 0.7% ([kernel.md](kernel.md), Counted), and the comparison that jumps is
none of it: the JIT made the same code of both, and that part is the size of the CIL.

### The lines of the source

With `--debug` (`CompilerOptions.DebugInformation`) the compiler writes a Portable PDB: for each method, which line
of which C file its code is from. The runtime reads it for a stack trace, so a frame of the program names its file
and line (`at Wasm.F5.__handle_sysrq(Int32, Int32) in .../drivers/tty/sysrq.c:line 611`): in the trace of an
exception, and in `Environment.StackTrace`, by which Rulidot's host answers the kernel's dump of its stack.

- **What is read.** The program is compiled with clang's `-g`. The reader takes each instruction's location (the
  file, line and column of its `DILocation`, and for code of a function that the C compiler inlined, the location
  of the call, as deep as that goes) and the line each function is defined at. Nothing else of the debug
  information is read: no types and no variables.
- **The code is the same.** A line is a mark in the instructions that is no code, and the offsets of the marks
  are known when the method is assembled: the methods of a kernel are the same bytes with `--debug` and without.
  What clang adds to the IR for `-g` is not among the instructions the reader is given either (libLLVM 22 has the
  values of variables as records beside them), so the same instructions compile to the same file whether they
  came with lines or not. Whether the C compiler writes the same instructions with `-g` is its own matter:
  clang 22 does for the kernel (the same functions, blocks and instructions of each kind, by `rilica inspect`),
  and clang 18 inlines and lays out a dozen of the UP kernel's 23,400 functions differently.
- **A line for a statement.** A statement is the code from one place where the evaluation stack is empty to the
  next: an instruction that is not kept on the stack, with the operands that are. The runtime says where in a
  method a frame is by the last such place before it, not by the call itself, so a line for less than a statement
  would not be looked up. The statement's line is that of the call in it (of the last, where it has several), and
  of the instruction that ends it where it calls nothing. A frame is at a call or at what stopped the program,
  and the two are seldom the same instruction: `err = f(x); return err;` is one statement, which ends at the
  return on the next line. In the UP kernel 13,012 of 99,153 calls are inside a statement, 1,280 of them on
  another line than its end.
- **Inlined code** is said to be from the line of the call in the function that the method is (the outermost
  `inlinedAt`). A frame names that function, and its line is then one of the function's own, as a trace of .NET
  code has it for what the JIT inlined. `--debug-inlined callee` (`InlinedLines.Callee`) says the line the code
  was written at instead, under the name of the function it was inlined into: more exact, harder to read, and
  twice the PDB (in the UP kernel 523,433 points for 271,746).
- **Code of no line.** The C compiler gives no line, or line 0, to code that it made one of what was on several
  lines. Such code goes with the line before it, except where a block begins: a lookup takes the last line at or
  before an offset, and the code before a block in the method is not what ran before it, so the answer would be a
  wrong line that looks right. There it is the line the function is defined at, which says the function and no
  more. In the UP kernel 31,610 of 751,473 statements have no line, 11,280 of them at the start of a block; of
  the calls, 477 and 363.
- **The PDB.** A document for each file, under the path the C compiler wrote (the name in the directory of its
  `DIFile`; clang's `-fdebug-prefix-map` is what changes it), with C as its language and no hash of the file,
  which the reader is not given. A row for every method, and a point for each run of code of one line, one column
  wide: the IR says where code begins, not where it ends. The PDB's identity is a hash of its content, and the
  assembly names the PDB by it with a checksum, so the same program gives the same files. `portable` is a file
  beside the assembly; `embedded` is inside the assembly's file, compressed, which is the one to take for an
  assembly that is copied or merged afterwards (ILRepack carries it over, and adds the lines of what it merges in).
  With `--static-link` both are of the assembly with everything in it.
- **What a debugger has** is the lines to break and step by. It has no locals and no types of C.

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
  ([above](#going-back-to-a-place-setjmp-and-longjmp)). A caller sees it only where no such function is there any more.
- `UnwindException`: an exception of C++ or a panic of Rust's, on its way through the program or out of it
  ([above](#exceptions-of-the-programs-language)).
- `MachineCpu`: which instructions a program for AArch64 finds that not every processor has
  ([above](#the-processor-that-a-program-finds)).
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
  [there](#the-host-of-linux-system-calls-rilicalinuxsyscalls).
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
([above](#exceptions-of-the-programs-language)).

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
  does, when the host has answered a system call so. Where musl blocks all signals for a moment itself (`block.c`), it
  tells the host that it is not the program that does.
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
  ([Threads that the program starts](#threads-that-the-program-starts)).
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
program is compiled ([Calls that cannot work](#calls-that-cannot-work)). `eng/musl/unsupported.txt` is the list: what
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
and [the linker makes](#going-back-to-a-place-setjmp-and-longjmp). A `long double` has 128 bits, and musl's `printf` and
`strtod` compute every number as one, in software (Values, above): writing a `double` takes 0.2 microseconds and
reading one 0.6 to 1, against 0.15 and 0.06 to 0.08 with glibc's on the same x64 processor.
Its `sinl` and `sqrtl` compute all 113 bits; its `expl`, `logl` and `powl` are the functions of a `double`, as in
wasi-libc.

### The library of C++ (`eng/libcxx`)

`eng/libcxx/build.sh` adds LLVM's libc++ and libc++abi to that sysroot: `libc++.a` and `libc++abi.a` as archives of bitcode, and
the headers in `include/c++/v1`. The sources are fetched as musl's are, and LLVM's CMake files are not run either: what they
do for these two libraries is to write one header (`__config_site`, what the library has) and to compile each file.

- **The version is that of the clang.** libc++ is written for the clang of its own version and the two before it: libc++ 22 is not
  compiled by clang 18. So the script asks the clang which it is and takes the last release of that version. It knows 18 to 22.
- **Nothing of it is changed.** What a file of it includes that is of the system's kernel is one header with two numbers
  (`linux/futex.h`), which is here. All else is musl's.
- **No unwinder is built**: its functions are those that [the linker makes](#exceptions-of-the-programs-language).
- **What is not in it**: the parts that LLVM calls experimental, which have a library of their own and are not declared by the
  headers then. They are the algorithms that take `std::execution::par`, the time zones of `<chrono>`, `std::osyncstream`, and in the
  versions 18 and 19 `std::jthread` with `std::stop_token`. Nor are there modules (`import std`). 18 and 19 do not have
  `std::from_chars` for numbers of floating point yet.

A program is linked with `libc++.a`, `libc++abi.a` and `libc.a`, in this order. `std::thread` throws a `std::system_error` in a
program with a memory of its own, where [no thread starts](#threads-that-the-program-starts).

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
linker](#the-linker-rilicalinker)), so the linker finds them first in such a program, and knows no function's name for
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
  bytes, the user, [what the processor has](#the-processor-that-a-program-finds)) into pages of the program's memory and calls the start with their address. There is no `AT_PHDR`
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
  assembly has it for itself: [One assembly with all that it uses](#one-assembly-with-all-that-it-uses).) The host of a thread (`Run`, `Enter`)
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
  time would never end, and is an exception instead. The locks of Rust's standard library wait by `FUTEX_WAIT_BITSET`, whose
  time is one of a clock. How long that is from now is computed once: a clock of the day that is set meanwhile
  (`FUTEX_CLOCK_REALTIME`) changes nothing for a thread that waits already, as it would on Linux.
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
- **Signals** are those that the program sends itself and that its timer has come, and, for a program that is all of its
  process, those of other processes: [Signals](#signals). Other processes can be sent any ([Other
  programs](#other-programs)).
- **A console of Windows** is text of UTF-16, and its bytes are of a code page that is seldom that of UTF-8. The host
  reads and writes the text (`ConsoleStream`), so that a program's UTF-8 is shown and typed whichever code page there
  is, and a line ends with a line feed as a terminal's does. To set the code page would be less to write, but it is the
  console's: every program in the same window has it, also when this one has ended or was killed. The same is so
  for [WASI](#the-host-of-wasi-rilicawasi).
- **Escape sequences in a console of Windows** (`ESC [1m` and the others that every terminal of Linux knows) are shown as
  characters until the console is told to take them, and that is a setting of the console's too
  (`ENABLE_VIRTUAL_TERMINAL_PROCESSING`). A program that [starts by itself](#a-program-that-starts-by-itself) sets it, but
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
  itself](#a-program-that-starts-by-itself). The standard input is read as the program asks for it, without .NET's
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
outside becomes one of these in a program that is all of its process ([below](#signals-of-other-processes)).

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
([Other threads and the system in machine code](#other-threads-and-the-system-in-machine-code)).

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
with 128 and its number, in a process of its own also while it computes. Those that stop a program (`SIGTSTP`, `SIGSTOP`)
stop its process with all that is in it, and are refused where the process is not the program's.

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

#### Signals of other processes

`kill`, Ctrl+C, Ctrl+Z, another size of the terminal (`SIGWINCH`), and the end of a program that the program has started
(`SIGCHLD`) are signals of the system's to the process. A program that [starts by
itself](#a-program-that-starts-by-itself) is all of its process, so they are for it. .NET has a handler that can run wherever
a thread is, and tells of a signal on one of its own threads (`PosixSignalRegistration`), 0.1 ms after it was sent. Then the
host has it come to the program, as if the program had sent it itself, and all that is said above is so for it
(`LinuxSyscallHost.OutsideSignals.cs`, `HostKernel.Signals.cs`).

- **Only what the program has said something about is taken from the system.** It has a handler for the signal, blocks it
  (also only while a handler runs, by `sa_mask`, or while a call waits, by `sigsuspend` or `ppoll`), waits for it
  (`sigwait`) or reads it from a descriptor. About all others the process does what it did before. So a program that knows
  nothing of signals ends by Ctrl+C at once, wherever it is. (One that has a handler for `SIGINT` goes on in a loop that
  neither makes a system call nor reads a volatile variable: natively the handler would run there.) musl blocks all signals
  for some instructions of its own, as a thread is started. It says so in the call (`eng/musl/src/signal/block.c`), or .NET
  would have to tell every program with threads of all signals.
- **What the system does about a signal is set by the host itself** (`sigaction`). .NET has no way to ignore one, and does
  not put its handler in the place of what it once found ignored: a program that `nohup` has started, and that sets a
  handler for `SIGHUP`, would never have that called. The handler is .NET's own, which it has for `SIGCONT` from the start.
  That it is the same one for all signals is how .NET 10 and 11 are made, and not promised: a test tells if a later one is
  made otherwise.
- **What the program has no handler for ends it as if nobody had taken the signal**: it is sent to the process once more,
  also where it had to wait until the program did not block it any more, and whoever has started the program is told that a
  signal has ended it. (One that the program sends itself ends it with the exit code 128 and its number.) Where a signal
  comes after the program has ended, while .NET ends the process, that ends by it only if it is still there a second later.
- **A program that stops itself** does so with all its threads. One that has changed the terminal has a handler for Ctrl+Z,
  puts the terminal in order there, and has the signal do then what it does without a handler (`raise(SIGTSTP)`). It goes on
  from there with `SIGCONT`.
- **`SIGCHLD`** says which program has ended or stopped, and how (`si_pid`, `si_status`). .NET tells only that there was one,
  so the host looks at each that the program has started (`waitid`, which leaves all as it is with `WNOWAIT`). On Linux the
  handler has run when `waitpid` returns, and .NET may tell of the signal later than that. So a wait that comes to
  something which the program was not told of has the signal come itself, and what .NET says of it afterwards is passed over.
- **A program that an application runs, and a library,** have none of these signals: they are the application's, which sends a
  program [what it wants to](#a-program-inside-of-an-application). Only `SIGCHLD` they have, for those that they have
  started themselves (`StartsProcesses`), whatever else the process has started.
- **A console of Windows** has four things that are such signals: Ctrl+C (`SIGINT`), Ctrl+Break (`SIGQUIT`), that its window is
  closed (`SIGHUP`), and the end of the system (`SIGTERM`). After the last two Windows ends the process as soon as it was
  told, or after some seconds. So the host does not come back from being told, and the program has that time to come to its
  end. No process can send another one there, and nothing tells of the size of a console.

What is not as natively:

- **Some find no handler**, since .NET or the host needs them: those of faults and `SIGABRT` when another process sends them,
  `SIGPIPE` (a write to a closed pipe has it come, but nobody else), `SIGSTKFLT`, those of real time, and `SIGUSR1` on macOS.
- **Who has sent it is not known**: `si_pid` is 0, which on Linux is a process that the program cannot see, and `si_uid` is the
  user of the program's own process.
- **It is not there when `kill` returns in the other process.** A program that has a command send it a signal
  (`system("kill -USR1 $PPID")`) may go on a little before its handler runs.
- **`SIGCHLD` that another process sends** by `kill` is not told to a program that has started any itself: it says nothing
  of these. `SA_NOCLDWAIT` does nothing, and the program has to wait for those that have ended.
- **A read of a console of Windows** that has begun before the program had a handler for anything is not ended by Ctrl+C.
  (It is another thread that sets the handler then.) And what was typed of a line before Ctrl+C is still in it afterwards.
- **Several that come close together may be one.** So it is with `SIGCHLD` on Linux too, and a program asks in a loop who has
  ended (`waitpid` with `WNOHANG`). What a program went through that has ended meanwhile (it was stopped, and went on) may
  not be told.
- **On macOS one that comes before the program has begun is lost** where whoever started the program had blocked it. macOS keeps
  it for the first thread of the process, which is .NET's own.
- **Two that come within a millisecond may change places**, since .NET tells of each on a thread of its own. So a program
  that blocks `SIGTSTP` may be stopped once it does so no longer, though `SIGCONT` came right after it.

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
  itself](#a-program-that-starts-by-itself) and is all of its process: that one ends as if by the signal.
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
  that way has to be [a file that the system starts](#files-that-the-system-starts).
- **`fexecve`** works on Linux only.
- **Signals that wait since the program blocks them** are gone for the other program, but for those that whoever started this
  one had blocked, as long as it has said nothing about them.
- **A program that has all descriptors open that the process may have** gets no other in its place (`EMFILE`): what is
  done before takes some.
- **Debuggers** find a process of .NET's by files (`/tmp/clr-debug-pipe-*`, `/tmp/dotnet-diagnostic-*`), which are
  removed before the call. If the other program does not begin after all, they do not find this one any more.

### A program inside of an application

`HostedProgram` runs a program that is compiled for it ([A program that an application
runs](#a-program-that-an-application-runs)) in the process of the application. `RunAsync` is all that most need;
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

## What is not there yet

- **For a program of Linux on AArch64**: threads in a program with a memory of its own (`pthread_create` fails with
  `EAGAIN`), `fork`, [other programs](#other-programs) on Windows, `timerfd` and `inotify`, dynamic loading, and
  most functions in assembly: of their machine code only a part is translated ([What is translated of
  it](#what-is-translated-of-it)). The compiler tells a call of what is not there ([Calls that cannot
  work](#calls-that-cannot-work)). Functions that C marks `destructor` are not called at the end, which the linker
  warns of; those of `atexit` are.

- **For a library that is compiled already**: calls of `setjmp` from machine code, constructors in `.init_array`, variables
  of each thread (`.tdata`), sections of which the linker takes one of several (C++), and the functions that compilers call
  by themselves (`__udivti3`, `__floatditf`, `__clear_cache`, `__aarch64_ldadd8_rel`). What was compiled with the headers
  of glibc also calls functions that musl does not have, such as `__printf_chk`.

- **For a program that starts by itself**: the settings of its terminal (`tcgetattr`), so that no program reads keys
  as they are pressed, and names of files that are not UTF-8.

- **For a program with addresses of the host**: destructors of a thread's keys when a thread of the caller's ends. On
  macOS with a processor of Intel's, locks on files that other processes see (the host gives every lock that is asked
  for, which is right while no other process has the file open) and files in memory (SQLite refuses
  `PRAGMA journal_mode=WAL` with an I/O error).

- **A kernel for Rulidot's host that needs no merge**, and one for a checked memory. See [kernel.md](kernel.md).
- **Debug information beyond the lines.** A PDB says which line code is from ([The lines of the
  source](#the-lines-of-the-source)); the variables and types of C are not read.
- **Branch weights.** `!prof` metadata of branches says which part of a large function is a method of its own ([A function as several methods](#a-function-as-several-methods))
  and nothing else; blocks are emitted in the IR's order.
- **Parallel compilation.** Reading is parallel; code generation is one thread (4 seconds for the kernel).
- **A thread-local variable for each thread in a program with a memory of its own**, or with its state in an object. It
  is compiled as one variable, which all threads have. (Those of a program that an application runs, whose state is an
  object too, do have their own.)
- **For WebAssembly, exceptions and threads**: they are reported as not compiled, in bitcode and in an object of WebAssembly
  alike. So are the instructions of vectors in an object of WebAssembly (`v128`); in bitcode they are compiled
  ([Vectors](#vectors)).
- **Functions past what the JIT optimizes that have no parts.** A function is compiled as several methods where
  blocks that one block dominates can be taken out of it ([A function as several
  methods](#a-function-as-several-methods)). One that is a single long block has no such parts and stays one method, which
  the JIT does not optimize. None of the programs that are measured has such a function.
