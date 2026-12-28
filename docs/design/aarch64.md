# Machine code for AArch64 (`Rilica.AArch64`)

*Part of the [Rilica design documentation](../design.md).*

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
[at the end](../design.md#what-is-not-there-yet).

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

## Reading it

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
notice is in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)). For each of the 4,485 encodings it has the bits that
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

## Machine code as a part of a program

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
  where not (`llvm.aarch64.neon.ld3`). The compiler [knows those](compiler-codegen.md#vectors) already.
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

## Its calls and its stack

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
  ([Aggregates](compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64)). The function gets the address of a `va_list` instead, of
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
  [another matter here](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp). In 21 libraries in C that a distribution has compiled
  (SQLite, curl, zstd, mbedTLS and ncurses among them) there is none either. One was met in Oniguruma's matcher, which writes
  addresses of its own code to a table in memory.

**An instruction that the processor does not have** tells the program, if it can be told: a function `void
__rilica_fault(int signal, int code)` that the program defines is called with `SIGILL` and `ILL_ILLOPC`. Libraries find
out what a processor has by trying it, and leave the handler of the signal by a `longjmp`. Without such a function, or
when it returns, the program ends, and the exception says why.

## Assembly in C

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
  ([The linker](ir-and-linker.md#the-linker-rilicalinker)). The versions of a shared library's functions (`.symver`) are passed over always:
  they mean nothing in a program that is linked as a whole.

Names that only the file knows are in both of its halves. The object that LLVM makes asks for the IR's as for any that
is defined elsewhere, and no other file is to see them: they get names of their own in the link, which end with a part of
the hash of the file. A line of the source is that of the call.

What the compiler knows by its text (`Compiler.IsCompiled`: empty templates, barriers, the instructions for a CRC, and a
few others, [The calling convention](compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64)) stays in the IR. It is code in its place, where a translated piece
is a call.

What LLVM refuses is an error with its words; what is not translated names the text of the assembly. What is not there:

- An address of a label of C (`&&label`) as an operand, and assembly after which an exception may leave (`invoke`).
- Assembly that notes its own place in another section (the kernel's tables of alternatives), as code has no place here.

mbedTLS (its products of large numbers, and choices that take one time whatever the values are) and the arithmetic of
PHP's engine, which notices an overflow by `asm goto`, were run so, with the results of a native build in both address
models.

## What is translated of it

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

## Floating point in machine code

`FunctionLifter.FloatingPoint.cs` has each name of an instruction once, for one number and for vectors of all sizes: the IR's
instructions are for both, and what it has none for is LLVM's intrinsic for the vectors of AArch64 with the instruction's
name, which the compiler knows from `arm_neon.h`. So a function of assembly and one with the same intrinsics become the same
code.

- **What a register has** is the number that was written last, whatever its type, and it is taken for another only where an
  instruction asks for another. A loop that adds up one number has it in one local as a number, and one in an FFT has its
  vectors of `float` as such.
- **`fmla` and `fmadd` are rounded once**, by `llvm.fma`. That is one instruction on Arm64, and on x64 where that has FMA; else
  it is computed by several, or by the C library's function ([Vectors](compiler-codegen.md#vectors)).
- **A comparison** (`fcmp`) sets the four flags, and what is asked of them is asked of the numbers instead, as for integers:
  `b.gt` after it is a jump that compares. `NumberFlags` has which question each condition is, also where one of the two is no
  number (NaN): `b.lt` is then taken and `b.mi` is not.
- **The least and greatest**: `fmax` gives NaN where one is that, `fmaxnm` the other. Where one of the two is a NaN that
  signals, `fmaxnm` gives a NaN on AArch64 and the other here.
- **Which NaN** comes out of a sum or a product is the host's choice: x64 makes one with the sign, AArch64 one without, and
  of two they take different ones. The tests take all for one.
- **Halves** are computed with as floats, one operation at a time ([Values](compiler-codegen.md#values)). Between them and an integer of 32 or 64
  bits with digits behind the point (`scvtf h0, x0, #12`) it goes by a double, and one of more than 53 digits is first
  made one that has zeros at its end and is rounded to the same half.
- **How numbers are rounded** cannot be set. `mrs` of `fpcr` gives 0: to the nearest, no flush of small numbers to zero, NaNs
  as they are. `msr` of 0, or of what was read there, does nothing, and another constant is not translated: a library that
  has small numbers flushed to zero for speed has to be built without that. What is no constant (it was kept on the stack, to
  be put back) is looked at when it is set, and ends the program where it is not 0.

OpenBLAS (its kernels for Neoverse N1) passes its tests of the C interface, and FFmpeg's functions for sound and its
transforms pass its `checkasm`. Loops of vectors are as fast there as those of a build for x64 with vectors of 128 bits, and
products of matrices take 1.1 to 1.3 times as long. Each of those functions has all sizes of blocks unrolled, some 2,400
instructions, and is [several methods](compiler-codegen.md#a-function-as-several-methods): as one it is more than the JIT optimizes, and took 4 to
9 times as long.

## Other threads and the system in machine code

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
  A loop may wait for the handler of a [signal](linux-syscalls.md#signals) as well, for which the program looks before volatile loads. So where
  a loop stores something, a load is volatile if a branch of the loop goes by it and by nothing else that changes in the loop,
  such as a number that the loop counts, be it in a register or in memory. A loop that computes and loads the number of its
  rounds each time (`i < c->limit`) would take twice as long with volatile loads. Of a function that stores something, the
  loads are volatile that it gives back, for a loop of its caller. A loop that stores something does not see what a
  handler has written if it looks at another place in each round, through a table of flags for instance, or compares the flag
  together with a number that it counts (`stop & mask`, where the mask changes).
- **A system call** (`svc #0`) is the call of the C library's `__rilica_call_host`, or of `__rilica_syscall` where there is no
  C library ([The host of Linux system calls](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)), with `w8` and `x0` to
  `x5`. The other registers stay as they were.
- **The thread pointer** (`tpidr_el0`) is what `__builtin_thread_pointer` gives. It can be read and not set.
- **`dc zva`** makes 64 bytes zero, as `dczid_el0` says. The operations on caches do nothing: they are for code that a program
  writes, and it cannot write any here.
- Registers and operations that need a feature which the processor lacks (`dit`, `rndr`, `dc cvap`) are illegal instructions
  like others of such a feature (`A64Processor`). The counter of cycles is one too, since Linux does not let programs read it.

## The processor that a program finds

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
without (1.9 GB/s for blocks of 16 KB; native code for x64 with AVX-512 comes to 15.6 GB/s). Under Native AOT, pass
`-p:IlcInstructionSet=x86-64-v3%2caes` on x64 or `-p:IlcInstructionSet=apple-m1%2caes` on Apple Silicon when publishing
code that encrypts; otherwise the generated code checks before each round whether AES is supported (BoringSSL's
AES-128-GCM takes 1.9 µs for 1,350 bytes by default on x64, 0.7 µs with `x86-64-v3`, and 0.4 µs with both; on an Apple
M4 it drops from 0.42 µs to 0.18 µs, while `apple-m1` alone changes nothing).
