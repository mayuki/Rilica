# The compiler: values, vectors, optimization, and debug info (`Rilica.Compiler`)

*Part of the [Rilica design documentation](../design.md).*

## Values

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
[programs-benchmark.md](../programs-benchmark.md): the selects that a processor predicts well cost more that way than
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

The times are in [the benchmark](../programs-benchmark.md#packed-subtraction-and-jit-timing). (An assembly compiled before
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
the kernel's work that is `fork`'s, which runs 1.6% fewer instructions ([kernel.md](../kernel.md), Counted).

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

## Vectors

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
  | Under the JIT on x64 | 256, the default. A processor without AVX-512 calls methods for 512 bits: 256 take 0.89 times as long there over the paths of `image`, and 0.96 over those of `vector` ([programs-benchmark.md](../programs-benchmark.md)). One with AVX-512 gains by 512 in sums of bytes and loses in shuffles and products: 512 take 0.98 and 1.09 times as long over those paths. 128 take 1.05 to 1.16 times as long |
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
  the loop of scalars, on Wasmtime and on Node.js too ([programs-benchmark.md](../programs-benchmark.md)).
- **`tbl` of three or four vectors and `addhn`** as the instructions of Arm64, and `ld3` of a lane.
- **An address that a loop steps** (`p += 3`) in place of one that is computed from the counter at each turn: LLVM's back
  end does that after the IR, and the JIT only where the counter is scaled by a constant and nothing else.

## Inlining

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
| A function the IR says not to inline (`noinline`) or says seldom runs (`cold`), or that [must make a tail call](compiler-memory-and-calls.md#calls-that-must-be-tail-calls) | `NoInlining` | The JIT would inline the smallest of them by itself, and what it inlines counts against what else it can |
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

## Register globals

A variable of the program's state that is no part of its memory: the stack pointer, `current`, a CPU's interrupt
flags. They are static fields of `State`. The program names them in three ways, all found before code is
generated: module-level assembly (`.globaltype current, i64`), inline assembly (`global.get current`,
`global.set current`: what `arch/wasm` has), and calls of `rilica.global.get.NAME` and `rilica.global.set.NAME`.
Other inline assembly that the compiler knows is the empty templates of C and a few instructions
[of AArch64](compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64). The rest is translated from its machine code for AArch64
([Assembly in C](aarch64.md#assembly-in-c)) and an error for WebAssembly. An empty template is a
barrier, or hides values from the optimizer: each output, a result or in memory, has the value of the input that is tied
to it, wherever that is among the operands. An output without one has no value that anything says, and is an error.
Comments are taken out first, and a `;` is the end of a line, as for LLVM's assembler (`InlineAsm.Statements`), so a
template that only says what it is for (`"# forget that %0 is const"`) is an empty one.

## Atomic operations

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

## Where values are held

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
  four instructions. What several phis take from one block is computed there once. bzip2 runs a ninth fewer instructions to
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

## A function as several methods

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
- **Every method has the function's locals**, and a value has the same local in each. A part's method takes the arguments of the
  function that its code reads and, after them, the locals that hold something where it is entered and that it may read, or hand back,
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
  assembly's last class, named as the function with `$` and a number, and are not inlined.

A frame whose size is known only when the function runs (a variable-length array, `alloca`) is split as any other where the
stack is in the program's memory: the stack pointer is the program's, and a part may move it. With addresses of the host such
memory is the method's own (`localloc`) and gone when that returns, while the function may go on to use it. So a block that
allocates, and each block that dominates one, stays in the function's method. The loop of QuickJS's interpreter needs this
(`JS_CallInternal`, whose stack is an `alloca` at its start): without its parts a script of calls runs 26 times the instructions of
native code on Arm64, and 1.7 times with them, together with
[what is done for an interpreter's loop](#from-one-instruction-of-an-interpreter-to-the-next).

A function that [calls `setjmp`](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp) is not split, and neither is any function of an
assembly for Rulidot's host, which says of itself that its functions are whole.

A function of [machine code](aarch64.md#machine-code-for-aarch64-rilicaaarch64) that C calls is split like any other: its first method
notes where the machine's stack is and gives it back, and its parts, which it calls in between, go on with that stack. One that
only machine code calls is not where the program has a memory of its own, since it has no frame that the values could be handed
over in.

The limits are the JIT's where it compiles while the program runs; a compiler ahead (Native AOT, crossgen2) does
not apply them. An assembly that is only ever compiled ahead is better given `--whole-functions`: SQLite's paths
take 0.93 of their time then ([programs-benchmark.md](../programs-benchmark.md), Compiled ahead).

## The JIT's tiers

Nothing that the compiler writes says how the runtime is to come to a method's optimized code, so a method goes
the runtime's way: compiled without optimizing at first, counted where it is called often, and compiled again
with what was counted (the profile); a method that stays in a loop is taken over meanwhile by code compiled for
that loop (on-stack replacement). A method can be marked to be optimized when it is first compiled
(`MethodImplOptions.AggressiveOptimization`), which takes it out of all of that, the profile included. No method
is marked, for what the programs of [programs-benchmark.md](../programs-benchmark.md) showed (The JIT's tiers and a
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
([kernel.md](../kernel.md), Speed).

For a JIT-only run, the timing of call counting and loop replacement can also be varied independently.
[The measurements](../programs-benchmark.md#packed-subtraction-and-jit-timing) include a configuration that
changes both without disabling dynamic PGO. These settings affect the entire process.

## Where a `switch` goes

A `switch` of the IR is one of CIL, with a table of places, from ten runs of cases on (a run is cases that follow each other and go to one
place), if the values that have one lie close enough together. The JIT's code for one is a comparison with the table's length, a load from the table
and a jump to an address: nine instructions on Arm64 and seven on x64. So fewer runs are comparisons, of which each halves what is
left (`FunctionCompiler.EmitSwitchRuns`): two or three find one of four. LLVM makes a table on AArch64 from ten on too. A
run at the end of what the comparisons before have left is one comparison and not two, and where the program says that there is no other
value (`default: __builtin_unreachable()`) the last run is not asked for (`SwitchInst.IsAlwaysACase`: LLVM's `unreachable` says so, while
WebAssembly's is a trap). Zstandard's search for matches asks at each position which of four
hashes it uses: with this 3% fewer instructions run there.

## A jump to the address of a block

GNU C has the address of a label (`&&label`, LLVM's `blockaddress`) and a jump to one (`goto *`, `indirectbr`), by which
interpreters go from the code of one instruction to that of the next. CIL has no address of a place in a method, so a
block's address is a number: 1 for the first block of the function whose address is taken, 2 for the next, and so on
(`BasicBlock.Number`), and the jump is a `switch` over them. The numbers are given as the addresses are met when the module is
read, since the program's data holds them; blocks whose address nothing takes get none, so the table has no gaps. No address
is null, and the difference of two, which some programs keep in their tables instead, is that of the numbers. Another value
than the address of one of the blocks that the jump names is undefined in C. Here it is a trap, unless its lower 32 bits are such
an address: those are what the `switch` looks at.

## From one instruction of an interpreter to the next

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

## The registers of an interpreter's loop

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

## The registers around a call that a loop seldom makes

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

## A branch on two conditions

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
([kernel.md](../kernel.md), Counted).

## A branch on a comparison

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
what a system call runs it is 0.2 to 0.7% ([kernel.md](../kernel.md), Counted), and the comparison that jumps is
none of it: the JIT made the same code of both, and that part is the size of the CIL.

## The lines of the source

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
