<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# The compiler: values, vectors, optimization, and debug info (`Rilica.Compiler`)

*Part of the [Rilica design documentation](../design.md).*

## Values

| IR | CIL |
|---|---|
| Integer up to 32 bits | `int32`; bits above its width are undefined until an operation inspects them |
| 33-to-64-bit integer | `int64` |
| Pointer | `int64`, or `int32` in 32-bit-pointer programs ([The width of a pointer](compiler-memory-and-calls.md#the-width-of-a-pointer)) |
| 65-to-127-bit integer | `System.UInt128`, via helpers |
| 128-bit integer | Two `int64` values; `System.UInt128` for arguments, return values, and helper operations |
| Integer wider than 128 bits | One `int64` per 64-bit word |
| `float`, `double` | `float32`, `float64` |
| `half` (`_Float16`, `__fp16`) | `int32` holding the 16 raw bits; widened to `float32` during arithmetic |
| `fp128` (`long double` on WebAssembly and AArch64) | `System.UInt128` holding the raw bits, via helpers |
| Pair from an overflow intrinsic or `cmpxchg` | Two locals |

Narrow integers are extended only where an operation requires it (`Extension`): comparisons, divisions, right shifts,
widening conversions, and arguments or results marked `zeroext` or `signext` in IR. Values already known to be extended
(loads, comparisons, extensions) are not re-extended, nor are phis whose incoming values all have zero upper bits
(`FindZeroExtendedPhis`). Because a loop phi feeds back into itself alongside other inputs, all phis are optimistically
assumed zero-extended first, and any phi receiving a non-zero-extended value is eliminated iteratively until fixed point.
Previously, a loop carrying a loaded byte (such as the two in zlib's match search) re-extended it on every iteration.
Because a boolean (`i1`) is 0 or 1, sign-extending it (`sext i1`, used by branchless selects) is just negation: two
fewer instructions on Arm64 than shifting up and down plus widening.

**Signed 8- and 16-bit numbers in loops.** Some loops follow a table of `short` values that lead to other entries (the
chains of libdeflate's match finder, LAME's Huffman trees). In IR, the loaded number is a narrow phi that is
sign-extended to 64 bits wherever it is used. The JIT needs two instructions for that (`sxth`, `sxtw`), and they sit
between one load and the next that depends on it. In host-addressed mode, `NumbersHeldWide` widens such phis: loads
extend as they load (`ldrsh`), other incoming values are extended where they are computed, equality and signed
comparisons compare the wide values, and remaining users truncate, which costs nothing. Phis that feed each other are
widened together, and only if this removes more than 1.5 times as many extensions as it adds, by estimated block
frequency and as if all were held with 64 bits. Unsigned phis are left alone, because loads leave zeros above them: when
the pass also covered them and phis of 32 bits, libdeflate executed 3% more instructions.

Phis that feed each other have the same width:

- **64 bits** if all their loads use a pointer with or without a constant offset (LAME). The JIT extends in such a load.
- **32 bits** if one of the loads has an indexed address (libdeflate), for which the JIT needs a second instruction to
  extend to 64 bits (`Lowering::ContainCheckCast`). Additions and addresses extend a 32-bit number themselves
  (`add x, x, w, sxtw`), and a masked index (`next[i & 32767]`) is masked before it is extended, so only the mask is
  between two loads.

On an Apple M4, holding the numbers with 64 bits took libdeflate at level 9 to 0.91 of its previous time, at level 6 to
0.97, and LAME's decoder to 0.98. With 32 bits instead of 64, libdeflate takes 0.88 of the time at level 9 and 0.95 at
level 6. On x64, the time changes by at most 3%.

**Unsigned 32-bit numbers that are also widened.** Match finders load a position with 32 bits, add it to an address with
64 bits, and compare it later. The load already leaves zeros in the upper half of its register, but the JIT does not
know this if the number is used again later. x64 then needs another instruction (`mov ecx, ecx`) and another register.
In host-addressed mode, `WidenedWhereMade` therefore widens such numbers directly after the instruction that makes them,
and other uses truncate, which costs nothing. It applies only to loads and to masks with a nonnegative constant, and not
to numbers that a phi takes, which would need a copy. The JIT does not know that sums and shifts leave zeros too, and
adds a `mov w, w` on Arm64, where addresses accept a 32-bit index anyway: with those included, Zstandard's
`ZSTD_encodeSequences` executed 2.8% more instructions.

The number must be widened in the block that makes it. Extensions in other blocks gave nothing, and with those that
seldom run included, QuickJS's loops took 1.17 times as long on x64. The block must also be entered with at most 16
integers and pointers: x64 has 14 registers for them, and some values are not needed for long. With more, the change
saves no register but alters which values the JIT keeps in the stack frame, on Arm64 too: Zstandard's decoder (21
values) had 94 loads from the stack frame instead of 77, and took 3% to 4% longer on an Apple M4 although it executed
1.3% fewer instructions.

**32-bit numbers computed with 64 bits.** A compressor's loops keep the number of bits in their buffer, or a position,
in an `unsigned`, compute it from other such numbers, and widen it. Unless the number comes directly from a load, the
JIT does not know that its upper half is zero already, and adds a `mov w, w` on Arm64 for each widening that no other
instruction includes. In host-addressed mode, `WideComputations` computes such numbers with 64 bits from the start. It
takes all phis, logical operations, selects, shifts by constants, sums, and products that are computed from each other,
and includes a sum, a product, or a left shift only if its largest possible value (`MostOf`) fits in 32 bits, so that
the upper halves stay zero. Where 32 bits are needed, uses truncate, which costs nothing except for a phi outside the
group, which then needs a copy. A widening that makes a pointer stays, because a call recognizes the lower half of a
function's address by it ("WebAssembly objects" under
[Pointers to functions](compiler-memory-and-calls.md#pointers-to-functions)).

A group is changed only if its loops widen numbers at least once per call of the function, and if this removes more than
1.5 times as many widenings as it adds widenings and copies, by estimated block frequency. A group that takes a
parameter of the function stays unchanged. Widenings that cost nothing are not counted: shift counts, which have 32 bits
in CIL, and operands that Arm64's additions, subtractions, and byte addresses widen themselves. Neither are indices that
only one load or store of a whole array element uses: the access usually widens them, but not if the JIT evaluates the
index first ("Pointer-chasing indices" under [In loops](#in-loops)). Without these limits, functions that gain nothing
get other registers, which can cost time (QuickJS's sort took 1.27 times as long on an Apple M4). The same pass widens a
byte or 16-bit number in a loop directly after its load if it is needed with both 32 and 64 bits, or with 64 bits in
another block. Zstandard's `ZSTD_encodeSequences` executes 0.86 of its previous instructions on Arm64 with this, and
compression at levels 1 and 3 executes 0.967.

**Shift counts.** Decoders keep several fields in one table entry, with a code's bit length in the lowest byte, and
consume the bits with `bits >>= (uint8_t)entry`. Processors use only the lower 5 or 6 bits of a count, and in IR a shift
by a count that is not less than the width has no defined result. `CountsOfShifts` therefore replaces a zero extension
or a mask that keeps at least those bits (`& 255`) with `& 31` or `& 63`, which the JIT removes
(`Lowering::LowerShift`); it does not remove a conversion to a byte. This is done only if nothing but
shifts uses the count. It removes an instruction between one table lookup and the next: on an Apple M4, libdeflate
decompresses in 0.91 of its previous time. On x64, the time stays the same.

**Non-power-of-two integer loads and stores.** clang loads adjacent bit fields at once—for example, a 12-byte DNS
header as `i96`. Such integers must be loaded and stored using only their exact bytes, because trailing bytes may belong
to another object or an unmapped page. A 5-to-7-byte integer uses overlapping first and last 4-byte accesses
(`Ops.LoadBytes`), 9 to 15 bytes use overlapping first and last 8-byte accesses (`Ops.LoadBytes128`), and 3 bytes use
2 bytes plus 1 byte (two moves and a shift). Copying into a local and reading it whole uses as few instructions, but
forces the CPU to wait until both parts are in cache, stalling color-lookup loops on every iteration.

**Integer intrinsics** (bit counts, `bswap`, funnel shifts, saturating arithmetic, overflow-checking arithmetic) are
supported for every width up to 128 bits. clang synthesizes them from plain C based on semantics rather than target
hardware: a 6-byte big-endian header field becomes `llvm.bswap.i48`, and a bit-counting loop over `__int128` becomes
`llvm.ctpop.i128`. Non-CIL widths run on the next wider CIL type with upper bits cleared before or after: `i48` `bswap`
reverses 64 bits and shifts right by 16. Products of 33 to 63 bits can exceed 64 bits, so overflow checks use 128-bit
arithmetic.

**Conditional selects.** A `select` emits a branch over an assignment: the false value is stored into a local, and when
the condition holds, the true value overwrites it (`FunctionCompiler.EmitSelect`). The JIT lowers this to a conditional
move for integers and pointers, and only outside loops; inside loops it keeps the branch because a conditional move can
serialize iterations (`optIfConversion`, "Skipping if-conversion inside loop"), and the JIT has no other path to emit
one (some in-loop selects use arithmetic instead: "Branchless selects in loops" under [Where values are
held](#in-loops)). This matches the code the JIT produced when inlining the old `Ops.Select32` helper, but everywhere:
once a method hits the JIT's local limit, it stops inlining helpers ("The JIT's limits" under [Inlining](#inlining)),
which previously turned `select` into a call in the largest functions. All three operands are evaluated before the
branch because an inline operand may be a call. 32- and 64-bit `llvm.umin`, `umax`, `smin`, and `smax` compile the same
way, and constant-count funnel shifts (`llvm.fshl`, `fshr` with two values) compile to two shifts and an `or`. 8- and
16-bit min/max are branchless: the 32-bit difference is masked by its sign (`d = a - b; min = b + (d & (d >> 31))`).
These operate on image pixels and audio samples whose ordering is unpredictable; a 9-point sorting filter runs in 0.35
of its previous time.

The target local is the value's own local (`FunctionCompiler.TryEmitChoice`), and selected values are never evaluated
inline at their use ([Where values are held](#where-values-are-held)). The JIT spills non-empty evaluation stacks across
branches (`impImportBlock`, "If the stack is non-empty, we might have to spill its contents"), and sharing one select
local across a method creates a variable with many definitions. When the target local already holds one of the two
operands (as in a conditionally assigned variable), only the other operand is assigned. An inline operand goes through a
per-method scratch local (`RentScratch`), as does the result when an operand reads from the result's own local. Split
method parts never pass shared scratch locals across boundaries.

A `select` between two conditions that is not branched on (`select a, true, b`, emitted for `a || b` when `b` might be
poison) compiles to `or` or `and`: both inputs are already evaluated, avoiding a data-dependent branch; the JIT emits
conditional comparisons (`ccmp` on Arm64). libwebp uses this to test whether any of 16 coefficients exceeds the fast
quantization threshold.

A completely branchless select (`f ^ ((t ^ f) & -c)`) was benchmarked across [programs-benchmark.md](../programs-benchmark.md)
and produced no net gain: well-predicted selects cost more than unpredictable ones save.

**Floating-point selects.** The JIT compiles every choice between floating-point values to a branch, even outside loops
(`optIfConversion`, "SELECT of type float"), while LLVM's backends use `fcsel`. In host-addressed mode,
`ChoicesWithoutJumps` therefore turns a `select` between two `float` or two `double` values into a vector `select` if
its condition is an `fcmp` of the same or a narrower type, whose operands are then widened. Scalars are in vector
registers anyway, so without widening `x > y ? a : b` takes two instructions on Arm64 (`fcmgt` and `bsl`), as many as in
native code (`fcmp` and `fcsel`). If one of the values is +0.0, the mask alone gives the result (`and` or `bic`), as it
does for every vector `select` with zeros. On an Apple M4, Vorbis encodes in 0.88 of its previous time and LAME in 0.95.
With any other condition, the `select` remains a branch: the mask of a wider comparison has another width, and that of
an integer comparison would have to be moved into a vector register. The exception is a `select` in a loop between a
value and its negation (`bit ? -x : x`, as decoders apply sign bits): the condition is computed as a sign bit (as in
"Branchless selects in loops" under [Where values are held](#in-loops)), moved, and combined by `xor`.

**Unsigned saturating subtraction** (`llvm.usub.sat`, generated from `a > b ? a - b : 0`) for widths under 64 bits
computes the 64-bit difference masked by its inverted sign (`d & ~(d >> 63)`); for 64 bits, it masks with a comparison
(`d & ((a < b) - 1)`). A branch here is data-dependent: zlib adjusts every position-table entry this way when sliding
its window, and `deflate` at level 1 takes 0.80 of its previous time without the branch. Unsigned saturating addition
(`llvm.uadd.sat`) works the same way, clamping to all ones.

**Signed saturating arithmetic** (`llvm.sadd.sat`, `llvm.ssub.sat`, generated from C 32-bit clamping and scalar
`vqaddq_s32` relatives) branches around the clamp limit: `s == (long)(int)s ? s : (s >> 63) ^ int.MaxValue`, where `s`
is the 64-bit sum. Overflow is rare, so the branch predicts well. A 64-bit sum overflows when its sign matches neither
operand. Previously these called a helper using .NET's `Int128` (~30 instructions), accounting for one seventh of Opus
speech encoding. `llvm.fptosi.sat` and `llvm.fptoui.sat` to 32 or 64 bits map directly to .NET conversions (`conv.i4`,
etc.), which saturate and yield 0 for NaN since .NET 9.

**Packing adjacent saturating subtractions into vectors.** Unrolled loops over unsigned shorts
(`*p = *p > by ? *p - by : 0`, as in zlib) contain several adjacent saturating subtractions. When targeting a platform
without SIMD, clang emits scalar code even though the host CPU handles eight at a time. `SubtractionPacking` detects
these before compilation and replaces them with vector IR, which compiles normally ([Vectors](#vectors)). Each element
is a 16-bit load, `zext`, `llvm.usub.sat.i32`, `trunc`, and store to the same address, each used only by the next.
Groups of eight, four, or two pack into one:

```text
load <4 x i16>, llvm.usub.sat.v4i16, store <4 x i16>
```

- **Adjacency analysis.** Each target and clang version writes addresses differently. For wasm32, clang unrolls 4x using
  pointer minus 2, 4, 6, and 8. For scalar AArch64, it interleaves two iterations using the loop counter (`last - 2 * i`
  and `last + (~i << 1)`). Addresses are decomposed into linear sums of scaled values plus a constant (`getelementptr`,
  `add`, `sub`, `mul`, `shl`, and `xor` with -1); addresses with identical variable terms are separated by their constant
  difference.
- **Aliasing and subtrahend.** Nothing else may touch memory between the first load and last store except the other
  non-overlapping elements of the pack. All elements share the same subtrahend, clamped to 65535 (which still zeroes
  every element). In single-block loops, the subtrahend vector is hoisted before the loop.
- **Fault equivalence.** Packed code reads and writes the exact same bytes as the scalar code, preventing new faults.
  Addresses must not wrap between neighbors: 32-bit pointers require `inbounds`, host addresses do not wrap, and 64-bit
  linear-memory programs (kernels) are left unpacked because a masked pointer could lie at the end of memory with its
  neighbor wrapped to the start.
- **Concurrency.** Other threads may observe reordered or combined accesses, as allowed for non-atomic code. Volatile
  and atomic accesses are untouched.

Benchmark times are in [the benchmark](../programs-benchmark.md#packed-subtraction-and-jit-timing). (Assemblies compiled
before this pass call `Ops.SubtractSaturate16x4`.)

When the target supports SIMD, clang vectorizes the loop itself but leaves C-level artifacts: widening shorts to 32 bits,
subtracting and truncating, and reversing each vector on load and store in backward loops. LLVM's backends eliminate both,
and `VectorNarrowing` does the same before wide-vector lowering: saturating subtractions on widened elements narrow to
the source width (clamping the subtrahend to the narrow maximum), and element-wise ops between two vector reversals drop
both reversals. zlib's loop drops from 48 to 12 instructions per 16 shorts, matching native code.

**Rotations.** C has no rotate operator, so LLVM lowers `(x << n) | (x >> (32 - n))` to `llvm.fshl` with the same value
for both words. This compiles to `BitOperations.RotateLeft` or `RotateRight` (`Ops.RotateLeft32`, ...), which the JIT
emits as a single hardware rotate. The general two-word helper (which must return the first word on a zero shift)
produced two shifts, an `or`, and surrounding copies: a kernel has 1,900 rotations (hashes, checksums, ciphers),
reducing kernel code size by 0.18% instructions and `fork` execution by 1.6% instructions ([kernel.md](../kernel.md),
Counted).

**128-bit integers.** `System.UInt128` is a struct whose operators are methods, and the JIT stops inlining when a
function has many of them. That happens precisely where C uses 128-bit integers: multiplying two 255-bit signature-curve
numbers uses 25 `uint64_t` products in `unsigned __int128` plus their sums, leaving most operators as calls. Before
compilation, `IntegersOfTwoWords` splits each `i128` into two 64-bit words: addition becomes two adds plus a lower-word
comparison for the carry; constant shifts shift whole words then remaining bits; the upper word of a widened value is
zero or its sign, and operations with zero simplify away; multiplication uses `Math.BigMul` on the lower words (`mul`
and `umulh` on Arm64) plus only non-zero cross terms; a load becomes two loads. Unused halves (like the lower word of a
product when only the upper word is needed) are dropped.

Values are reassembled by writing both words through the address of a local, which needs no inlining, for arguments,
return values, and operations that remain helpers: division, floating-point conversions, intrinsics, and conversions
to/from other integer widths; helper results are split again afterward. On Arm64, libsodium signatures and key exchange
execute 0.5 to 0.6 of their previous instruction count (1.41 to 1.49x native). Because CIL has no carry flag, a 128-bit
addition takes five instructions vs. two natively (`adds` and `adc`). Most sums accumulate four or more numbers (partial
products for one limb), so carries can be recovered in bulk at the end: alongside summing the lower words, subtract each
lower word without its lowest *k* bits from 0 and add the lower-word sum without its lowest *k* bits. Dropped carries
leave a multiple of 2^(64 - *k*) missing, while the omitted bits contribute less than 1 per summand, so the top *k* bits
hold the negated carry count. This costs three instructions per summand (Arm64 folds the shift into subtraction). A
limb-to-limb carry-in does not count toward the four-summand threshold because limbs wait sequentially on one another:
with three products plus a carry-in, the longer critical path costs more than the instruction reduction saves (Poly1305:
2% slower on Apple M4).

LLVM places all products in such functions before the first sum, relying on its backend to reschedule; the JIT preserves
input order, spilling 24 words of the 25 products to memory. Moving each product to its first sum use brings Arm64
signatures and key exchange to 1.20 to 1.26x native instructions, in 0.90 to 0.92 of the previous time on an Apple M4.

Unsigned divisions call `Ops.Divide128` and `Ops.Remainder128`. C mostly uses them for long division by a single word,
where the upper word of the dividend is the remainder of the previous step and therefore less than the divisor. The
quotient then fits in one word, and `WideDivision` computes it with x64's `div` instruction or, on Arm64, which has no
such instruction, with two 64-bit divisions. If the upper word is not less than a one-word divisor, it is divided first;
if it is 0, one 64-bit division is enough. .NET marks `X86Base.X64.DivRem` as experimental, so `WideDivision` tries it
once and uses 64-bit divisions if a later version no longer has it. Divisions by two words and signed divisions use the
operators of `UInt128` and `Int128`. `UInt128`'s operator uses `div` too, but .NET 11 inlines it only with profile data
and otherwise, as with Native AOT, returns the quotient and the remainder through memory. Without profile data, on an
x64 cloud machine with .NET 11, LibTomMath writes decimal numbers in 0.43 of its previous time, and mpdecimal computes
pi in 0.83. With profile data, or with .NET 10, there is little difference.

**Integers wider than 128 bits.** Neither WebAssembly nor AArch64 C supports them directly (clang caps `_BitInt` at 128
bits), but LLVM creates them from vectors: after `--lto` inlining, extracting part of a `<32 x i32>` becomes bitcasting
to `i1024`, shifting by 928, and truncating to `i64`, or slicing four `i256` values (Zstandard at `-O3`). LLVM also
creates an `i256` shifted by 128 for the upper half of a 128-bit product computed from four smaller products (Rust's
standard library printing `u128`). Before compilation, `FunctionLowering` splits such integers into 64-bit words like
aggregate leaves: parameters, loads, phis, `select`, and bitwise ops operate per word; bitcasts extract or insert words
from/into vectors; constant shifts move whole words then remaining bits, while variable shifts step by 1, 2, 4, ...
words; addition and comparison propagate word by word (`WordArithmetic`, shared with 128-bit integers); schoolbook
multiplication skips words known to be zero (such as most of a constant or the upper half of a widened value). Results
are usually truncated to a few words, dropping unused upper calculations. Constants use their raw bytes (`ConstantBytes`).
Divisions, floating-point conversions, `switch`, and intrinsics on wider-than-128-bit integers report unsupported
errors; none have been observed.

**128-bit floating point (`fp128`).** CIL has no binary128 and .NET has no type for it, so `fp128` is represented by its
128 raw bits and every operation calls the runtime (`SoftFloat`). It implements full IEEE 754 arithmetic: the four basic
operations, remainder, square root, `fma`, integer roundings, comparisons, and conversions to and from every other
numeric type. The significand sits in two 64-bit integers with the leading bit at the MSB and lower bits ORed into the
LSB, ensuring single rounding to nearest. Addition takes 10 ns and division 20 ns on x64, compared to 1 ns for `double`.
Nothing allocates except `fma` and square root, which use arbitrary-precision integers (rarely used; when all operations
did so, the others were 100x slower). musl uses `long double` in every double-to-string and string-to-double conversion
(`printf`, `strtod`), so this governs AArch64 numeric I/O speed; wasi-libc converts and prints doubles without it.

Each format is a type (`IBinaryFormat`, exposing significand digits and exponent bit count as static members), and the
arithmetic is generic over it so the JIT and Native AOT compile those parameters as constants. This also enables
testing: the same code with `double`'s format is checked against hardware `double`, and 128-bit arithmetic is checked
against arbitrary-precision integers (`QuadArithmeticTests`) and libgcc/glibc (conformance program `quad.c`). Native
backends call compiler-rt for these operations; Rilica links nothing from compiler-rt. Other targets' `long double`
formats and `bfloat` are unsupported.

**16-bit floating point (`half`).** CIL has no `half`, and .NET's `Half` is a struct whose operators convert to `float`
and back. Rilica does the same directly: `half` is stored as its 16 bits, and before compilation every operation is
lowered to `float` between two conversions (`FunctionLowering.Halves.cs`). For a single operation this is exact: `float`
has more than twice `half`'s significand digits, so rounding a sum, difference, product, quotient, or square root to
`float` then `half` produces the same result as single rounding. `fma` and AArch64 reciprocal/rsqrt steps (`vrsqrts_f16`,
`vrecps_f16`) need more precision than `float` provides and run in `double`. Each operation rounds individually, as C
requires for `_Float16` on targets with hardware fp16 (and as LLVM emulates on targets without it). Scalar half/float
conversions use .NET's conversions, which RyuJIT compiles without branches. Because .NET lacks vector conversions
(`Vector128<Half>` is unsupported), the runtime computes them with integer vector ops (`Ops.Halves.cs`, ~20 instructions
per vector); NaNs preserve their payload bits and become quiet, matching AArch64 `fcvt`. `double`-to-`half` uses single
rounding (in vectors, via round-to-odd `float`). `<math.h>` functions call float equivalents (`sinf` for `llvm.sin.f16`).
On WebAssembly, clang supports half only in memory (`__fp16`) via intrinsics (`llvm.convert.from.fp16`), lowered to the
same conversions.

**`<math.h>` functions.** Exact operations compile to .NET methods: `sqrt`, `fabs`, `fma`, rounding functions,
`copysign`, min/max, `ldexp`, `lrint`, saturating conversions (`llvm.fptosi.sat`), and classification
(`llvm.is.fpclass`). `llvm.powi` multiplies in compiler-rt's order so its last bit matches. Inexact functions (`sin`,
`exp`, `log`, `pow`, ...) call the linked C library when present
([The linker](ir-and-linker.md#the-linker-rilicalinker)), giving identical, host-independent digits matching WebAssembly
runtimes. Without a C library, they fall back to .NET's `Math` (host-dependent last digit). For `fp128`, only the C
library is available; without it, the intrinsic is reported as unsupported.

**Scalar conversions, roots, and roundings on x64.** `cvtss2sd`, `cvtsd2ss`, `sqrtss`, `sqrtsd`, `roundss`, and
`roundsd` copy the upper part of their result from an extra operand. For this operand the JIT names the destination
register (`genFloatToFloatCast`, `genIntrinsic`, and `genIntrinsicRoundOp` in `codegenxarch.cpp`), so the instruction
can wait for that register's previous value: in a loop often for the previous iteration, including its divisions. Which
of them wait depends on the CPU: all six do on an Intel Xeon (Emerald Rapids), and only `cvtsd2ss` and `sqrtss` on a
Ryzen 7 255. The runtime (`Ops.ScalarFloats.cs`) passes a zeroed vector for this operand, and rounds a whole vector
(`roundpd`), which has no extra operand. Clang names the source register instead. In C#, this uses the value twice and
costs the JIT one more local per call, so it stops inlining the helpers earlier in functions with hundreds of them. On
that Xeon, encoding LogLuv in libtiff takes 0.56 of its previous time, Little CMS's `float` transform 0.70, and Opus
speech encoding 0.90. Conversions from integers are not affected, since the JIT clears the register first. Arm64's
instructions have no such operand.

## Vectors

An LLVM vector (`<4 x i32>`, a clang-vectorized loop, or a `vector_size` type) maps to a single CIL value:
`Vector128<T>`, `Vector256<T>`, or `Vector512<T>` from `System.Runtime.Intrinsics`. Operations invoke their operators
and static methods on `Vector128`, `Vector256`, and `Vector512`, which the JIT compiles to hardware SIMD instructions
where available and lowers to narrower vectors or scalar code otherwise (`FunctionCompiler.Vectors.cs`). Compilation
does not query the build machine, so one assembly runs everywhere. The module target does not matter either: clang
produces vector IR for WebAssembly with `-msimd128`, and vectors wider than 128 bits when source types or vectorizer
settings request them.

| IR | CIL |
|---|---|
| 8-, 16-, 32-, or 64-bit integers | Narrowest of the three containers holding all elements, over `byte`, `ushort`, `uint`, or `ulong` |
| `float`, `double` | Same container, over `float` or `double` |
| Pointers | Integers of pointer width |
| `i1` (comparison results) | All-ones or all-zeros elements matching the compared element width |
| Wider than `--widest-vector` (default 256 bits) | Multiple vectors of that width (the last may be narrower) |
| `fp128`, and integers of any other width | One scalar value per element |

### Representation

- **Vectors narrower than their container** (`<2 x i32>`, `<3 x float>`, `<4 x i8>`) occupy the lower lanes; upper lanes
  are undefined. Element-wise ops may leave arbitrary values there, while whole-vector ops (reductions, mask extraction,
  loads, stores) inspect only the active lanes. Loads and stores access only the vector's exact bytes using
  hardware-sized moves: 48 bytes as 32 + 16, and 12 bytes as 8 + 4. (Previously these went through a local with a block
  copy, stalling the CPU waiting for written pieces before reading them whole, which dominated pixel loops.)
- **Unsigned element storage.** Vector elements are stored unsigned; signed operations (comparisons, arithmetic right
  shifts, divisions, sign extensions) reinterpret the bits as signed via `As` at zero instruction cost.
- **`i1` vectors** use the same lane width as the compared elements, matching `ConditionalSelect` and hardware
  instructions. `PlanMaskLanes` chooses each mask's lane width before codegen (comparisons and truncations from their
  operands; `and`, `or`, `xor`, phis, and `select` from theirs), sign-extending or narrowing whenever a mask is used at
  another width. A `bitcast` to an integer (`i16`) uses `ExtractMostSignificantBits`. Because every lane is all-ones or
  all-zeros regardless of width, bit-count, shift, saturating, and division intrinsics on `i1` vectors
  (`llvm.ctpop.v16i1`) lower to their boolean equivalents rather than lane arithmetic, and a sum reduction checks whether
  the true-lane count is odd.
- **Single bits of a vector.** LLVM rewrites `trunc i8 (extractelement <8 x i8> %v, 3) to i1` to
  `extractelement (bitcast <8 x i8> %v to <64 x i1>), 24`. This occurs in Rust programs that compare eight `bool` fields
  of a struct at once and then test them one by one. Such bitcasts are otherwise [unsupported](#vector-limitations), and
  the `i1` vector would be eight times as large as its source. `BitsOfVectors` therefore extracts the element that
  contains the bit, shifts it if the bit is not the lowest, and truncates it. Only constant indices are handled; the
  rewrite creates no others.
- **Non-standard element widths** also arise from C: clang reads a struct of three `uint16_t` as one `i48`, producing
  vectors of `i48` in color-lookup loops, and loops over `_BitInt(12)` produce `<8 x i12>`. These compile element by
  element. Loops are no slower than scalar code when only some values use such widths, and 1.5x slower when all do
  (`_BitInt(7)`). Sub-byte widths are not loaded or stored (C never generates them).
- **Vector storage and signatures** match other values: typed locals, or the CIL evaluation stack between producer and
  consumer. Functions may accept and return vectors, except exports called by Rulidot's host (whose signature format has
  no vector type).
- **Direct calls** cover arithmetic, bitwise ops, shifts by a constant, comparisons, `select`, width and integer/float
  conversions, min/max, saturating sums, `abs`, `sqrt`, roundings, `fma`, sums and other reductions, element
  extract/insert, and `shufflevector` splats, slices, concatenations, or 1- or 2-vector `Shuffle`. Container width
  changes use `GetLower`, `GetUpper`, `ToVector256Unsafe`, and similar methods. Operators are used whenever available:
  `Vector128.Add` and similar static methods are ordinary methods the JIT must inline, so in a method with hundreds of
  them it hits its inlining limit and emits calls, whereas operators are recognized directly.

### Shuffles, loads, and stores

- **Shuffles** are emitted per 128-bit output chunk using single-instruction patterns where possible (`ShufflePlan`,
  `Ops.VectorShuffles.cs`): interleaving (`punpckl`, `zip1`), deinterleaving (`packuswb` on masked lanes, `uzp1`),
  transposes, sliding extraction across two vectors (`palignr`, `ext`), half-vector mixes (`shufps`), and positional
  blends. Any other shuffle uses `Vector128.Shuffle` with constant indices per contributing 128-bit input and combines
  the results. A single-vector shuffle interleaving halves becomes a self-shuffle (`Ops.VectorPermutes.cs`), and any
  other two-vector shuffle becomes one `tbl` on Arm64. Beforehand, `ShuffleCombining` merges consecutive shuffles:
  `arm_neon.h` intrinsics often emit two or three IR shuffles (`vtrnq_s32`, `vcombine` of two `vget_low`) with
  intervening bitcasts, and truncating a vector of 128 bits or less is also a shuffle. It traces byte-level data flow
  from at most two source vectors and skips merging when the combined form uses no fewer instructions. Bitcasting a
  vector to an integer and inserting it into lane 0 of another vector also folds as a shuffle: newer clang versions
  represent 1-element vectors (`int64x1_t`) this way, which previously round-tripped through a general-purpose register.
  Extracting the upper half is left untouched when all consumers widen its elements, because widening instructions read
  the upper half directly (`uxtl2`, `uaddw2`)—avoiding a cross-vector slide. Shuffles wider than 128 bits emit both
  full-width and per-128-bit code gated on `Vector256.IsHardwareAccelerated` (`EmitByWidth`), which the JIT folds at
  compile time; without hardware 256-bit vectors (such as on Arm64), `Vector256.Shuffle` falls back to a scalar loop.
- **3- and 4-element interleaved structures** (`VectorGroups`, before lowering, while vectors are whole). Image loops
  read 64 bytes and extract every fourth byte per color channel via full-vector shuffles, then re-interleave on store.
  LLVM emits `ld4`/`st4` on AArch64 and tailored shuffles on x64. Here all channels are deinterleaved together in shared
  steps: remaining operations load and store 128-bit chunks, permute lanes, and join pairs and halves (`ElementGroups`).
  Single-point column accesses (`ld4`/`st4` of a lane) read or write 16-to-64-bit integers first (`PointLanes`). Whole
  point loads and stores with no other uses become `Ops.VectorLoadPoints` and `Ops.VectorStorePoints`: Arm64 emits
  `ld3`, `ld4`, `st3`, and `st4` (where shuffles took three to four times as many instructions), while other CPUs run
  the same shuffles as before. `VectorGroups` matches clang-vectorized loops, and lowering reuses them for `arm_neon.h`
  intrinsics, including single 3-element point stores (`st3` of a lane, `Ops.VectorStorePoint`).
- **Adjacent 64-bit vector stores** are merged into one 128-bit store (`JoinedStores`, host-addressed mode). Many x64
  CPUs forward store data only from a single store, so loading a full coefficient row written in two halves stalls
  waiting for both (an Apple M4 does not stall and still saves an instruction). The JIT pairs consecutive stores into
  `stp`, but here the second value is computed in between. Arm64 emits a paired-register store
  (`Ops.VectorStoreHalves`); x64 combines the halves first.
- **Single-element memory transfers** bypass general-purpose registers (`pinsrw`, lane `ld1` and `st1`) when unshared,
  and stay in place if immediately followed by a store. Broadcast scalars are not pre-splatted into a vector.
- **Scalar into lane 0** (loads, `insertelement` into undef). The other lanes are meaningless, but `CreateScalarUnsafe`
  of an integer is a lane insertion on Arm64 (`ins`), which waits for the register's previous value: in a loop, for the
  previous iteration. In vectors of up to 128 bits, 64-bit integers therefore go through a `double` (`fmov`), loads of 4
  and 8 bytes through a `float` or `double` (`ldr`), and smaller integers go to all lanes (`dup`, `ld1r`;
  `Ops.VectorOfFirst`, `VectorLoadFirst8`, `VectorLoadFirst16`). On x64, all of these are the same instructions as
  `CreateScalarUnsafe`.
- **Extracting lane 0 as an integer** uses `Ops.VectorFirst`, calling `Sse2.ConvertToInt32` explicitly rather than
  `ToScalar` or `GetElement`. The .NET 10.0 x64 JIT miscompiles `Vector128.CreateScalarUnsafe(x).AsInt64().ToScalar()`
  on a register-resident `double` to `mov rax, xmm0` (moving the wrong register); because small vectors are read as
  floating point, unoptimized copies between variables were corrupted. .NET 11 fixes this. Variable-index `GetElement`
  collapses to `ToScalar` when the JIT sees index 0, so small vectors shift the whole vector and extract as an integer,
  while larger vectors read from memory (`Ops.VectorElement`). Indices are clamped within vector bounds because LLVM
  allows out-of-bounds indices on unused results without throwing.

### Narrowing, widening, and sums

- **Widening idioms** (`VectorIdioms`, `Ops.VectorProducts.cs`). IR lacks a 16×16→32-bit vector multiply, expressing it
  as `mul` on widened vectors (two 32-bit multiplies on x64, ten cycles each). This pass detects and lowers them to
  16-bit multiplies (`pmullw` + `pmulhw`, or `pmaddwd`; `smull` on Arm64), along with high-half products (`pmulhw`),
  AArch64 rounding products (`vqdmulh`, `vqrdmulh`), and saturating narrowing (min + max + truncation → `packsswb`,
  `packuswb`, `sqxtun`). Upper-half products read upper halves in place (`punpckh` of the same two products; `smull2`).
  Sums of two products fuse into one operation (`pmaddwd` on interleaved operands; `smull` + `smlal`), including with a
  rounding constant or a subtracted second product whose constant sign can be flipped. Halving sums (with or without +1
  rounding) lower to `pavgb` or `pavgw` (`urhadd`, `uhadd`).
- **Multi-step widening (4x or 8x)** into multiple vectors (`zext <16 x i8> to <16 x i32>`) runs in stages
  (`FunctionLowering.ComputeInSteps`): 16 bytes → two 16-bit vectors → four 32-bit vectors, rather than extracting and
  double-widening each quarter separately. Upper halves of 128-bit vectors widen in place (`uxtl2`, `punpckhbw` with
  zeros), and no stage builds a >128-bit vector that the next stage would immediately split, because moving the upper
  half of a 256-bit register costs three cycles on x64. Narrowing and narrower-element comparisons step similarly when
  128 bits is the widest vector.
- **Narrowing 32-bit computations to 16 bits** (`NarrowComputations`, before lowering). C promotes bytes and shorts to
  32 bits, and clang keeps 32-bit vectors when it cannot prove upper bits are zero (e.g., `abs(left - right)` for image
  edges has no known zero bits). This pass tracks per-vector value bounds and how many low bits remain exact in 16 bits.
  Addition, subtraction, and multiplication preserve all 16 low bits regardless of overflow above them, so
  `(77 * r + 150 * g + 29 * b) >> 8` truncated to a byte needs no range proof; right shifts lose as many valid bits as
  the shift count unless the input fits in 16 bits; clamps, comparisons, and divisions require both operands to fit in
  signed or unsigned 16-bit ranges. The entire subgraph between widening and truncation is narrowed together, or left
  unchanged if any consumer needs a 32-bit vector—halving vector count and replacing `pmulld` with `pmullw`. Vectors of
  128 bits or less are skipped since narrowing would not reduce vector count.
- **Narrowing vectors wider than 128 bits** to a half, quarter, or eighth (`Ops.VectorCuts.cs`) emits one instruction
  with AVX-512, and the runtime's `Narrow` on halves otherwise.
- **Horizontal accumulation loops** (`ElementSums`, before lowering; `Ops.VectorSums.cs`). `sum += bytes[i]` becomes 16
  lane-wise 32-bit sums in IR, summed after the loop: each byte is widened twice and accumulated into one of four
  vectors. Because all lanes are summed at the end, lane assignment does not matter, so every 16 bytes accumulate into
  one vector of four 32-bit sums (or two 64-bit sums) using one instruction: `psadbw`, `udot` with ones, or `uadalp` of
  `uaddlp`. Absolute differences of bytes also use `psadbw`, 16-bit products use `pmaddwd` or `smlal` + `smlal2`, byte
  products and squared byte differences use `udot`, `umlal`, or `pmaddwd`, and signed shorts use `sadalp` or `pmaddwd`.
  Only these inputs may feed the accumulator, and no intermediate lane sum may be observed. 64-bit accumulators apply
  when four terms cannot overflow 32 bits. LLVM backends do the same (`X86PartialReduction`), and from clang 22 onward,
  targets with `udot` emit `llvm.vector.partial.reduce.add` directly, compiled the same way.
- **Sums of rows of pixels** (`ElementSums.Rows.cs`). For the sum of absolute differences between two blocks of pixels,
  as in motion search, LLVM turns each row of 4, 8, or 16 bytes into one vector, unrolls the loop over the rows, and
  reduces each row to a scalar (`vector.reduce.add`) that it adds to the total. When at least two such scalars from rows
  of the same width are added in one basic block, the rows accumulate in one vector, which is reduced once at the end.
  Absolute differences accumulate in 16-bit lanes with `uabal` (and `uabal2` for 16 bytes) or with `psadbw` and `paddw`,
  for at most 32 rows of up to 16 bytes, since one lane can receive all eight differences of a `psadbw` (2,040). A row
  that is reduced alone uses `uabd` or `uabdl` with `uaddlv`, or `psadbw`. Rows of other inputs that the previous item
  lists accumulate in 32-bit lanes if they have at least 8 elements.
- **Differences of eight adjacent bytes** (`AdjacentDifferences`, before lowering). Transforms that compare blocks of
  pixels (`satd` in x264 and x265) put the first four differences of a row into the lower halves of 32-bit lanes and the
  next four into the upper halves, so LLVM loads and widens each group of four bytes on its own. A difference of two
  bytes fits in 16 bits, so two such groups at adjacent addresses are loaded, widened, and subtracted as eight 16-bit
  lanes; each half is then sign-extended to the type the program uses. This applies only if nothing else uses the loaded
  bytes and nothing between the loads can write memory, read volatile memory, or leave the function.
- **Lanes shifted into the upper halves** (`FusedOperations.WidenedToUpperHalves`). Lanes that are extended and then
  shifted left by their original width, as the second group above, need no extension: zipping them with zeros puts them
  in the upper halves.

### Other operations

- **Integer reductions** (`llvm.vector.reduce.*`) on power-of-two lane counts fold the upper half onto the lower half
  until one lane remains; sums use `Vector128.Sum`. Floating-point min and max fold the same way using runtime vector
  operations; any remaining lanes for non-power-of-two lengths fold one by one.
- **Minimum and maximum of values that are in vectors** (`ExtremesOfVectors`, before lowering). LLVM keeps a chain of
  scalar `smin`, `smax`, `umin`, or `umax` calls even where the same block inserts these values into vectors for another
  computation: AV1's CDEF filter weights the 12 pixels around each pixel in vectors, and also needs the minimum and
  maximum of all 13. In a loop, each call becomes a data-dependent branch ([Conditional selects](#values)). In any
  block, in a loop or not, the pass takes the vectors of two or four 32-bit lanes that the block has already built and
  that contain only operands of the chain. If they hold at least four operands together, it combines them and reduces
  the result once. Any other operand is compared with that result. The pass never builds a vector for this, since
  inserting a value costs as much as a comparison whose branch is predicted.
- **Whole-vector tests** (`Ops.VectorTests.cs`): testing whether every lane is non-zero, testing shared set bits
  (`cmtst`), and finding horizontal min/max (`umaxv`) map to single Arm64 instructions.
- **First true lane** (`llvm.experimental.cttz.elts`, emitted for early-exit search loops by the vectorizer of LLVM 22
  and later, and thus by `--lto` regardless of which clang compiled the source) lowers to the trailing-zero count of the
  integer bitmask.
- **Division by a uniform constant** for 8-, 16-, or 32-bit lanes is lowered before `VectorIdioms` (`VectorDivisions`)
  to a high-half multiply or shift, with remainder computed from the quotient. No CPU has integer vector division, and
  clang leaves it to backends: e.g., a 9-point mean emits `udiv <8 x i16>` by 9.
- **Multi-operation intrinsics** are expanded before wide-vector lowering (`VectorExpansions`), since operand element
  widths may differ. Vector `lrint` and `lround` (from clang-vectorized loops) become rounding followed by saturating
  conversion: out-of-range values clamp to the extreme integer and NaN produces 0, matching AArch64 (C leaves this
  unspecified). Three-way comparisons (`llvm.scmp`, `llvm.ucmp`, from `(a > b) - (a < b)`) lower to the difference of
  two masks. Vector `llvm.is.fpclass` (from loops with `__builtin_isnormal`) becomes integer comparisons on the
  elements' bits. For each sign, every class (in this order: zero, subnormal, normal, infinite, signaling NaN, quiet
  NaN) is one range, so adjacent requested classes need only one comparison. If the same classes are requested for both
  signs, the sign bit is masked off first.
- **Hardware-specialized runtime helpers** (`Ops.VectorElements.cs`) handle per-lane variable shifts, bit counts
  (`ctpop`, `ctlz`, `cttz`), `bitreverse`, and `round` (halfway away from zero). .NET has no `Vector128<T>` APIs for
  these, so element-generic helpers use AVX2, AVX-512, or Arm64 instructions where supported and whole-vector fallbacks
  otherwise. An x64 CPU without AVX2 (the Native AOT default unless overridden) only has uniform shifts: 32- and 64-bit
  vectors shift by each lane's count in turn and combine, while 16-bit vectors multiply by powers of two from a `pshufb`
  byte table. Shifts by the lane width or more yield 0 or the sign bit (LLVM yields poison; .NET operators take counts
  modulo width).
- **Shifts of all lanes by one variable count** keep the count in a vector register. .NET's operators take it as an
  `int`, which costs a move to a general-purpose register and back for each shift. Arm64 shifts right by a negative
  count (`ushl`, `sshl`). `ShiftsByOneCount` negates the count where it is computed, because the JIT does not always
  hoist a cheap instruction such as a negation out of a loop (not from a block that only some iterations run, for
  example). x64 takes the count from the lower half of a register (`psrlw`), or with AVX2 per lane for 32 and 64 bits.
  The operators remain for 8-bit lanes and arithmetic right shifts of 64-bit lanes on x64. Together with the item on
  lane 0, this cut the time of dav1d (AV1) on an Apple M4 by 32% for 8-bit and 26% for 10-bit video.
- **Fused multiply-add** (`llvm.fma`, including `vfmaq_f32` from `arm_neon.h`) is one instruction on Arm64 and x64 with
  FMA. Native AOT compiles for non-FMA x64 by default (unless `IlcInstructionSet` is set) and treats `Fma.IsSupported`
  as a compile-time constant, causing .NET's method to spill lanes to memory and call the C library per lane. The
  runtime avoids this (`Ops.VectorProductsAndSums.cs`):
  - `float` vectors multiply and add in `double`, which holds the exact product. Double-rounding (to `double` then
    `float`) differs from single rounding only when the `double` lands midway between two floats (detectable from the
    extra bits) or underflows into `float` subnormals; only those rare cases call the C library. Scalar `float` calls
    the C library directly: glibc dispatches dynamically to hardware FMA, which is faster than conversions and checks.
  - `double` FMA whose factors are both `float` values or integers up to 24 bits also has an exact product, so plain
    multiply-and-add yields the same result and .NET's `MultiplyAddEstimate` is exact. `FloatsAsDoubles.cs` detects
    these, including across loop-carried vector shifts (as in FLAC autocorrelation).
  - Other `double` values call the C library in registers.
- **Element-by-element lowering** (`FunctionLowering`) handles operations no CPU vectorizes: non-constant integer
  division and remainder, `frem`, 64-bit integer-to-`float` conversions (going through `double` would round twice), and
  vectorized C library functions (`llvm.pow.v2f64`, from clang-vectorized loops). Ordered floating-point reductions
  (`llvm.vector.reduce.fadd`) round after each lane sequentially and also compile as a scalar chain. Previously these
  used runtime loops taking vector addresses (retained in `Ops.Vectors.cs` for older assemblies, no longer emitted): a
  4-product sum was a call plus a switch loop, ~40 instructions instead of 4.

### Arm64 instructions

- **Arm64 single-instruction fusions** (`FusedOperations`, final vector pass; `Ops.VectorFusions.cs`,
  `Ops.VectorNeon.cs`). Most extra instructions in `arm_neon.h` programs vs. native code came from unfused steps:
  widening add/sub/mul/shift (`uaddw`, `usubl2`, `umull`, `ushll`), multiply-add and shift-add (`mla`, `smlal`, `usra`),
  narrowing shifts (`shrn`, `sqrshrun`), constant high-half products (`sqdmulh`), and NEON-named ops now preserved
  rather than decomposed (`shadd`, `uabd`, `uaddlp`, `addp`, `urshr`, 2-vector `tbl`). Each calls a helper using the
  Arm64 instruction and the original steps on other CPUs, leaving x64 unchanged (preserving `VectorIdioms` byte and
  16-bit multiply-accumulate patterns). Widened constants are passed in both widths because the JIT does not fold them.
  Register-count signed shifts (left or right by sign: `sshl`, `urshl`, `sqshl`) are included too
  (`Ops.VectorSignedShifts.cs`). Because x64 shifts one direction and zeroes lanes when the count exceeds the bit width,
  it emits two shifts (one producing zero) without clamping counts, or a uniform shift per element size when counts are
  known equal. (.NET 11.0.0 and 11.0.1 miscompile `AdvSimd.AddWideningLower` of two `Vector64` values from `GetLower` as
  `uaddw` instead of `uaddl`, so the helper widens the first operand explicitly.)
- **NEON-only operations** (`FusedOperations.OnArm.cs`, `ArmInstructions`, `FunctionCompiler.OnArm.cs`). Lane
  multiply-accumulate (`mla v0.8h, v1.8h, v2.h[3]`), rounding shift-add (`ursra`), bitwise select (`bsl`), upper-half
  narrowing (`xtn2`, `addhn2`, `sqrshrun2`), `rev64`, `uzp1`, `ins`, and saturating shifts require 2 to 20 steps on
  other CPUs and have too many variants for individual helpers. Instead, codegen branches inline on
  `AdvSimd.IsSupported`:

  ```
  call AdvSimd.get_IsSupported; ldc.i4.0; bgt.un arm
  ...the steps, as for any other processor...; stloc result; br end
  arm: ...the operands...; call AdvSimd.ShiftRightLogicalRoundedAdd; stloc result
  end:
  ```

  Both the JIT and Native AOT know the constant result and compile only one branch. (The comparison rather than `brtrue`
  keeps [a profile's counts](#counts-of-a-profile-under-native-aot).) In IR this uses an internal intrinsic
  (`llvm.rilica.vector.arm.u.ShiftRightLogicalRoundedAdd`) taking the .NET method's operands plus the fallback value
  last; the method is resolved by name and operand types in `System.Runtime.Intrinsics.Arm`, avoiding a manual list.
  Computations used only by the fallback are also moved into the fallback branch (`PlanSteps`): the JIT drops most dead
  code on Arm64 automatically, but not non-inlined calls. Each guard adds three blocks, and the JIT stops optimizing
  methods above 2,000 blocks, so an unsplittable block emits at most one sixth that many guards and uses the fallback
  for the rest. Across all 3,512 vector-in/vector-out functions of `arm_neon.h` tested individually, Arm64 runs 7,423
  instructions vs. 14,204 before (3,921 native).

### NEON intrinsics

The intrinsics of `arm_neon.h` compile as written. Clang lowers most of the header to plain IR; remaining
`llvm.aarch64.neon.*` intrinsics are lowered to portable IR before compilation (`FunctionLowering.Neon.cs`), following
Arm's reference semantics per element: saturating sums and products, halving adds, shifts with possibly negative counts,
narrowing operations, integer conversions with each rounding mode, pairwise and across-vector reductions, interleaved
structure loads and stores (load/store plus shuffles), and table lookups (`tbl`, `tbx`, using one `Shuffle` per 16 bytes
of table). The resulting code runs on any CPU supported by .NET via JIT SIMD rather than AArch64-specific instructions.
Reciprocal and reciprocal-square-root estimates (`FunctionLowering.NeonFloats.cs`) reproduce Arm's exact bit results
rather than higher precision so outputs match AArch64 hardware; each uses a division and is slower than dividing
directly. Floating-point operations always round to nearest, and the saturation flag (`FPSR.QC`) is not tracked.

All baseline ARMv8-A `arm_neon.h` intrinsics are supported, including half-precision vector moves and conversions
(`float16x4_t`: `vcvt_f16_f32`). Among optional `-march=armv8-a+…` extensions, the compiler supports: half-precision
arithmetic (`+fp16`: `vfmaq_f16` and related intrinsics, plus scalar `arm_fp16.h`), byte dot products (`+dotprod`:
`vdotq_s32`; `+i8mm`: `vusdotq_s32`, `vmmlaq_s32`), `vqrdmlahq_s16` and its family (`armv8.1-a`), CRC, crypto
(`+crypto`: `vaeseq_u8`, `vmull_p64`, `vsha256hq_u32`), and SHA-3 with SHA-512 (`+sha3`: `veor3q_u8`, `vbcaxq_u8`,
`vrax1q_u64`, `vxarq_u64` — two or three basic operations each, also used in CRC folding — and `vsha512hq_u64`, which
always runs in software because .NET has no method for it). Other extensions are reported as unsupported: SM3, SM4,
complex numbers, `bfloat16_t` products, and SVE. Runtime feature queries
(`getauxval(AT_HWCAP)`) report the same capabilities that
[machine code sees](aarch64.md#the-processor-that-a-program-finds). (Scalar fixed-point FP16 conversions such as
`vcvth_n_f16_s32` and `vcvth_n_s64_f16` operate on the low 16 bits — or clamp to 16-bit bounds — even when the integer
type is 32 or 64 bits: Arm's header specification maps them all to 16-bit instructions, which clang emits. Upper bits
are zero-filled, so `-5` becomes `65531` in an `int32_t`, matching hardware.)

**Which bytes of a vector were found.** NEON has no instruction that collects one bit per byte of a comparison's result.
Programs shift and narrow it instead (`vshrn_n_u16(equal, 4)`), which gives a 64-bit integer with 4 bits per byte;
Zstandard's match finder and many memory searches do so. x64 collects one bit per byte with one instruction (`pmovmskb`)
but needs several for the 4-bit form. `BitsOfFoundBytes` therefore lets each CPU keep its own form (`Ops.FoundBytes`: 4
bits on Arm64, 1 bit elsewhere). This works only if the program does nothing with the integer but rotate it by a
multiple of 4 bits, keep one bit per byte, clear the lowest of these, compare it with 0, and ask for the position of its
lowest bit; otherwise the code stays as written. Comparisons with 0 use the integer before it is rotated, so that the
CPU notices a mispredicted branch sooner. clang 18 takes the integer out of a one-element vector and clang 22 directly;
both forms are recognized.

Together with the numbers widened where they are made ([Values](#values)), the steps after uses ([In loops](#in-loops)),
and the lowest set bits ([Products, sums, and bit fields](#products-sums-and-bit-fields)), Zstandard at level 9 takes
1.103 times the time of native code instead of 1.133 on an Intel Xeon (Emerald Rapids), as Native AOT for `x86-64-v3`
with a profile, and executes 1.16 times as many instructions instead of 1.21. Under the JIT without tiers, 43 paths of
14 other programs take 0.86 to 1.07 times as long as before (0.991 on average). The slowest are QuickJS's `objects` and
Speex's encoder; with .NET's default tiers, they take 1.01 and 1.00. On an Apple M4, the times of ten programs did not
change (1.00 on average).

**Four-way byte dot products** map directly to the hardware instruction on Arm64. On x64 with AVX-VNNI, they use
`vpdpbusd` (unsigned × signed bytes), synthesizing the other sign combinations by shifting one factor by 128 and
subtracting the bias; without AVX-VNNI, they use two 16-bit `pmaddwd` operations (even bytes and odd bytes). Because
.NET lacks a mixed-sign dot-product intrinsic on Arm64, the mixed variant uses two regular dot products there. Matrix
multiplies lower to two four-way dot products on every CPU.

### Vector width

- **Vectors wider than `--widest-vector`** (e.g., `<16 x i64>` from 16-wide byte loops with 64-bit indices, or
  `<64 x i64>` for 64 bytes at once) are split before compilation (`FunctionLowering`) like aggregate leaves, hiding
  them from later passes. Parameters, return values, loads, stores, phis, and whole-vector `select` split into 256-bit
  (widest-vector) parts. Element-wise operations run in slices holding as many elements as fit the widest operand in 256
  bits: `zext <32 x i8> to <32 x i64>` becomes eight 4-element extends from slices of one byte vector, and `trunc`
  reassembles the eight parts. Wide comparisons produce masks in the same slices, keeping them split across `select`,
  `and`/`or`/`xor`, integer bitcasts, and reductions, and merging into one vector only when needed. Shuffles assemble
  each 256-bit output from pairs of operand parts. Reductions combine parts element-wise and then reduce one part
  (except ordered floating-point sums). Variable-index element extracts look up every part and select. Functions without
  such vectors are untouched.
- **Widest vector option** (`--widest-vector`, `CompilerOptions.WidestVector`): 128, 256, or 512 bits. IR widths say
  little about the target CPU: clang emits 128-bit vectors for AArch64 and produces wider ones when widening elements
  (`<16 x i8>` to `<16 x i32>`), treating them as multiple registers. The runtime emulates unsupported widths via
  per-operation calls through memory, running several times slower than narrower vectors. Match the target CPU:

  | Target environment | Recommended width |
  |---|---|
  | Under the JIT on x64 | 256 (default). Without AVX-512, 512-bit ops call methods: 256 takes 0.89x as long on `image` paths and 0.96x on `vector` paths ([programs-benchmark.md](../programs-benchmark.md)). With AVX-512, 512 gains on byte sums and loses on shuffles and products: 512 takes 0.98x and 1.09x on those paths. 128 takes 1.05x to 1.16x as long |
  | Native AOT on x64 | 128, since wider vectors are disabled unless `IlcInstructionSet` enables them: 0.76x as long as 512 on `image` paths, 0.92x on libwebp |
  | On Arm64 | 128 (its hardware width) |

### Vector limitations

Unsupported and reported as errors (complete tables: [support-status.md](../support-status.md#instructions-and-types)):

- Masked loads, stores, and gathers (`llvm.masked.*`).
- Loads and stores of vectors whose elements are not whole bytes (`<8 x i1>`, `<2 x i12>`).
- Bitcasts from other types to `i1` vectors, except to extract single bits at constant indices, and from `i1` vectors to
  other vectors, `float`, or `double`.
- `llvm.vector.splice` and, on vectors, `llvm.sadd.with.overflow` and similar intrinsics.
- Scalable vectors (`<vscale x 4 x i32>`, SVE). Because querying their size aborts LLVM, the reader rejects them by type
  kind beforehand (`UnsupportedType.IsScalable`).

Known limitations:

- **Compile-time width:** a single vector width is fixed per assembly at compile time, not chosen at runtime.
- **Strided 4-byte pixel loads:** clang's WebAssembly vectorizer breaks them into 16 byte loads using an index vector,
  which runs slower than scalar loops on Wasmtime and Node.js too ([programs-benchmark.md](../programs-benchmark.md)).
- **Missing Arm64 instructions:** 3- and 4-vector `tbl`, `addhn`, and lane `ld3`.
- **Loop address stepping:** advancing a pointer (`p += 3`) instead of recomputing from the loop counter each iteration.
  LLVM's backend does this after IR, whereas the JIT handles only constant-scaled counters with no other terms.

## CRC instructions

The CRC instructions (`crc32b`, `h`, `w`, and `x` for 8- to 64-bit data, and `crc32cb` through `crc32cx` for the
Castagnoli polynomial) are compiled from `arm_acle.h` and single-instruction inline assembly
(`InlineAssembly.TryParse`). Clang enables them with `-march=armv8-a+crc` (defining `__ARM_FEATURE_CRC32` for libraries
that check it). They call runtime helpers (`Ops.Crc32.cs`) dispatched by host capability:

| | AArch64 | x64 | Fallback |
|---|---|---|---|
| `crc32w`, `crc32x` | hardware instruction | two carryless multiplies (`Pclmulqdq`) | byte-at-a-time table |
| `crc32b`, `crc32h` | hardware instruction | table (faster than carryless multiply for small inputs) | table |
| `crc32cb` … `crc32cx` | hardware instruction | SSE 4.2 instruction | .NET `BitOperations.Crc32C` |

On x64, `crc32x` takes about 12 cycles with a loop-carried dependency on the previous checksum. C code written for fast
hardware `crc32x` does not slice or unroll across words. Therefore, a loop that only applies `crc32x` across memory
words gets a pre-loop call that processes most iterations in parallel (`ChecksumLoops`, `Ops.Crc32Words`): four
independent carryless-multiply streams fold 16-byte chunks 16 or 64 bytes forward.

- The original loop stays intact. The pre-loop call processes an even number of iterations guaranteed to be followed by
  at least one more, leaving at least one iteration for the loop. Memory bounds are never exceeded, and post-loop values
  come from the loop's final iteration.
- Eligibility is checked at run time (`Ops.Crc32Turns`): disabled on AArch64, without `Pclmulqdq`, and for fewer than
  four iterations (where the loop is faster).
- Matching loops must be a single basic block with one non-volatile, non-atomic 8-byte load advancing by 8 bytes per
  iteration, whose loaded word feeds only the CRC, whose CRC feeds only the next iteration, and whose exit compares a
  constant-stride counter against a loop-invariant bound. Loops with stores, calls, backward strides, intermediate CRC
  uses, `crc32cx`, or clang unrolling are left unchanged.
- Applied only in `--address-model host`. In linear memory, each pointer is masked, so consecutive loop addresses need
  not be contiguous in host memory.

Programs such as zlib store a 32-bit CRC in a 64-bit `unsigned long`. On AArch64 this is free because `crc32x` zeroes
the upper 32 bits of its destination register, but the JIT does not rely on that and emits an extra zero-extension on
the dependency chain, making the loop a third slower on an Apple M4. `ChecksumSums` therefore narrows a 64-bit
CRC-carrying phi to 32 bits whenever every incoming value fits in 32 bits (a checksum, zero-extended value, constant,
masked `&`, or `|`/`^` of such values). Subsequent checksums consume it directly, and other uses zero-extend it. This
applies in both address models and only to checksum phis.

zlib's CRC timings by input size are in programs-benchmark.md
([The CRC of zlib](../programs-benchmark.md#the-crc-of-zlib)).

## Inlining

By itself, the JIT inlines almost no program functions into one another. In a kernel it inlined at only 6% of call sites
(1% of dynamic calls): it considers methods up to 100 bytes of CIL when its heuristic deems them worthwhile, and a
single memory access here is about a dozen bytes. Five in six calls target a function too large for the JIT, and most of
the rest target one it considers unprofitable (`mutex_lock`, 66 bytes). The C compiler has already inlined within each
file; what remains is whole-program inlining, as performed by a linker pass or by Binaryen for a WebAssembly kernel.
(`--lto` is LLVM's whole-program pass and optimizes functions further:
[Link-time optimization](ir-and-linker.md#link-time-optimization). Method attributes apply to what `--lto` leaves, and
both combine.)

`InliningPlan` (`CompilerOptions.Inlining`, disabled with `--no-inlining`) annotates methods as follows:

| Function | Attribute | Rationale |
|---|---|---|
| Marked `noinline` or `cold` in IR, or [must make a tail call](compiler-memory-and-calls.md#calls-that-must-be-tail-calls) | `NoInlining` | Prevents the JIT from inlining the smallest ones and spending its inlining budget on them |
| Correct only as a method of its own: calls `setjmp`, or tells its [dynamic-size locals](compiler-memory-and-calls.md#the-stack) apart by its frame | `NoInlining`, even with `--no-inlining` | Not an optimization |
| Up to 100 bytes of CIL, staying under 300 bytes including inlined callees | `AggressiveInlining` | Inlined at every call site |
| Up to 1,000 bytes with one call site, not address-taken or called by the host, staying under 3,000 bytes | `AggressiveInlining` | No second copy is created |
| Any other | *(none)* | Left to the JIT |

Direct and mutually recursive functions are left to the JIT. Sizes are measured in CIL bytes (what the JIT checks), so
the plan runs after all method bodies are compiled.

**The JIT's limits** bound the plan, because `AggressiveInlining` forces inlining until the JIT hits a hard limit:

- Methods with more than 32 locals are never inlined (33 were rejected, and the same is assumed for parameters), so they
  are not marked for inlining.
- A compiled method may use up to 90% of the JIT's tracked-local capacity (922 of 1,024: `lvaHaveManyLocals(0.9f)`
  during inlining), counting inlined locals, argument temporaries, and JIT-generated temporaries. Past that point, the
  JIT inlines *nothing* else into that method—including runtime helpers—turning helper operations into calls (`select`
  and min/max avoid helpers for this reason: "Conditional selects" under [Values](#values)). This is the limit actually
  reached; the JIT's inlining time budget ("inline exceeds budget") was never hit.

Method local counts are estimated from JIT event traces (`MethodJitInliningFailed` with reason, under
`DOTNET_EventPipeConfig=Microsoft-Windows-DotNETRuntime:0x1010:5`): the method's own locals and parameters, plus 3 per
inlined helper, plus 0.4x the locals and parameters of each inlined function. The JIT stopped at 540 to 620 by this
estimate (which omits JIT-generated temporaries). Methods are capped under 400 (`InliningOptions.RootLocals`), or 800
where each value has [its own local](#in-locals): when a method would exceed this, the largest single-caller callees are left out first, affecting no other caller. Small
multi-caller functions are not dropped for a single caller; any method that still exceeds the cap produces a warning (in
a kernel, one or two of ~23,000 functions, in a Bluetooth protocol).

In a kernel, this marks 5,058 functions `AggressiveInlining` and 1,234 `NoInlining`: the JIT inlines at 4,963 sites
instead of 948 in the same run, hits the local limit at no new sites, and generates 12% larger code for executed
methods. Larger thresholds (200 and 2,000 bytes) gave no further benefit: code grew 55%, hitting the local limit on
`fork` and `ioctl` paths (including helpers), and at 400 bytes a 16 GB machine ran out of memory during Native AOT
codegen.

Inlining annotations are included in the code hash identifying an assembly for Rulidot's host, preventing AOT-compiled
code for one configuration from being reused for another.

Inlined functions have no stack frame of their own in stack traces, just like inlined .NET methods: the frame shows the
caller at the call line ([The lines of the source](#the-lines-of-the-source)). `--no-inlining` preserves per-function
frames.

## Register globals

Register globals are program-state variables outside linear memory—such as the stack pointer, `current`, and CPU
interrupt flags—stored as static fields on `State`. They are collected before codegen from three sources: module-level
assembly (`.globaltype current, i64`), inline assembly (`global.get current`, `global.set current`, as in `arch/wasm`),
and calls to `rilica.global.get.NAME` and `rilica.global.set.NAME`. Other inline assembly recognized directly consists
of empty C templates and a few AArch64 instructions: `umaddl`
([Aggregates](compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64)), the
[CRC instructions](#crc-instructions), and the
[thread and synchronization instructions](#thread-and-synchronization-instructions). All other inline assembly is lifted
from machine code on AArch64 ([Assembly in C](aarch64.md#assembly-in-c)) and is an error on WebAssembly. An empty
template acts as a compiler barrier or hides values from the optimizer: each output (result or memory) receives the
value of its tied input regardless of operand position, while an untied output has no defined value and is an error.
Comments are stripped first and `;` terminates lines, matching LLVM's assembler (`InlineAsm.Statements`), so
comment-only templates (`"# forget that %0 is const"`) count as empty.

## Atomic operations

`CompilerOptions.Atomics` controls whether the program runs multi-threaded; host-addressed programs whose exports hold
no lock are compiled as multi-threaded. In single-threaded mode (e.g., a uniprocessor kernel whose tasks take turns),
atomic operations compile to plain accesses and fences to no-ops, matching LLVM's non-atomic WebAssembly backend. In
multi-threaded mode, atomics use `Interlocked` via runtime helpers and fences emit ordering barriers:

| Fence | Implementation | Cost in a small function (x64) |
|---|---|---|
| `fence seq_cst` | No-op atomic RMW on a per-instance state word (`Ops.FullBarrier`) | 5 ns |
| `fence acquire`, `release`, `acq_rel` | `Volatile.ReadBarrier()`, `WriteBarrier()`, or both (loads stay before, stores after) | 0 ns (enforced by x64 hardware) |

An atomic load compiles to a CIL volatile load. An ordered load whose value is unused (issued after a relaxed load in
place of a fence) is dropped by the JIT—emitting plain `ldr wzr` instead of `ldapr` on Arm64—so an unused ordered load
emits an acquire barrier afterward (`StoreResult`).

**Atomics wider than 8 bytes** (`_Atomic __int128`, a pointer-and-counter struct, `_Atomic long double`) are rejected in
multi-threaded mode: .NET 10 and 11 have no 16-byte atomic operations, so split loads can tear across threads. A runtime
lock would not work either, because programs often read or update one half independently (e.g., a counter beside a
pointer) and other libraries in the process may share the value without taking the lock, with no way to detect this. In
single-threaded mode they compile as ordinary loads and stores. Unreachable functions (never called, exported, or
address-taken) do not fail compilation—Rust's standard library includes a function that prints an atomic 128-bit integer
in an object linked for other symbols—and instead terminate the program if ever invoked.

The same applies to AArch64 machine code, where `ldxp` and `casp` are rejected. However, for Armv8.4+
(`-march=armv8.4-a`), clang lowers `_Atomic __int128` loads to an aligned 16-byte `ldp`, which is indistinguishable from
an ordinary two-register load and executes here as two separate accesses. Such objects must be compiled for an older
architecture or to bitcode to be rejected.

`Interlocked.MemoryBarrier()` is avoided for `fence seq_cst` because it locks the top of the thread's stack (where the
return address resides) and measured 10 ns.

A full barrier is sometimes encoded as a no-op atomic RMW on a local variable (`atomicrmw or ptr %word, i32 0`) when no
fence instruction is available—for example, a kernel whose WebAssembly toolchain drops fences (Rulidot's patch `0012`).
`FindBarrierWords` recognizes any such local that is otherwise only stored to, compiling the RMW to `Ops.FullBarrier`
(or a no-op in single-threaded mode) and eliminating the local so functions with no other locals need no stack frame.

Operations without an `Interlocked` method use a compare-and-exchange loop in the runtime (`AtomicReadModifyWrite`):
`nand`, min/max, 1- and 2-byte atomics, and floating-point atomics (`atomic_fetch_add` on `double`, OpenMP `atomic`).
Floating-point loops compare raw bits because `NaN != NaN` would loop indefinitely.

In single-threaded mode, `cmpxchg` compiles to a load, a conditional branch on comparison, and a store on the equal
branch ([A branch on a comparison](#a-branch-on-a-comparison)).

### Thread and synchronization instructions

Thread and synchronization instructions are supported as single-instruction inline assembly (no operands other than
`mrs`'s result; anything else is reported) and clang intrinsics (`arm_acle.h`, `__builtin_thread_pointer`):

| Instruction | Lowering |
|---|---|
| `yield`, `wfe`, `isb` | `Ops.Pause`: `yield` on Arm64, `pause` on x64, no-op elsewhere |
| `sev`, `sevl`, other `arm_acle.h` hints | No-op |
| `dmb`, `dsb` (any kind) | Full memory barrier, like `fence seq_cst` ([Atomic operations](#atomic-operations)) |
| `mrs x0, tpidr_el0`, `llvm.thread.pointer` | musl's thread pointer |

`wfe` sleeps until another core signals an event, but may wake spuriously and is always used inside a retry loop; not
sleeping is valid, and `sev` then has no waiter to wake. `isb` flushes the instruction pipeline (meaningless in CIL) and
appears in spin loops only as a delay because `yield` is a no-op on many Arm CPUs. `__builtin___clear_cache`
(`llvm.clear_cache`), which flushes caches after emitting machine code, is a no-op because no program-generated machine
code executes here.

Spin loops re-read shared state after each pause using plain loads (relying on the C compiler barrier), which the .NET
JIT would otherwise hoist out of the loop, causing an infinite spin. `Ops.Pause` therefore includes a load barrier
(`Volatile.ReadBarrier`), which is a no-op on x64 and `dmb ishld` on Arm64.

Loops whose only barrier is one of the C compiler (`__asm__("" ::: "memory")`, a hint lowered to no-op, or [other
assembly with a `"memory"` clobber](aarch64.md#assembly-in-c)) also emit `Volatile.ReadBarrier`, but only when multiple
threads can run the program: `--address-model host` with static state, and programs that an application can run
(`ModuleCompiler.KeepsCompilerBarriers`). Elsewhere they are no-ops — a kernel has thousands of them and uses volatile
loads for cross-thread reads, which the JIT preserves. Empty assembly templates without a `"memory"` clobber (used only
to hide a value from the optimizer) are no-ops everywhere.

On macOS, running child processes while a thread spins in such a loop can hang indefinitely due to a .NET runtime bug
([dotnet/runtime#134669](https://github.com/dotnet/runtime/issues/134669)) that also affects C# spin loops: the signal
used by the GC to suspend a thread making no calls can be lost if a child process exits at the same instant.

The thread pointer is whatever musl's `__get_tp` returns, obtained through the sysroot helper `__rilica_get_tp` (pulled
in by the linker when either form appears). It is unique per thread, constant for the thread's lifetime, and never 0
(new threads attach to musl there), pointing to musl's thread structure as natively. Without musl, both forms are
reported as unsupported. Writing `tpidr_el0` (`msr`) is unsupported.

## Where values are held

Methods should minimize locals: the JIT tracks a fixed number well and optimizes the rest poorly.

When a pass only needs live value counts, `ValuesAtUses.HeldInto` builds the successor lists directly. It skips
the dominator tree and the map of instruction users. Both analyses preserve the first occurrence of each successor,
including repeated switch destinations. During value placement, scratch collections are confined to a single pass
and cleared between searches, including after a search runs out of budget.

Passes that index tables by instruction call `FunctionCompiler.NumberInstructions` on entry. Moving an instruction
preserves its number within the pass. Each subsequent pass that needs numbers assigns them again, including code
generation. `ValuesAtUses` stores the first use directly and allocates a list when it needs to inspect or edit the
uses or record a second occurrence. It tracks arguments and copies made during the pass separately by identity.

`ValuesInBranches` keeps the common dominator of each value's uses. It records phi inputs on their incoming edges
first, including loop back edges. It then walks the remaining uses before their definitions, recording each use
in the block where the instruction ended up after sinking.

### At their uses

- **On the evaluation stack.** A single-use value in the same block is evaluated inline at its use unless an intervening
  instruction could interfere: loads do not cross writes, calls do not cross reads or writes, and barriers block
  everything. Nesting is capped at 100 values (`MaxDepth`) before allocating a local, because the compiler recurses on
  its own stack and chains of 10,000 additions overflowed it.
- **Unused values.** Unused pure instructions are omitted along with their inline operands. Side-effecting instructions
  (calls, volatile loads, atomic loads) remain in place with their result discarded. Unused operands of an instruction
  (`LeavesOut`) are also dropped—such as the condition of a branch whose targets are identical, or an index into
  zero-sized elements. Optimized IR rarely contains these, while clang `-O0` produces many (e.g., `(void)!write(…)`
  leaves an unused comparison).
- **Recomputed at each use.** IR defines a value once, often far from its uses. In host-addressed mode, four cheap kinds
  are recomputed at each use (`ValuesAtUses`): comparisons, low 32-bit truncations, 64-bit pointer/integer casts, and
  pointer-plus-constant offsets. None costs more than a copy: branches compare directly, 32-bit subregisters come free
  with 64-bit registers, pointers are integers, and pointer-plus-constant is one `lea`. (Holding both a pointer and its
  integer puts one value in two registers; when the pointer is no longer needed, keeping only its integer avoids
  overhead—holding the pointer cost LZ4's best compression 3% more instructions.) Previously, each value occupied a
  register or spilled to the stack between definition and use. LLVM backends do the same before register allocation
  (CodeGenPrepare). Call targets stay in locals, as do base pointers added to an index (e.g., an array inside a struct):
  AArch64 lacks `base + index + offset` addressing, and rematerializing one LZ4 table load expanded to four
  instructions. In a loop that calls frequently and holds more than the 10 callee-saved registers, such a table pointer
  is recomputed at each use anyway if the enclosing struct pointer is already live for another use or additional tables:
  keeping it in a local spills it to the stack (still one instruction to reload) and pushes loop variables to the stack
  too. libjpeg-turbo's two arithmetic-coding functions run 0.85x as many instructions this way. Values taken by multiple
  phis from the same predecessor are computed once there. This cuts instructions by one ninth for bzip2 compression, 2
  to 6% for Zstandard and SQLite, and similarly for zlib. It is disabled in linear memory, where a base address shared
  by nearby accesses is masked once.
- **Element addresses in each access.** Element addresses (`&p[i]`) that are both loaded and stored (such as
  `count[symbol]++`) are also recomputed per access by `ValuesAtUses` (like CodeGenPrepare): hardware loads fold base
  and scaled index (`ldr w5, [x0, x3, lsl #2]`), whereas holding the address adds an instruction. Because this keeps the
  index (and extends the base pointer's lifetime) instead of the address, it applies only when the element size matches
  the access size, the pointer is already needed there for something else, and the block has no more live-in integers
  and pointers than fit in registers (`MostHeld`): LZ4's best compression ran 3% more instructions with 35 to 42
  live-ins. On Arm64, progressive JPEG decode runs 3.2% fewer instructions, Zstandard and Brotli 1 to 2%, OpenJPEG 1.2%,
  and Zstandard's byte-counting loop drops to 0.86x instructions.
- **Sunk into a branch.** Values used on only one side of a branch are sunk into that branch (`ValuesInBranches`,
  host-addressed mode)—specifically, to the deepest block dominating all uses, unless that block is in a loop the value
  is not in or is reached by every path. This mirrors LLVM's MachineSink (which the JIT lacks), undoing eager hoisting
  for combined conditions or shared paths; loop values used only after the loop sink out of it. A load sinks across one
  branch if nothing writes after it in its block. On Arm64, LZ4 runs 2.8% fewer instructions and Zstandard 1.7% (both
  test several match candidates that usually miss). Sinking extends operand lifetimes; skipping sinks that used more
  registers gave no improvement.
- **Constant loads.** Loads from immutable (`constant`) globals at known offsets are folded directly into code
  (`ConstantsInPlace`). LLVM does this within one file, but C library coefficients for `pow`, `exp`, and `log` live in
  separate files; here the whole program is visible. The JIT embeds such constants in one instruction or immediate
  operand, whereas Arm64 otherwise builds the variable's address first. Integers needing more than two instructions on
  Arm64, addresses (known only at load time), non-numeric data (whose bits need not be preserved), and variables with a
  custom section stay as loads. On Arm64, musl's `pow` runs 6 to 11% fewer instructions and `exp` 12% fewer.

### Control-flow analyses and unreachable blocks

`CompileBodies` gives the optimization passes for one function a `FunctionControlFlow` instance. A pass that needs
dominance information checks the current block count and the ordered, distinct successor indices of every block
against the last graph. This catches retargeted jumps, switch cases changed in place and renumbered blocks. Changes to
ordinary instructions leave the graph valid. Loop membership is computed on demand once per graph. Analyses that
depend on instruction contents, such as value liveness and block frequencies, stay local to each pass.

`UnreachedBlocks` removes blocks that are unreachable from their function's entry before any other analysis of the
program. In such a block a value can depend on itself without a phi (`%n = add i32 %n, 1`), so a pass following operands
or uses might never end. Clang's optimized output has no such blocks; other IR can.

### Counts of a profile under Native AOT

The JIT finds the counts of a profile (`.mibc`) by CIL offset. Native AOT's compiler rewrites some methods before the
JIT sees them (`SubstitutedILProvider` in dotnet/runtime): a short loop replaces each stretch of code that nothing leads
to, and short jumps become long. The JIT then discards all counts of the method, because they no longer match the CIL,
and estimates them. Rilica avoids the two causes:

- **Code that nothing leads to**, such as the jump behind a `switch` with a case for every value, or the place for an
  `unreachable`. The JIT would drop it by itself, but `ILBuilder.Reached.cs` leaves it out.
- **A jump whose way that compiler knows:** `brtrue`, `brfalse`, `beq`, or `bne.un` on a constant such as
  `AdvSimd.IsSupported`. Only the JIT evaluates a jump on an order, so the code uses `bgt.un` there.

Two cases remain, in code that seldom runs: a jump on a constant that the program keeps in a local just before, and one
on the result of a function that always returns the same constant. They affect 4 of the 2,343 methods of Zstandard,
Brotli, Lua, and xz.

Without this, 7 to 13 methods of each of these programs lose their counts on Arm64. One is the main loop of Brotli's
levels 5 to 9: on an Apple M4, a profile then makes levels 5 and 9 take 1.28 and 1.34 times as long as without one,
instead of 0.97 and 0.93 times.

### In loops

- **Table and array addresses before the loop.** Static table addresses indexed inside loops (`TablesBeforeLoops`,
  host-addressed mode): `crc_table[k][byte]` sits at a constant distance from the program's data base register. x64
  loads `[data + 4 * index + distance]`, whereas Arm64 lacks that addressing mode and adds `distance` separately, which
  the JIT fails to hoist because it places `distance` after the index (`fgMorphSmpOp`). The table address is therefore
  hoisted to the end of the last block dominating all entries into the loop on Arm64 only (elsewhere it would waste a
  register). Because one assembly runs on all CPUs, each lookup computes `hoisted * AdvSimd.IsSupported + computed *
  !AdvSimd.IsSupported`; the JIT folds the constant during import and drops the zeroed term. Hoisting applies while loop
  blocks have at most 26 live-in integers and pointers including hoisted addresses (at 29, xz ran 4% more instructions),
  and at most 10 for blocks with calls when the loop calls frequently. On an Apple M4, zlib's CRC-32 takes 0.76 of its
  time, xz's 0.89, and WebP's encoder 0.99; LAME runs 1 to 5% fewer instructions. x64 machine code is identical except
  in a few methods. When the JIT does not optimize (tier 0, and methods past its limits), both products run on every
  lookup.

  Arrays in the function's frame are handled the same way, since Arm64 computes `frame + distance` for each element too.
  If a local simply held that address, the JIT would compute it again at each use, because it recognizes the address of
  another local (`optVNBasedFoldConstExpr`). The hoisted address is therefore `(frame & -2) + distance`, the same number
  because frames are aligned, which the JIT does not recognize. Since this saves only one addition per element, both
  limits are six lower than for tables: 20 live-ins, and 4 for blocks with calls. With 24 live values, holding one more
  made libjpeg-turbo's decoder 2 to 4% slower on an Apple M4. Together with the shorter selects described below,
  Zstandard's level 9 takes 0.98 of its time there.
- **Pointer-chasing indices.** Pointer-chasing loops such as zlib's match search (`cur = prev[cur & mask]`) wait
  serially on each load. Arm64 folds 32-bit index extension and scaling into the load, and the JIT uses it when the
  index is the second operand of the addition—but the JIT swaps operands to evaluate the more register-heavy side first,
  turning `cur & mask` into a separate `ubfiz` stalling every iteration. Local indices are not swapped, so the index is
  stored into the same local the load will overwrite (`TryEmitElementAddress`), whose old value was just consumed. To
  stop the JIT from forward-substituting it back into the sole following use, a zero-code statement
  (`conv.ovf.u8.un; pop`—32-to-64-bit unsigned conversion, which cannot overflow) is placed between them. Applied only
  in host-addressed mode when source and destination locals match; elsewhere it saved a non-critical instruction while
  adding one on x64.
- **Loop-counter strength reduction.** Innermost-loop multiples of a loop counter (`&p[i * 3]`, or a field of 24-byte
  `a[i]`) are strength-reduced to loop variables incremented by the stride each iteration (`SteppedProducts`, analogous
  to LLVM loop strength reduction). Factors of 1, 2, 4, and 8 fold into loads and other powers of two are shifts, while
  other factors need a 3-cycle multiply on 2 or 3 execution units. The JIT's `StrengthReductionContext` only handles
  counters where every derived expression shares one step, missing loops that read a row and write a column. Each
  induction variable occupies a register for the whole loop, and reducing every address via `opt`'s `loop-reduce` slowed
  SQLite and libwebp on an Apple M4. Therefore this pass handles products only, at most four per loop, excluding loops
  with calls or needing more than 16 preheader instructions (shared subexpressions are computed once). Host-addressed
  mode only: linear memory masks every access anyway.
- **Branchless selects in loops.** The JIT emits conditional select instructions (`csel`, `cmov`) only outside loops
  ([Conditional selects](#values)), skipping every block that can reach itself. Every in-loop `select` thus remained a
  branch, costing up to ~50 instructions on data-dependent mispredictions. In host-addressed mode, `ChoicesWithoutJumps`
  computes `b + ((a - b) & mask)` instead. Because this adds two or three instructions over a well-predicted branch, it
  applies only to cheap, data-dependent cases:
  - absolute value (`llvm.abs`), value-or-zero, and two constants;
  - a number or its negation, computed as `(x ^ mask) - mask` for `-x` beside `x`, and as
    `(x ^ mask) + (mask & (C + 1))` for `C - x` (`~x` is `-1 - x`);
  - two 32-bit numbers put in order, that is, both the minimum and the maximum of one pair in one block, and other
    selects by a comparison of that pair (PNG's Paeth predictor);
  - two pointers where one is loop-invariant (e.g., compressors searching either half of a window). The difference is
    hoisted before loops invariant in both operands; when only an offset into the chosen pointer is accessed, that
    offset is applied to the base and the masked delta added.

  The mask is a sign bit spread by an arithmetic shift: of the operand for sign tests, of the operand shifted left for
  single-bit tests, of the 64-bit difference for ordered comparisons of up to 32 bits, and of `zext(a ^ b) - 1` for
  equality. Numbers of up to 16 bits are compared in 32 bits when the result has at most 32, which saves Arm64 from
  extending them to 64. These comparisons need no mask for two constants that are `2^n - 1` apart (`x == 1 ? 15 : 0`):
  the highest bits of the difference all equal its sign, so they are shifted down to the lowest `n` bits, and Arm64 can
  do that shift within a following addition. Single-bit tests, and sign tests of 32 or 64 bits, have only one such bit,
  so there the constants must be 1 apart. The mask is not made from the comparison's value because x64's `setcc` writes
  only 8 bits of a register and the JIT zero-extends in place, which makes each iteration wait for the previous one (a
  loop that applies signs took 0.75 ns per element instead of 0.32 ns); other conditions, such as 64-bit comparisons,
  still use it.

  A minimum or maximum alone stays a branch (making them branchless with 65535 slowed LZ4's best compression by 1.7%),
  as do two loop-varying pointers (0.8% slower there).
- **Branchless range decoding.** LZMA's range decoder takes one of two branches for each bit, on `code < bound`: one
  sets `range = bound`, the other subtracts `bound` from `range` and `code`, and both update the bit's probability and
  the symbol. The better the compression, the less predictable the branch. LLVM's backends compute both sides and select
  with `csel` or `cmov` (`EarlyIfConversion`), which the JIT does not do in loops (see the item above). In
  host-addressed mode, `DigitsWithoutJumps` therefore selects each result with a mask, the sign of the 64-bit difference
  `code - bound`: `code` becomes `code - (bound & ~mask)`, and the probability takes one mask and one shift. This is
  slower than a well-predicted branch (a small decoder took 2.5 times as long on all zeros), so it applies only to code
  with the shape of such a decoder: in a loop, `<`, `<=`, `>`, or `>=` compares integers of up to 32 bits, one side
  subtracts the bound from the compared number, and the two sides update a 16-bit probability with `p += (end - p) >> n`
  and `p -= p >> n`. At most three more values may depend on the outcome, both sides together have at most 14 simple
  integer instructions, and `!prof` weights of 8 to 1 or more keep the branch. Subtracting the bound alone is not
  enough: `if (at >= size) { at -= size; … }`, as in a ring buffer, is usually well predicted. xz's `lzma_decode` runs
  21% more instructions on Arm64, but a simulated branch predictor misses a third as often. Decompression takes 0.935 of
  its time on an Apple M4 and 0.930 on a Ryzen 7 255.
- **Loops with several entries.** A decoder that returns when its input runs out (bzip2's `BZ2_decompress`) resumes
  through a `switch` into the middle of its loops, and Duff's device starts the same way. The JIT recognizes only loops
  with one entry (`FlowGraphNaturalLoops::Find`). It weighs the blocks of other loops like code that runs once, so their
  variables end up on the stack. LLVM's backends do recognize such loops. In host-addressed mode, `EntriesOfLoops`
  therefore gives a loop one entry if a `switch` leads into its middle. This entry, the header, is the first one that is
  not reached from a `switch`, or the first of all if there is none (Duff's device). The blocks from the other entries
  up to the header are copied. Jumps from outside lead to the copy, which continues at the header, and phis merge the
  values after the loop. A phi cannot merge a result with several values (`cmpxchg`, `llvm.*.with.overflow`). If LLVM
  has moved the `extractvalue` for such a result to a later block, the pass first moves it back to the instruction that
  computes the result. The other passes for loops, which also need a single entry, then apply as well. At most 1,000
  instructions are copied per loop. The function may grow to half of the JIT's limit for blocks and three quarters of
  its limit for local references, counted as one per instruction and per phi that merging may need. A loop stays
  unchanged if the copy would contain an allocation, a landing pad, or a block whose address is taken, or if an
  `indirectbr` outside the loop lists a block that would be copied. It also stays unchanged if only a `goto` leads into
  its middle: with one entry, FLAC's bit reader (`FLAC__bitreader_read_rice_signed_block`) got one more jump per
  iteration, and decoding took 1.03x the time on an Apple M4. `BZ2_decompress` runs 0.85x as many instructions on Arm64
  (LLVM's code: 0.79x), and its machine code grows from 17 to 25 KB. On an Apple M4, bzip2 decompresses in 0.88x the
  time and Brotli in 0.98x.
- **Steps after uses.** For `found[n++] = x`, LLVM places the addition before the store. The old and the new number then
  overlap, and take two locals, two registers, and a copy for the next iteration. `StepsAfterUses` moves an addition of
  a constant that only feeds phis to the end of its block if the block uses the old number after it, so that the phi and
  its step share one local (see phi coalescing in [In locals](#in-locals)) and the step is one instruction on it. An
  addition stays in place where this gains nothing, because the old number is needed up to the end anyway: if the
  comparison for the block's branch uses it last, or if it is made in the same block and another block or a phi uses it
  too.
- **Loop-latch duplication.** LLVM loops share one latch (step and compare) targeted by every `continue`. Native
  compilers place the latch before the loop header so each iteration takes one jump (to the latch or back to the
  header). The JIT assumes 50/50 branch probability (`ThreeOptLayout`), placing the latch after one predecessor and
  forcing all other paths through two taken jumps (to the latch, then to the header)—four times as often as native code,
  hurting Apple M4 which initiates at most one taken jump per cycle. CIL cannot express branch probabilities. In
  host-addressed mode, `EndsOfLoops` copies the latch (up to four instructions plus branch, unless the latch heads an
  inner loop) into unconditional predecessors, leaving conditional predecessors sharing one latch that the JIT places
  before the header (unless the backedge needs its own block to reload a register). Loops are selected conservatively:
  an unconditional predecessor must run roughly as often as the likeliest conditional branch (`BlockFrequencies`), or
  half the other conditions' savings must outweigh it in loops entered with at most 24 integers and pointers.
  Duplicating for every loop gave Brotli's match search 1.3x as many jumps, and in LZ4's best compression (42+ live
  values) shifted register allocation for 5% more instructions; loops entered with more than 36 values stay unchanged
  unless no conditional branch targets the latch (in which case every path except one gets a copy, saving a jump
  unconditionally). Copies preserve single-value latch phis so they store before the branch rather than on the backedge.

### Products, sums, and bit fields

- **High bits of a product.** Speech and audio fixed-point filters compute `(int)(((long)a * b) >> 16)` in serial
  chains. Arm64 fuses widening and multiplication into `smull` when both operands are widened inside the product, but
  the JIT hoists loop-invariant widening out of the loop (unpreventable in CIL), leaving separate widening, 64-bit
  multiply, and shift. Shifting `a` left by 31 and `b` left by 33 minus the cut count produces the result as the upper
  half of a 128-bit product (`CutProducts`, `Ops.MultiplyAndCut`: `sbfiz; smulh`), with `b` prescaled once where it is
  computed. Opus speech encoding runs 0.984x instructions and 5% faster on an Apple M4. On other CPUs, the helper runs
  the original multiply and shift.
- **Reassociated sums.** Associative chains of `+`, `^`, `|`, or `&` can be reordered, yet source order often places
  loop-carried dependencies first: xz's 8-table CRC-32 starts with the four lookups depending on the previous iteration,
  stalling the CPU while the other four lookups are ready early. `LateNumbersLast` reorders chains by estimated
  readiness so late values combine last (like LLVM's `MachineCombiner`; the JIT keeps input order). Readiness is
  estimated by simulating each loop four times with typical latencies: loop-carried values slip by one iteration latency
  per pass, while stepped addresses barely slip. Chains stay unchanged if reordering saves no cycles, remain linear
  chains (the JIT linearizes trees anyway via `fgMoveOpsLeft`), keep constants last (matching the JIT), and place a
  non-multiplied, non-shifted operand first when available (so Arm64 folds products and shifts into subsequent adds).
- **Sign extensions.** LLVM IR writes `(long)(int)x` as two shifts, `(x << 32) >> 32`, and the overflow check
  `(int)x == x` as the unsigned comparison `x + 0x80000000 < 0x100000000`. LLVM's backends turn both back into sign
  extensions, but the JIT compiles them as written. `Widenings` therefore restores the sign extension, also of the low
  8 or 16 bits, and where the second shift is smaller (`(x << 32) >> 28`, which keeps a left shift). It takes one
  instruction (`movsxd` on x64, `sxtw` on Arm64), or none where an Arm64 operand can include it (`cmp x0, w0, sxtw`).
  On Arm64, QuickJS's `calls` benchmark runs 0.988x as many instructions, LZ4 at level 9 0.996x, and Opus speech
  0.998x.
- **Lowest set bits.** x64 has one instruction each for `x & (x - 1)` (`blsr`) and `x ^ (x - 1)` (`blsmsk`), which the
  JIT recognizes only if `x` comes first (`Lowering::TryLowerAndOpToResetLowestSetBit`). LLVM IR often has the
  difference first, so `EmitBinary` swaps the operands.
- **A variable number of low bits.** Code that reads or writes variable-length codes takes the lowest `n` bits of a
  number for each code, with a mask that it computes or reads from a table (Zstandard's has 32 masks). x64 does this in
  one instruction (`bzhi`, part of BMI2). The JIT uses it only for `x & ((1 << n) - 1)`, and only since .NET 11
  (`Lowering::TryLowerAndOpToZeroHighBits`), while LLVM IR usually has the mask as `~(-1 << n)`. `LowestBits` recognizes
  both, and in host-addressed mode also constant tables of the masks for 0 to at most 32 bits. `Ops.LowestBits` takes
  both `n` and the program's mask (or its table): it uses the instruction where the CPU has it, and the mask otherwise
  (as on Arm64). The JIT removes the other one. So a mask that the program computes once before a loop, as zlib's
  `inflate_fast` does, is never computed again inside it. On an Intel Xeon (Emerald Rapids), as Native AOT for
  `x86-64-v3` with a profile, Zstandard takes 0.94 of its previous time at level 1 and 0.96 at level 3. Without
  `IlcInstructionSet`, Native AOT compiles for older CPUs and does not use the instruction.
- **Shifted bit fields.** LLVM shifts before masking: `(x << 1) & 0x1fffffffe` is twice the low half of `x`. The JIT
  emits Arm64's single `ubfiz` only when truncation precedes the shift via a conversion, so `EmitCutAndShift` truncates
  to 8, 16, or 32 bits before shifting (Argon2 runs 0.91x instructions). Bitfield-indexed lookups
  (`table[(x >> 8) & 0xff]`) shift and mask directly to the entry offset (`EmitScaledBits`) instead of letting the JIT
  truncate, extend, and shift: `&base[(code >> 16) & 0xff]` with 16-byte elements becomes
  `base + ((code >> 12) & 0xff0)`. Otherwise the JIT emits two shifts, and its Arm64 additions cannot fold element
  scaling like LLVM's. This is used for entries larger than 8 bytes (such as interpreter variables) and smaller entries
  when the address also has a constant offset (e.g., the second of several tables) or is held for several accesses
  (e.g., a load and a store), since otherwise the shift folds into the access. Low-bit extractions stay unchanged there
  because x64 folds both shift and constant offset into the memory operand and would otherwise gain an instruction. The
  address of a table or array that is held through a loop on Arm64 ([In loops](#in-loops)) already includes the offset,
  so smaller entries count as having none there: one `ubfx` (since .NET 11) extracts the index, and the access scales
  it. This does not apply if only a part of the entry is read or written, because Arm64 scales by the size of the access
  alone. Bits that are already in place (`shorts[(x >> 1) & 63]`) are always only masked, which saves a shift on x64,
  and on Arm64 with .NET 10.

### In locals

- **Shared locals.** Values with non-overlapping lifetimes share locals. Lifetimes are single contiguous spans found by
  block-level liveness and allocated in one pass. `Liveness` walks backward from reading blocks to the defining block
  and records spans of blocks where the value is live-in: most values in large functions live one or two blocks, while
  persistent ones span thousands consecutively. A 32,000-branch function compiles in 5 seconds instead of 3 minutes with
  per-block bitvectors (where values with gaps at thousands of early returns have identical bits).
- **One local per value** (host-addressed mode). Shared locals are written at multiple sites, so the JIT treats them as
  one variable with one weight and spills them on register eviction even in read-only loops. Single-definition locals
  are stored once at definition if not kept in a register all the time (`lvSingleDefRegCandidate` in `lsra.cpp`) and
  evicted for free afterward. A phi and its coalesced inputs count as one value here. This reduces Arm64 instructions by
  up to 1.6%, libwebp lossless decode time by 9% on an Apple M4, and Zstandard decompression by 3 to 4%. Functions
  exceeding 800 estimated locals (`InliningOptions.RootLocalsNotShared`, using the estimate described under
  [Inlining](#inlining): `HasTooManyLocals`) recompile with shared locals. This is more than the 540 to 620 at which the
  JIT stops inlining, so helpers can remain calls below it, but on the M4 sharing costs more: compared with a limit of
  450, 82 benchmark paths take 0.994 of the time on average (yyjson's formatted output 0.88, Argon2id 0.92, X25519
  1.01). Functions exceeding 32 dedicated locals that fit within 32 when shared (`IsInlinedWithFewLocals`) also try
  shared locals, keeping them only if the resulting CIL fits the inlining threshold. Directly recursive functions always
  share locals: until tier-1 optimization kicks in (taking several calls and a moment), every local occupies stack frame
  space (368 bytes for 40 values vs. 64 bytes shared), which would bloat deep initial recursion. Mutually recursive
  cycles are not detected and use larger frames until optimized.
- **Copies of phis before loops.** A phi assigned along multiple paths before a loop and read inside the loop still has
  multiple definitions. `ValuesWrittenOnce` copies it once in its block so subsequent code uses a single-definition
  local. PCRE2 runs up to 2% fewer instructions on Arm64 and up to 2.5% faster on an Apple M4. Loop phis are not copied
  (adding a per-iteration move and possible store; xz ran 4% more instructions with it), nor are phis in methods using
  shared locals.
- **Phis.** Each phi is a local assigned along each incoming edge. Edge copies execute in parallel: when one reads what
  another writes, all sources are read first.
- **Phi coalescing.** A source variable assigned along multiple paths becomes a phi at merge points, requiring edge
  copies. Coalescing holds a phi and its incoming values (and transitively everything coalesced with them) in one local
  whenever neither is live while the other is written, restoring the original variable and eliminating edge copies. In
  SSA form, two values interfere iff one is live where the other is defined—with a phi defined at block entry and an
  edge writing it after the predecessor's last instruction reads, solely on that edge. Interference is checked precisely
  using block live-in/live-out sets and last-use positions, not linear-scan spans. Because only values in the same block
  can interfere, large coalesced sets test only overlapping blocks. Loop-carried values coalesce first. Functions
  carrying dozens of variables across hundreds of blocks were previously mostly copies: bzip2's resumable decoder
  dropped from 105,029 bytes of CIL and 2,086 locals to 21,295 bytes and 88 locals.

The UP kernel had at most 246 locals per method even before phi coalescing (9.7 on average, including 1.7 cached
masked-pointer offsets:
[Displacements and masked pointers](compiler-memory-and-calls.md#displacements-and-masked-pointers)), and no method hits
any limit where the JIT disables optimization. `KeepValuesOnStack` and `ShareLocals` disable these passes for compiler
diagnostics.

## A function as several methods

The JIT compiles a method without optimization at every tier if it exceeds any limit (`DEFAULT_MIN_OPTS_*` in
`compiler.h`): 60,000 bytes of CIL, 20,000 instructions, 2,000 blocks, 8,000 instructions naming a local, or 2,000
locals. Interpreter loops hit these limits: SQLite's `sqlite3VdbeExec` is 65,014 bytes in 3,257 blocks. Any function
exceeding a limit is recompiled as multiple methods (`MethodPlan`, `CompilerOptions.MethodLimits`; `--whole-functions`
disables splitting):

- **Helpers as a limit.** A function is also split if it uses more runtime helpers than the JIT can inline into one
  method. Past 922 locals the JIT stops inlining ([Inlining](#inlining)): the remaining helpers become calls, and no
  register holds a vector across a call.
  - **Estimate** (`MethodLimits.Locals`, 1,000): the method's locals and parameters, plus 4 per helper that takes or
    returns a vector, 5 per `Math.BigMul`, and 2 per other helper. It is separate from the estimate under
    [Inlining](#inlining), which counts 3 for every helper.
  - **Few helpers:** they may always use 40% of the limit, so a function with many values of its own is not split for
    them.
  - **Planning:** because the estimate is rough, the root method is planned for 80% of the limit. A part may use 125%,
    because an unrolled loop is a single block that cannot be split further.
  - **Fallback:** if no split has few enough helpers, only the JIT's other limits count. A function within these stays
    one method, and the helpers past the limit stay calls (`ge25519_elligator2` in libsodium, one long block).
  - **Effect** (with the limit of 800 under [In locals](#in-locals)): on x64, decoding music with Opus takes 0.81 of the
    time, signing with Ed25519 0.83, and compressing with Zstandard at level 3 1.02 to 1.04. On an Apple M4, splitting
    gains only in Opus (0.98).
- **Dominated regions as parts.** Each part consists of the blocks dominated by a single entry block, guaranteeing one
  entry point compiled as a method called by the root method. An interpreter retains its main loop and short or hot
  handlers in the root method while outlining long, cold handlers.
- **Cost model.** Outlining a part adds a call proportional to its execution frequency and removes its size from the
  root method. Frequencies are estimated statically (`BlockFrequencies`): 50/50 for branches, 1/8 as likely to exit a
  loop as to stay, 0 for paths that only terminate, equal across `switch` cases, refined by `__builtin_expect` or
  profile metadata (`!prof`). Size is then weighted by the minimum value needed to bring the root method within 19/20
  of every limit; choosing between a block's whole part and its nested sub-parts picks whichever has higher net value
  (size value minus call cost). Thus, when a hot interpreter opcode has a cold branch, only the cold branch is outlined.
  Parts under 96 instructions are not worth a call, and any parts that prove unnecessary are folded back into the root
  method, hottest first.
- **Block chains.** In a chain where each block dominates all following blocks, only tail regions fit, so the chain is
  peeled from the end: extract the largest fitting part, then the largest remaining, and so on. Shared targets of
  several parts (outer loop ends, error handlers) become separate parts to keep single entry. FFmpeg's Fourier
  transforms have this structure, combining every transform size in one function. If no split makes every method fit
  (e.g., a single huge block), the function remains one method.
- **State transfer.** Values share the same local numbering across methods while compiling, and each part method
  declares only the locals its code references. A part takes as parameters the function arguments it reads followed by
  locals live on entry that it may read or pass out before overwriting. It returns an integer exit code: 0 if the
  function returned, or an index identifying an external continuation block and the live-out locals written by the part
  along that path. The part stores those locals (and any return value) into a transfer area in the root method's frame;
  after the call, the root method reloads them and jumps to the target block (or calls the part entering at that block).
  Target-block phis whose values the root method already knows (constants and pre-call values) are assigned directly in
  the root method without transfer. When more than three paths exit to the same block, the two hottest stay separate and
  the rest merge into one transferring the union of their written locals. The hottest exit code is tested first with a
  comparison, and the rest with a `switch`. Values touch memory only across method boundaries and stay in registers
  inside each method. Transfer slots are packed without gaps, and the frame has room only for those in use.
  `__builtin_frame_address(0)` is also placed in the root frame when split, because a part's own frame disappears on
  return.
- **Local liveness.** Live ranges are known precisely for value/shared locals (live-in values and phis) and cached
  pointer offsets (re-read by loads, atomics, `memset`, etc.). Other locals (frame address, temporaries) are transferred
  conservatively wherever written or potentially read, except single-instruction temporaries, which are never
  transferred.
- **Measurement and naming.** Emitted methods are measured; if any still exceeds a limit, planning retries with
  proportionally smaller targets, then without the limit for helpers, and at last falls back to a whole function. Parts
  are emitted in the assembly's last class, named with the function name, `$`, and a number. In a stack trace, the
  part's frame has the line of the code, and the root method's frame that of the function.
- **Re-inlining hot parts.** The JIT checks its optimization limits before inlining, so a method just under the limits
  can grow larger via inlining and still be fully optimized. The hottest parts—up to three times the method limits
  (`MethodLimits.InlinedParts`), but within the limit for helpers, where inlining itself stops—are marked
  `AggressiveInlining`, and the remaining parts `NoInlining`. Parts with more than 32 locals or parameters are never
  marked, because the JIT does not inline them ([Inlining](#inlining)). Because the JIT inlines in code order until a
  method reaches about 920 locals, calls to parts are ordered from hottest to coldest. Inlined parts eliminate call
  overhead and transfer-frame traffic, at the cost of a slightly slower first JIT compile: PCRE2's `match` (2.5x the
  limits) runs in 0.62–0.95x the time on x64 and 0.84–0.97x on an Apple M4, with first-call time rising from 0.06 s to
  0.12 s. Recursive functions (direct or mutual, detected by `ModuleCompiler.IsRecursive`; indirect recursion through
  function pointers is not detected) use fewer, larger parts and re-inline none of them (`MethodCostOfRecursive`): they
  are entered frequently, so every call would pay the prologue/register cost and stack frame of all inlined parts—in two
  functions with 37 and 104 re-inlined parts, each recursion frame grew from 500 to 2,700 bytes, cutting a parser's
  maximum stack depth to one fifth. On the Apple M4, QuickJS calls took 1.10–1.13x as long with re-inlining (about 0.06
  of that is layout noise: adding dead stores at the start of `JS_CallInternal` yields 0.94–1.03x regardless of
  splitting). Even so, recursion through a part takes more stack, for a second frame at each level: a function with 400
  vector helpers reached a depth of 510,000 to 820,000 instead of 980,000, and in `isolated` mode 176,000 instead of
  930,000.

Dynamic stack frames (VLAs, `alloca`) split normally in linear-memory programs, where parts can update the program's
stack pointer. In host-addressed mode, the memory of dynamic-size locals belongs to the allocating method and ends with
it, so every allocating block and every block dominating it stays in the root method. QuickJS's interpreter loop
(`JS_CallInternal`, which `alloca`s its stack at entry) requires this: without splitting, a call-heavy script runs 26x
native instructions on Arm64, dropping to 1.7x with splitting and
[what is done for an interpreter's loop](#from-one-instruction-of-an-interpreter-to-the-next).

Functions that [call `setjmp`](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp) are never split,
nor are linear-memory functions that set `__stack_pointer` themselves (split, they would have a frame and restore the
pointer on return), nor any functions in an assembly for Rulidot's host (which declares its functions whole).

C-callable [machine code](aarch64.md#machine-code-for-aarch64-rilicaaarch64) functions split normally: the root method
saves and restores the machine stack pointer while parts continue using it. Functions called only by machine code are
not split in linear-memory programs because they have no transfer frame.

The limits at which the JIT stops optimizing apply only at run time; AOT compilers (Native AOT, crossgen2) ignore them.
Assemblies compiled solely ahead of time therefore benefit from `--whole-functions`: SQLite's paths run in 0.93 of their
time ([Compiled ahead](../programs-benchmark.md#compiled-ahead-native-aot)). The limit for helpers also applies there,
because AOT compilers stop inlining in the same way, but `--whole-functions` disables splitting for both. For
cryptography this costs more than it gains: with Native AOT on x64, Ed25519 signs in 0.90 and verifies in 0.92 of the
time without `--whole-functions`, while Opus takes as long with it as without it.

## The JIT's tiers

The compiler does not override runtime tiering, so methods follow the standard lifecycle: unoptimized tier-0 initially,
call counting for hot methods, tier-1 recompilation with dynamic PGO, and on-stack replacement (OSR) for long-running
loops. Marking a method `MethodImplOptions.AggressiveOptimization` bypasses tier-0, OSR, and profiling. No method is
marked, based on [The JIT's tiers and one function](../programs-benchmark.md#the-jits-tiers-and-one-function):

- **Dynamic PGO outweighs its overhead.** With profiling, the JIT keeps hot-block values in registers: in LZ4's
  compressor, 14% of samples hit frame-access instructions with PGO vs. 27% without; SQLite's bytecode loop takes 5 ms
  of an insert pass with PGO vs. 24 ms without.
- **OSR hurts functions called a few times with sequential loops** (such as bzip2's block sort). Leaving the first loop
  triggers OSR using only that loop's counts, missing the later loops where most time is spent. Marking bzip2's five
  such functions cuts compression time to 0.86x.
- **Shape alone cannot distinguish the two.** Marking every function with a loop—or every function with sequential
  loops—gives bzip2 that speedup, but slows LZ4 to 1.10–1.14x and Zstandard up to 1.07x.

ReadyToRun precompilation provides both benefits: methods run optimized code from the first call, collect counts in
optimized code, and recompile with full-call profiles without OSR. Under ReadyToRun, bzip2 compresses in 0.82x time
while other programs remain just as fast; Rulidot precompiles kernels this way for its containers
([Speed](../kernel.md#speed) in kernel.md).

For JIT-only runs, call-counting and OSR timing can also be tuned independently.
[The measurements](../programs-benchmark.md#packed-subtraction-and-jit-timing) include a configuration that adjusts
both without disabling dynamic PGO. These settings are process-wide.

## Where a `switch` goes

An IR `switch` compiles to a CIL `switch` (jump table) starting at 10 runs of contiguous cases targeting the same block,
provided values are dense enough. The JIT emits a table-length check, table load, and indirect jump: nine instructions
on Arm64 and seven on x64. Fewer runs compile to a binary search of comparisons (`FunctionCompiler.EmitSwitchRuns`):
two or three comparisons select among four runs. LLVM's AArch64 backend also switches to a jump table at 10. A run at
the boundary of the remaining range needs one comparison instead of two, and when the program guarantees no other value
(`default: __builtin_unreachable()`), the final run needs no test (`SwitchInst.IsAlwaysACase`: LLVM's `unreachable`
indicates this, whereas WebAssembly's is a trap). Zstandard's match search picks among four hashes at every position
and runs 3% fewer instructions with this.

## A jump to the address of a block

GNU C supports label addresses (`&&label`, LLVM `blockaddress`) and computed gotos (`goto *`, `indirectbr`), used by
interpreters to dispatch between instructions. Because CIL has no label addresses, each address-taken block in a
function is assigned a sequential 1-based integer (`BasicBlock.Number`: 1, 2, ...), and `indirectbr` compiles to a
`switch` over those numbers. Numbers are assigned as block addresses appear when reading the module (since static data
holds them); blocks whose addresses are never taken receive no number, leaving no gaps in the table. No block address
is null, and the difference of two addresses (stored in relative dispatch tables) is the difference of their numbers.
Jumping to any value other than one of the listed target blocks is undefined in C and traps here—unless its lower 32
bits match a target number, which is all `switch` checks.

## From one instruction of an interpreter to the next

Each bytecode handler ends with `goto *labels[*pc++ & mask]`. Compiled literally, this loads a block number from the
program's table, jumps through the JIT's switch table, and copies carried interpreter state in between. LLVM backends
eliminate much of this overhead, while the JIT does not, so the compiler transforms it before codegen:

- **Direct index dispatch** (`BlockTables`): when the label table is constant (`static const void *labels[]` in `gcc`
  and clang), the `switch` lists target blocks directly in table order, eliminating the memory load. Mutable tables are
  still loaded. An out-of-bounds index is undefined in C and traps as above (via its lower 32 bits).
- **Threaded dispatch** (`WaysToSwitches`): LLVM routes every handler to one dispatch block and duplicates it during
  machine codegen. Here, forwarding blocks that only jump to a `switch` are eliminated, saving one jump and one copy of
  all carried variables per handler.
- **Constant-offset pointer phis** (`PhisApart`): a pointer always at a fixed offset from another (e.g., `pc` when
  `next = pc + 4`) is folded into the constant offset of memory accesses instead of occupying a variable. Applied only
  to pointers used exclusively for loads and stores.
- **Redundant zero assignments** (`ValuesKnownOnWays`): after `if (trap) trap = f();`, removes LLVM's redundant
  assignment of 0 to `trap` on the path where it is already 0.
- **Folding element size into bitfield masks** (`FunctionCompiler.EmitScaledBits`): operand decoding shifts and masks
  directly to the offset of a variable, as described for "Shifted bit fields" under
  [Products, sums, and bit fields](#products-sums-and-bit-fields).

The remaining gap vs. native code is the JIT's own: `switch` still bounds-checks its index despite the mask, and adds
table offsets to a base address—10 instructions on Arm64 vs. 5 natively.

## The registers of an interpreter's loop

The JIT assigns each local a single live interval for the entire method. Values an interpreter carries between
instructions (program counter, stack pointer) remain live across calls made by complex handlers, competing for
callee-saved registers (10 on Arm64, 5 to 7 on x64) alongside loop-invariant state (context, frame, constants). When
live values exceed available callee-saved registers, the JIT spills overflow to memory on every instruction—in QuickJS's
`JS_CallInternal`, spilling the two variables used by every instruction. LLVM splits live intervals around calls.
`FunctionCompiler.Interpreters.cs` achieves the same in CIL for any `switch` of 16 or more cases in a loop with more
than 10 live integers and pointers:

- **Per-instruction changing values are spilled around calls:** stored to memory before a call and reloaded afterward,
  so the local itself is never live across calls and can use any register. Values are not re-stored until modified, and
  are reloaded only where some path reaches a use before another call. Calls to split method parts
  ([A function as several methods](#a-function-as-several-methods)) count as calls unless the part returns the value.
  Values computed for the current instruction before the `switch` (notably its opcode) receive the same treatment when
  needed after a call.
- **Loop-invariant values stay in memory**, not in callee-saved registers. Any later loop continuing from such a value
  after the interpreter finishes (`for (p = buffer; p < top; p++) release(p)`) gets its own local instead of spilling
  each iteration.
- **Repeated reads load once up to the next call** (`FunctionCompiler.Rests.cs`): if a loop-invariant value (or the
  frame's address) is read again before the next call, the first read also puts it into an ordinary local. So does the
  instruction that computes it before the loop: QuickJS sets up the frame of each call there and reads the same values
  several times. The local is not needed after a call, so it takes no callee-saved register and is never spilled.
  Keeping such a local alive across calls did not help: the JIT stores it where it is computed.
- **Spill slots lie near the end of the frame:** the JIT places locals in the order of their CIL index, and on Arm64 a
  local more than 256 bytes from the frame pointer takes two instructions (`mov x17, #-416; ldr x2, [x29, x17]`). In a
  function with an interpreter's loop, the slots used around calls therefore come first, then loop-invariant values,
  those read most often first.

Copying to an ordinary local does nothing for a value needed after a call because the JIT sees both are identical and
eliminates the copy. Instead, spill slots are locals whose addresses appear in a dead integer sum: the JIT treats them
as address-taken, keeps them in memory, and drops the dead sum.

Loops with fewer live values stay unchanged (Lua's has seven, which the JIT keeps in registers), as do loops where more
than four values change per instruction: SQLite's has eight, nearly all of its instructions make calls, and the extra
copies increased instructions in its function by 8%.

Loading repeated reads once and ordering the slots reduce QuickJS's Arm64 instructions to 0.952 to 0.995x, and
`JS_CallInternal` from about 9,950 to 8,500 instructions of code.

## The registers around a call that a loop seldom makes

Other loops also make occasional calls (a decoder refilling input, a search reporting a match) with more values live
across the call than callee-saved registers. The JIT spills overflow once at its last read or write before the call in
code order (`LinearScan::spillInterval`), which for an off-path call lies inside the hot loop itself—storing the loop
counter every iteration and, under register pressure, reloading it on the next. LLVM sinks the store into the calling
block.

`FunctionCompiler.SeldomCalls.cs` spills such values around cold calls using the same mechanism as interpreter loops.
Because each call incurs a store and reload per value, a value is spilled only when estimated call frequencies are at
most 0.3 of its loop reads and writes, and each call runs at most 0.3 times as often as any block containing a read or
write. A 0.5 threshold fails: an unknown `if` defaults to 0.5, and if its call actually runs every iteration, the loop
takes twice as long (x64, 12 values). Reads and writes in blocks visited by fewer than a quarter of loop iterations are
excluded, as are interpreter loops, whose dynamic frequencies cannot be inferred from code. A loop inside one of the
interpreter's instructions, such as the one in which QuickJS frees the arguments of a call, is treated like any other.
Values live across more than 32 calls in one loop are skipped, since individual estimates may hold while their sum
fails. Functions where no call has more live values across it than callee-saved registers (10 on Arm64) are untouched.

The frequency estimator adds one heuristic beyond LLVM's: a decrement-to-zero test (`if (--left == 0)`) is estimated
true once in 6 times unless one branch exits the loop (`BlockFrequencies.CountedDown`), modeling bit/byte buffer
counters that call a refill routine at zero. Because 1 in 6 is higher than actual refill rates, a value must be read or
written twice per iteration to be spilled. Counters reset to less than 7 are excluded; variable resets are unknown.
Across 80 loops with 9 to 24 values on x64, loops calling every 8th iteration take 0.85x time and every 64th take
0.82x (though 1 in 8 runs slower at every 8th, up to a third slower). When the variable is 1, they take 1.11x time (at
worst 1.55x). Loops modifying all 12 to 40 values every iteration slow down: over 2x at 1, and 1.25 to 1.4x at 8. The
same estimator guides function splitting (`MethodPlan`).

On Arm64, libjpeg-turbo's `decode_mcu_AC_refine` (which occasionally refills bits) runs a fifth fewer instructions, and
OpenJPEG's `opj_t1_cblk_encode_processor` (44 such calls, up to 38 live values) runs 7% fewer.

## A branch on two conditions

`if (a == 0 && b < c)` reaches codegen as one branch when the second comparison is cheap and side-effect-free: LLVM
evaluates both and branches on `and i1` (or `select` if the second might be poison; `or` for `||`). Emitted literally,
each comparison produces 0 or 1 in a register, combines them, and tests the result: eight instructions on x64 instead of
the four for two comparisons and jumps. The JIT does not split such conditions. Therefore, when a conditional branch's
inline condition ([Where values are held](#where-values-are-held): single use in the same block) is `and`, `or`, or such
a `select`, `FunctionCompiler.EmitJumpIf` emits separate branches recursively, inverting the branch for `xor` with
`true`:

```text
br (and (icmp eq a, 0), (icmp slt b, c)), then, else
                              ldloc a; brtrue else;  ldloc b; ldloc c; bge else;
                              then: ...
```

(Each half compiles to a compare-and-branch instruction, and `then` is the fall-through block:
[A branch on a comparison](#a-branch-on-a-comparison).)

Because splitting evaluates the second half only when the first leaves the outcome open, it applies only when nothing
computed inline for the second half has side effects: no call, store, atomic op, or volatile load. Skipping a plain load
is safe—it has no side effects and IR placed it there only because it could run safely. Evaluating the first half first
reverses `select` operand order (where the condition is last), which is also safe because inline values cannot modify
what one another reads ([Where values are held](#where-values-are-held)). Multi-use conditions remain in a local and
branch as before.

Across the twelve measured paths ([Counted](../kernel.md#counted)), a `<= 4 GiB` kernel executes 1.7% fewer instructions
in 2% fewer cycles (with 1.3% more branches and no extra mispredictions); a masking kernel executes 1.5% fewer
instructions in the same cycles.

## A branch on a comparison

CIL has two ways to branch on `a < b`: `clt` + `brtrue` (produced by compiling IR `icmp` then `br` instruction by
instruction, materializing 0 or 1 then testing it, and requiring extra `ceq; ldc.i4.0; ceq` for `!=`, `<=`, and `>=`),
or a fused `blt`. The JIT emits identical machine code for both, whether optimizing or not: the UP kernel's 23,450
methods produce identical bytes at tier 0 and 3,044,000 vs. 3,043,000 instructions fully optimized. Fused branches are
shorter in CIL, which governs `InliningPlan` and JIT size limits. Accordingly, when a branch's inline condition is a
comparison (`TryEmitCompareJump`), the compiler:

- **compares and branches in one instruction**, inverting the condition when branching on false (`bge` for not `slt`),
  and emitting `brtrue`/`brfalse` directly for zero or null comparisons;
- **tests a single bit for narrow-integer sign checks**: checking whether a byte is `< 0` tests only its MSB (`x & 128`,
  `test` or `tbnz`) without sign-extending to 32 bits (used per byte by SQLite's variable-length integers);
- **avoids jumping over a jump when the true target follows immediately**: branches on false to the other target instead
  of `brtrue next; br other`. (False fall-through already did this; when the other target has phis, edge copies remain
  between the jumps.)

This shrinks kernel CIL by 5% (10.31 MB to 9.78 MB for one CPU, 11.65 MB to 11.06 MB for multiple CPUs), bringing 106
more functions under 100 bytes for [inlining](#inlining).

**Known 0/1 booleans.** Because an `i1` lives in an `int32` with undefined upper bits, branching on a non-comparison
boolean normally tests `value & 1`. `KnownExtension` recognizes values guaranteed to be 0 or 1—`cmpxchg` success flags
and overflow-intrinsic flags (both produced by comparisons), plus phis and `select`s of such values—and omits the mask,
allowing the JIT to recognize repeated tests of the same value.

**Single-threaded `cmpxchg`** ([Atomic operations](#atomic-operations)) lowers to a load, comparison, and store.
Previously, storing the comparison result in a local, testing it for the store, and testing it again in the usual
following branch (`if (!try_cmpxchg(...))` lock fast paths) caused the JIT to materialize a flag and test it twice. Now
it branches directly on the comparison, setting the local to 1 on the storing path and 0 on the other, letting the JIT
propagate constants to the following branch. Acquiring an uncontended mutex:

```text
cmp qword ptr [rax], 0; sete cl; movzx rcx, cl; test ecx, ecx; je L1; mov [rax], rdx; L1: test cl, 1; jne done
cmp qword ptr [rax], 0; jne slow; mov [rax], rdx
```

Across all fully optimized x64 JIT code for the UP kernel, this cuts instructions by 0.97% (3,043,633 to 3,014,252) and
eliminates 6,300 of 8,600 flag-materialization sites. System calls execute 0.2 to 0.7% fewer instructions
([Counted](../kernel.md#counted)), entirely from this optimization (fused compare-and-branch affects only CIL size).

## The lines of the source

With `--debug` (`CompilerOptions.DebugInformation`), the compiler emits a Portable PDB mapping each method's code to its
C source file and line. The runtime reads it for stack traces
(`at Wasm.F5.__handle_sysrq(Int32, Int32) in .../drivers/tty/sysrq.c:line 611`) in exceptions and
`Environment.StackTrace` (used by Rulidot's host to answer kernel stack dumps).

- **Debug input.** Requires compiling with clang `-g`. The reader extracts each instruction's `DILocation` (file, line,
  column, and full `inlinedAt` call chain) and each function's definition line. Types and variables are ignored.
- **Identical codegen.** Line markers emit no CIL instructions and record offsets during method assembly, so kernel
  method bytes are identical with and without `--debug`. Debug records added by clang `-g` are excluded from the
  instructions seen by the reader (libLLVM attaches variable-value records beside instructions), so identical IR
  compiles identically regardless of debug metadata. Whether clang emits identical IR under `-g` depends on clang:
  clang 22 does for the kernel (matching functions, blocks, and instruction counts via `rilica inspect`), while clang 18
  inlines and lays out a dozen of the UP kernel's 23,400 functions differently.
- **Statement-level sequence points.** A statement runs from one empty evaluation stack to the next (one non-stacked
  instruction plus its inline operands). Because the runtime resolves a frame's location using the last empty-stack
  point before it rather than the call itself, sub-statement sequence points would never be matched. Each statement gets
  the line of its call (the last call if several), or of its ending instruction if it makes no call: stack frames land
  at calls or faults, which rarely match the ending instruction (`err = f(x); return err;` is one statement ending on
  the next line). In the UP kernel, 13,012 of 99,153 calls lie inside a statement, 1,280 on a different line than its
  end.
- **Inlined code** is attributed by default to the outermost `inlinedAt` call site in the owning function, matching .NET
  stack traces for JIT-inlined code. `--debug-inlined callee` (`InlinedLines.Callee`) reports the callee's line instead
  under the caller's function name: more exact, harder to read, and twice the PDB size (UP kernel: 523,433 vs. 271,746
  sequence points).
- **Missing lines.** The C compiler assigns no line, or line 0, to code merged from multiple lines. Such statements
  inherit the preceding line except at basic-block starts: offset lookup finds the last line at or before the offset,
  and the preceding block in method order is not necessarily a predecessor, which would report a plausible but wrong
  line. Block-start statements without a line therefore use the function's definition line. In the UP kernel, 31,610 of
  751,473 statements have no line (11,280 at block starts); among calls, 477 and 363.
- **PDB output.** Writes one document per source file using clang's `DIFile` path (adjusted via `-fdebug-prefix-map`),
  with C as the language and no source file hash (not provided by the reader). Emits one row per method and one
  1-column-wide sequence point per contiguous line run (IR records start locations only). The PDB ID is a content hash
  referenced by the assembly with a checksum, ensuring reproducible builds. `portable` writes a sidecar `.pdb` file;
  `embedded` compresses it inside the assembly, recommended when assemblies are copied or merged afterward (ILRepack
  preserves it and merges lines from merged assemblies). With `--static-link`, both cover the full merged assembly.
- **Debugger support** provides line breakpoints and stepping, without C locals or types.
