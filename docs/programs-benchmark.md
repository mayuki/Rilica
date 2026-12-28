<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# The benchmark of programs

[eng/bench/programs.sh](../eng/bench/programs.sh) measures how fast a program of C is as an assembly that Rilica
compiled, on libraries that many programs are made of: each library is compiled with a driver that times paths of
it, in several ways, and the ways are run in turns. This says what the benchmark runs, how its tables are read and
what it measured. How such a program is compiled is in [runtime-and-wasi.md](design/runtime-and-wasi.md#the-host-of-wasi-rilicawasi) (The host of WASI), and the
benchmarks of a kernel are in [kernel.md](kernel.md) (Speed).

For a side-by-side comparison of the final x86-64 instructions, timings after the packed subtraction change
and experiments with word width, see [Native AOT and clang](native-aot-comparison.md).

## The programs

| Library | Release | Paths |
|---|---|---|
| zlib | 1.3.1 | `deflate` at levels 1, 6 and 9, `inflate`, `crc32`, `adler32` |
| Zstandard | 1.5.7 | compression at levels 1, 3, 9 and 19 (four of its strategies), decompression |
| LZ4 | 1.10.0 | compression as it is by default and at level 9 (the high-compression half), decompression, in the frame format |
| bzip2 | 1.0.8 | compression in blocks of 900 kB, decompression |
| SQLite | 3.53.0 | a database in memory: rows inserted, an index built, rows looked up by key and by index, a table read through with a condition, groups and an order, a join, rows changed and deleted |
| libwebp | 1.6.0 | an image of 1,024 by 768 points compressed with loss and decompressed, a quarter of it without loss, and the image made smaller |
| Lua | 5.4.8 | its interpreter over programs of its own language: calls, loops of integers, a sort, strings, floating point in tables, objects for the collector |
| QuickJS | 2024-01-13 | its interpreter over programs of JavaScript: calls, loops of integers, a sort that calls back, strings and regular expressions, typed arrays, objects of a class |
| Opus | 1.5.2 | two seconds of stereo sound encoded and decoded, as music (a transform and numbers of floating point) and as speech (predictions, and integers that stop at the ends of their type) |
| Loops over arrays (`vector`) | the driver's own | bytes summed, counted and made upper case, the greatest of numbers, samples of sound mixed with saturation, the points of an image blended and made gray, a scaled sum and the lengths of `float`, a product of matrices of `double` |
| What is done to an image (`image`) | the driver's own | plain loops over the points of 1,280 by 960: a blur, the edges (Sobel), the mean and the middle one of nine points, another size, an even histogram, to YCbCr and back, turned by a quarter |

A driver ([eng/bench/programs](../eng/bench/programs), one file for a library and `bench.h` for what they share)
is a C program of the standard library and `clock_gettime` alone, so the same file is compiled for the host and
for WASI. It reads its input whole, and then for each path:

- **warms it up** for a second, and three passes at least (a pass is the path run once over the input), so that a
  runtime which compiles the code while it runs has compiled it for good;
- **times its passes** one by one for half a second more, and five at least, and prints the least and the median
  of them, the time of the very first pass, and a number of what the path made (a hash of the compressed bytes,
  of the rows a query gave), which every pass must make again.

The compressors pass their data through the libraries' streams in the pieces a tool reads a file in (64 KiB, or
what the library recommends), and keep their contexts between passes where the library has them to keep. So a
function of the library is called many times in a pass, and a runtime with tiers has it compiled in full within
the warm-up. Their input is the tar file of Zstandard's release followed by wasi-libc's archive of objects:
11.8 MB of C, text and code. The slowest levels are given the first megabytes of it (zlib 9 and bzip2 four,
Zstandard 19 one). SQLite's driver makes a table of 100,000 rows of its own numbers and touches no file. The image of
`webp` and `image` is computed as well (`photo.h`): noise of several sizes laid over each other, edges, and a sensor's noise. So is the sound of `opus`: two voices that glide, and noise.

The libraries are not in the repository. The script fetches each as its release and checks the archive's SHA-256,
and what it fetched and what clang made of it stays in `artifacts/bench/programs`.

The script runs on Linux and on macOS (with the bash that macOS has). There `--clang` or `CLANG` names a clang with a
target for WebAssembly, which Apple's has not: `CLANG=/opt/homebrew/opt/llvm@22/bin/clang`.

## The subjects

A subject is a way to compile the drivers and to run them:

| Subject | |
|---|---|
| `native` | The C compiled for the host by the same clang at `-O2`: what the C costs with nothing in between |
| `rilica` | Compiled for `wasm32-wasip1` to bitcode, linked with wasi-libc and compiled to an assembly by `rilica compile`, which [a host of the benchmark's](../eng/bench/programs/wasi-run) runs on the latest .NET runtime installed |
| `r2r` | The same assembly and the host that runs it, published with their code compiled ahead beside their CIL ([eng/bench/programs/r2r](../eng/bench/programs/r2r), ReadyToRun): the runtime starts with that code, counts in it, and its JIT compiles again what runs often |
| `aot` | The program and its [host](../eng/bench/programs/aot) published together with Native AOT for speed. The benchmark passes `--whole-functions` to Rilica by default because no JIT will compile this program, and `--widest-vector 128` unless the SDK is told of the processor's vectors (`-p:IlcInstructionSet=...`; [compiler-codegen.md](design/compiler-codegen.md#vectors), Vectors). |
| `musl` | The same C compiled for Linux on AArch64 and linked with musl (`eng/musl/build.sh`, once, before), which [another host](../eng/bench/programs/musl-run) runs: a program of 64 bits with a memory of its own. After `--address-model host` its pointers are addresses of the process, as a library's are that .NET code calls ([compiler-memory-and-calls.md](design/compiler-memory-and-calls.md#addresses-of-the-host), Addresses of the host) |
| `musl-aot` | The program for Linux on AArch64 with `--address-model host` and its [host](../eng/bench/programs/musl-aot), published together with Native AOT as `aot` is |
| `wasmtime`, `node` | The same C compiled for `wasm32-wasip1` and linked to a module of WebAssembly by wasm-ld with wasi-sdk's `libc.a`, on Wasmtime or on Node.js: what a runtime of WebAssembly makes of the same program of 32 bits |
| a directory | As `rilica`, by another checkout of Rilica: a worktree of the commit before a change |

After `rilica`, `r2r`, `aot`, `musl`, `musl-aot` or a directory, an option of `rilica compile` or a variable of the runtime makes one
more subject, as does after `r2r`, `aot` and `musl-aot` a property for the SDK that publishes them (`-p:NAME=VALUE`), and
`LABEL=` names it:

```sh
eng/bench/programs.sh                                   # native, rilica, and wasmtime and node where they are installed
eng/bench/programs.sh --programs zlib,zstd native rilica "lto=rilica --lto"
eng/bench/programs.sh --runs 9 before=../Rilica-before rilica
eng/bench/programs.sh rilica "nopgo=rilica DOTNET_TieredPGO=0"
eng/bench/programs.sh --programs sqlite native rilica aot "split=aot --whole-functions=false"
eng/bench/programs.sh rilica r2r aot "aot-v3=aot -p:IlcInstructionSet=x86-64-v3"
eng/bench/programs.sh native rilica musl "musl-host=musl --address-model host"
eng/bench/programs.sh --programs webp,image native "musl --address-model host" musl-aot
```

The `rilica` and `r2r` subjects keep the usual JIT limits. Use `"split=aot --whole-functions=false"`
to compile the same way for Native AOT. The historical tables below use that setting for `aot` and
`aot-v3`. The old `aot-whole` subject corresponds to today's `aot`.

An option of clang that begins with `-m`, after any subject, is for the clang that compiles the C for it:
`-msimd128` has it make the vectors of WebAssembly, of which `rilica compile` makes those of .NET
([compiler-codegen.md](design/compiler-codegen.md#vectors), Vectors), and the subject's objects are kept apart from those without.

```sh
eng/bench/programs.sh --programs vector native rilica "simd=rilica -msimd128" "wasmtime-simd=wasmtime -msimd128"
```

The first subject is what the others are compared with. The script prints two tables: every subject's least and
median milliseconds for a pass of each path with the ratio of its least to the first subject's, and the geometric
means of those ratios; and the same for the first pass of each path and for the start of the driver (a run that
measures nothing). `--values FILE` keeps every run's values.

Three things about the subjects are to be known when the table is read:

- **The host's code and that of `musl` are of 64 bits and the others' of 32.** A library may do its work in another way on each:
  Zstandard reads its bits and compares its matches eight bytes at a time on the host and four in a program of
  32 bits, and LZ4 hashes five bytes on the host for four (its compressed bytes differ, which the script says).
  The ratio to `native` has that in it, for a runtime of WebAssembly as for Rilica. `musl` has it not, but another
  C library than both, and code that clang made for another machine than the host's. (There is no C library for
  `wasm64`, the other way to a program of 64 bits.)
- **The module of WebAssembly is linked as Rilica links.** It has a stack of 1 MiB, which is Rilica's default,
  and copies and fills are instructions (`-mbulk-memory`), since Rilica makes block copies of `llvm.memcpy` as
  well. Zstandard is compiled without its file of assembly for x86-64 (`ZSTD_DISABLE_ASM`), so the host runs the
  C that the others run.
- **What those of 32 bits made is compared.** They run the same program, so a path's number is the same for
  `rilica`, `r2r`, `aot`, `wasmtime` and `node`, or one of them is wrong: the script says which and fails.

Node.js is run without V8's fast calls of its API (`--no-turbo-fast-api-calls`): Node.js 22 crashes in some runs
when its collector starts inside `fd_write` called that way. The drivers call WASI a few times in a pass, so
nothing of what is timed changes. Wasmtime keeps the code it compiled of a module between runs, so its start is
without that after the first.

## What was measured

Measured on a virtual machine of four cores (an Intel Xeon at 2.1 GHz) with clang 18.1.3, .NET 11.0.1, Wasmtime
52.0.0 and Node.js 22.24.0, seven runs of each subject in turns. `before` is Rilica `49180d9`, and `rilica` the
compiler after two changes that the first measurement led to (below). The time of a pass as a multiple of the
host's own code, by the least of the runs:

| Path | `native` | `before` | `rilica` | `wasmtime` | `node` |
|---|---|---|---|---|---|
| `zlib.deflate.9` | 277 ms | 1.26 | 1.27 | 1.27 | 1.25 |
| `zlib.deflate.1` | 107 ms | 1.65 | 1.60 | 1.36 | 1.33 |
| `zlib.deflate.6` | 313 ms | 1.33 | 1.33 | 1.29 | 1.21 |
| `zlib.inflate` | 35.4 ms | 1.10 | 1.03 | 1.24 | 1.12 |
| `zlib.crc32` | 2.68 ms | 1.37 | 1.37 | 1.91 | 1.60 |
| `zlib.adler32` | 3.84 ms | 1.08 | 1.09 | 1.47 | 1.03 |
| `zstd.compress.19` | 210 ms | 1.19 | 1.15 | 1.24 | 1.26 |
| `zstd.compress.1` | 27.8 ms | 1.37 | 1.29 | 1.39 | 1.34 |
| `zstd.compress.9` | 166 ms | 2.24 | 2.21 | 2.21 | 2.15 |
| `zstd.compress.3` | 43.8 ms | 1.43 | 1.43 | 1.37 | 1.33 |
| `zstd.decompress` | 9.74 ms | 1.56 | 1.53 | 1.52 | 1.55 |
| `lz4.compress.9` | 323 ms | 1.33 | 1.24 | 1.18 | 1.18 |
| `lz4.compress` | 22.9 ms | 1.41 | 1.42 | 1.31 | 1.29 |
| `lz4.decompress` | 7.58 ms | 0.98 | 0.97 | 1.04 | 0.96 |
| `bzip2.compress` | 300 ms | 1.42 | 1.46 | 1.21 | 1.14 |
| `bzip2.decompress` | 118 ms | 2.74 | 1.16 | 1.21 | 1.16 |
| `sqlite.insert` | 52.6 ms | 2.33 | 1.45 | 2.02 | 1.85 |
| `sqlite.index` | 55.4 ms | 1.43 | 1.20 | 1.44 | 1.32 |
| `sqlite.lookup` | 179 ms | 1.60 | 1.16 | 1.39 | 1.30 |
| `sqlite.scan` | 19.4 ms | 1.88 | 1.34 | 1.54 | 1.31 |
| `sqlite.group` | 174 ms | 1.47 | 1.18 | 1.39 | 1.30 |
| `sqlite.join` | 47.0 ms | 1.44 | 1.21 | 1.36 | 1.27 |
| `sqlite.change` | 65.8 ms | 1.67 | 1.30 | 1.44 | 1.34 |
| Geometric mean | | 1.49 | 1.30 | 1.40 | 1.31 |
| of the medians | | 1.45 | 1.27 | 1.38 | 1.31 |

By library, the geometric means are 1.27, 1.41 and 1.24 for zlib (`rilica`, `wasmtime`, `node`), 1.48, 1.51 and
1.49 for Zstandard, 1.20, 1.17 and 1.13 for LZ4, 1.30, 1.21 and 1.15 for bzip2, and 1.26, 1.50 and 1.37 for
SQLite. So:

- **All five compile and run as they are.** Nothing of the compiler was changed to make them run, and every path
  made what it made on Wasmtime and on Node.js, in every run.
- **An assembly is as fast as the same program on a runtime of WebAssembly**: 1.30 times the host's own code,
  where Wasmtime has 1.40 and Node.js 1.31; a path takes 0.93 times what it takes on Wasmtime and 1.00 times
  what it takes on Node.js (geometric means). It is the fastest of the three in SQLite (0.84 of Wasmtime's time
  and 0.92 of Node.js's), in `crc32` (1.37 for 1.91 and 1.60), and LZ4's decompression, which is copies for the
  most part, takes what the host's own code takes in all three.
- **What is slower in all three is the program itself**, of 32 bits and with another C library than the host's.
  Zstandard at level 9 takes 2.2 times the host's and its decompression 1.5, whatever runs them.
- **Two functions were past what the JIT optimizes**, and those were where an assembly was slower than both
  runtimes (`before`). The JIT compiles a method without optimizing it when the method is past one of its limits
  (60,000 bytes of CIL, 20,000 instructions, 2,000 blocks, 2,000 locals, 8,000 uses of locals), at every tier.
  `BZ2_decompress`, which is all of bzip2's decoding in one function, was 105,029 bytes of CIL (33,427
  instructions, 2,086 locals), and seven tenths of its instructions loaded or stored a local, for the values of
  phis in the main. With a phi and
  its values in one local it is 21,295 bytes with 88 locals, and `bzip2.decompress` is 1.16 for 2.74.
  `sqlite3VdbeExec`, the loop that runs SQLite's bytecode, was 78,418 bytes (43,750 instructions, 3,269 blocks),
  and still 65,014 with the phis' locals shared. It was compiled as 40 methods from then on, the loop with the short
  instructions (28,725 bytes) and 39 of the long ones, each of which the JIT optimizes: SQLite's paths take 0.76 of
  the time they took (`sqlite.insert` 0.62, `sqlite.scan` 0.71). Both are in [compiler-codegen.md](design/compiler-codegen.md#where-values-are-held) (Where values
  are held, A function as several methods). No other function of the five is past a limit (the next are 27,790
  bytes in SQLite and 25,275 in bzip2), and none of a kernel is ([kernel.md](kernel.md), What was measured).
- **The phis' locals are a little everywhere**: the other three libraries take 0.98 to 0.99 of the time they
  took, with a fifth less CIL in their largest functions (`inflate` is 11,442 bytes with 41 locals for 16,323 with
  144).
- **Slower than on both runtimes with every function optimized** were `zlib.deflate.1` (1.60 for 1.36 and 1.33),
  `lz4.compress` (1.42 for 1.31 and 1.29) and `bzip2.compress` (1.46 for 1.21 and 1.14). What they were looked
  into for is below.

**The three that were slower than on both runtimes** were looked into with samples of the processor's clock
(`perf record -e cpu-clock`, with `DOTNET_PerfMapEnabled=1` and `DOTNET_EnableWriteXorExecute=0` so that a sample
has its method's name) laid over the JIT's listing of a method (`DOTNET_JitDisasm`, `DOTNET_JitDisasmWithCodeBytes`).
Measured again after what that led to, five runs, on the same machine at another time (`main` is Rilica `0454db0`,
which is `rilica` of the table above):

| Path | `main` | after | `wasmtime` | `node` |
|---|---|---|---|---|
| `zlib.deflate.1` | 1.57 | 1.25 | 1.26 | 1.23 |
| `zlib.deflate.6` | 1.31 | 1.20 | 1.25 | 1.21 |
| `zlib.deflate.9` | 1.26 | 1.22 | 1.26 | 1.22 |
| `lz4.compress` | 1.36 | 1.37 | 1.28 | 1.32 |
| `lz4.compress.9` | 1.25 | 1.26 | 1.18 | 1.18 |
| `bzip2.compress` | 1.47 | 1.50 | 1.23 | 1.15 |
| Geometric mean of the 23 | 1.30 | 1.28 | 1.39 | 1.33 |

- **zlib: a jump that data decides.** When its window moves, `deflate` subtracts the window's size from every
  entry of its table of positions and stops at zero (`slide_hash`), which LLVM makes `llvm.usub.sat` of. The helper
  for it was a comparison and a jump in the JIT's code, taken or not by what the data is. The JIT makes a
  conditional move of such code only outside a loop, so in a loop every helper that chooses (a `select`, the least
  of two) is a jump; for most of them that is as well, and for this one it is not. Without a jump
  ([compiler-codegen.md](design/compiler-codegen.md#values), Values) `deflate` takes 0.80 of its time at level 1, 0.92 at level 6 and 0.96 at level
  9, and is as fast as on the two runtimes.
- **bzip2's compression is slow by the JIT's profile, and not by its code.** Run without the profile
  (`DOTNET_TieredPGO=0`) or without tiers, `main` takes 1.23 to 1.25 times the host's, which is Wasmtime's time.
  `BZ2_blockSort` and `BZ2_compressBlock` are called once per 900 kB block (five times per pass with
  the current input cap, as measured below). Without the profile in that run they were compiled for good
  after 30 calls. With it they did not reach that point during the run. The listing from
  `DOTNET_JitDisasmSummary` shows instrumentation and loop replacement only. Each call starts
  in the code that counts and goes over to code compiled for the loop it is in (on-stack replacement). And where
  they are compiled for good with the profile (`DOTNET_TieredPGO_InstrumentOnlyHotCode=0` counts from the first
  call) the pass is no faster, 1.5 times the host's still: what was counted is the turns before each loop was left
  for its replacement. Nothing in the CIL says how a method is to be profiled. A
  method that is marked to be optimized at once (`AggressiveOptimization`) would have neither, and no profile
  where it helps: the same programs with every loop compiled so (`DOTNET_TC_QuickJitForLoops=0`) take 1.37 at the
  geometric mean for 1.30, SQLite's inserts 1.77 for 1.41. Not changed; what was found of it since, and what makes
  the path as fast as on Wasmtime, is below (Precompiled for the runtime, The JIT's tiers and one function).
- **LZ4's compression is not explained.** Its functions are optimized, and their selects and least-of-two are no
  calls now, which changed nothing in the time. What the samples show is values moved between registers and the
  frame in its loops, which is the JIT's choice of registers; what in the CIL would have it choose better is not
  found.
- **Some methods called their helpers.** In the code of bzip2's five methods that take the time, 44 selects were
  calls of `Ops.Select32`, as were 22 of the least or greatest of two and 5 shifts of two words: the JIT had
  stopped inlining into them, as it does in a method that has come to its count of locals
  ([compiler-codegen.md](design/compiler-codegen.md#a-function-as-several-methods), The JIT's limits). They are compiled without a helper now, which changed nothing that
  the times of these programs tell.

**The first pass and the start.** The first pass of a path has in it what compiled the code, and the code as it
was first compiled. At the median of the runs it takes 2.3 times the host's in an assembly (the geometric mean
over the paths; 1.2 to 11), and 1.4 times on Wasmtime, which compiles the module before it starts it, and on
Node.js. A driver that reads the input and measures nothing ends after 57 ms as an assembly (75 ms for SQLite's),
6 ms compiled for the host, 12 to 15 ms on Wasmtime (with the code it kept from the run before) and 45 ms on
Node.js.

**Other ways to compile and to run an assembly** were five runs of four subjects, before the two changes, against
`rilica` as it was by default: with `--lto` a pass takes 1.01 times as long at the geometric mean, without the
JIT's profile (`DOTNET_TieredPGO=0`) 1.00 times and without its tiers (`DOTNET_TieredCompilation=0`) 0.99 times,
which is nothing on this machine, where single paths were a tenth apart either way. The first passes take 0.88 of
their time without the profile and 0.80 without the tiers, where the code is optimized when it is first compiled,
and a start is 100 ms for 65 ms then.

The same four ways again with the compiler of `main`, three runs: 1.30 by default, 1.36 without the profile, 1.37
with every method that has a loop optimized at once (`DOTNET_TC_QuickJitForLoops=0`) and 1.34 without tiers. The
profile is worth most to SQLite (its inserts 1.41 for 1.80, its paths 1.2 to 1.4 for 1.3 to 1.8) and to LZ4's
compression at level 9 (1.22 for 1.30), and costs bzip2's compression (1.50 for 1.23). So an assembly is run as .NET runs it
by default.

### Compiled ahead (Native AOT)

This five-run comparison used the earlier benchmark command
`eng/bench/programs.sh --runs 5 native rilica aot "aot-whole=aot --whole-functions" wasmtime node`. `aot` is the
assembly and its host as one executable, `aot-whole` the same with no function compiled as several methods. The
first column is the least of the runs compiled for the host, the others are the least against it.

| Path | `native` | `rilica` | `aot` | `aot-whole` | `wasmtime` | `node` |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `zlib.deflate.9` | 277 ms | 1.28 | 1.30 | 1.30 | 1.27 | 1.25 |
| `zlib.deflate.1` | 114 ms | 1.57 | 1.58 | 1.58 | 1.29 | 1.26 |
| `zlib.deflate.6` | 319 ms | 1.32 | 1.35 | 1.35 | 1.27 | 1.23 |
| `zlib.inflate` | 36.4 ms | 1.04 | 1.08 | 1.08 | 1.23 | 1.09 |
| `zlib.crc32` | 2.77 ms | 1.35 | 1.32 | 1.32 | 2.33 | 1.53 |
| `zlib.adler32` | 3.82 ms | 1.08 | 1.13 | 1.08 | 1.51 | 1.09 |
| `zstd.compress.19` | 208 ms | 1.19 | 1.27 | 1.26 | 1.27 | 1.28 |
| `zstd.compress.1` | 27.9 ms | 1.34 | 1.47 | 1.47 | 1.39 | 1.34 |
| `zstd.compress.9` | 166 ms | 2.30 | 2.21 | 2.23 | 2.21 | 2.09 |
| `zstd.compress.3` | 43.0 ms | 1.45 | 1.52 | 1.51 | 1.41 | 1.36 |
| `zstd.decompress` | 9.74 ms | 1.54 | 1.62 | 1.59 | 1.53 | 1.56 |
| `lz4.compress.9` | 324 ms | 1.23 | 1.30 | 1.31 | 1.18 | 1.18 |
| `lz4.compress` | 23.7 ms | 1.37 | 1.44 | 1.45 | 1.26 | 1.29 |
| `lz4.decompress` | 7.31 ms | 1.03 | 1.07 | 1.06 | 1.10 | 1.04 |
| `bzip2.compress` | 296 ms | 1.48 | 1.18 | 1.17 | 1.22 | 1.17 |
| `bzip2.decompress` | 119 ms | 1.13 | 1.17 | 1.15 | 1.19 | 1.15 |
| `sqlite.insert` | 54.0 ms | 1.43 | 1.72 | 1.60 | 1.98 | 1.86 |
| `sqlite.index` | 56.3 ms | 1.22 | 1.21 | 1.18 | 1.37 | 1.32 |
| `sqlite.lookup` | 180 ms | 1.16 | 1.23 | 1.18 | 1.41 | 1.31 |
| `sqlite.scan` | 19.7 ms | 1.35 | 1.56 | 1.29 | 1.52 | 1.35 |
| `sqlite.group` | 177 ms | 1.18 | 1.26 | 1.18 | 1.39 | 1.31 |
| `sqlite.join` | 47.8 ms | 1.18 | 1.25 | 1.18 | 1.36 | 1.26 |
| `sqlite.change` | 66.0 ms | 1.31 | 1.40 | 1.27 | 1.43 | 1.34 |
| Geometric mean | | 1.31 | 1.36 | 1.32 | 1.41 | 1.32 |
| of the medians | | 1.28 | 1.39 | 1.40 | 1.42 | 1.34 |
| of the first passes | | 2.36 | 1.39 | 1.38 | 1.44 | 1.40 |

- **The code compiled ahead is not faster than the JIT's once that is warm**: a path takes 1.04 times as long in
  `aot` as in `rilica` at the geometric mean, which is at the edge of what this machine tells. By library it is
  1.02 for zlib, 1.04 for Zstandard, 1.05 for LZ4, 1.08 for SQLite and 0.91 for bzip2. The JIT compiles for the
  processor it runs on and with what it counted in the first passes; the compiler ahead has neither.
- **`bzip2.compress` is the one path that is much faster ahead** (1.18 for 1.48), and is then what it is on
  Wasmtime and Node.js (1.22, 1.17). It is one of the three paths that were slower than on both runtimes above, and what makes
  it slow is something the JIT does and the compiler ahead does not: the profile it counts, as found there. The
  other two are as they are under the JIT (`zlib.deflate.1` 1.58 for 1.57, `lz4.compress` 1.44 for 1.37); these
  runs were before the subtraction that stops at zero was compiled without a jump.
- **A function left whole is as fast or faster where nothing is past a limit ahead**: SQLite's paths take 0.93 of
  their time with `sqlite3VdbeExec` as one method (`sqlite.scan` 0.83, `sqlite.insert` 0.93), and the others 0.98
  to 1.00, which they should, as nothing of them is in parts. The calls into the parts and the locals handed
  over are what a part costs. So `--whole-functions` is what to give for an assembly that is only compiled ahead;
  `aot-whole` is then 1.32 over all, as `rilica` (1.31) and Node.js (1.32) are.
- **The first pass and the start are where it is far ahead.** The first pass of a path takes 1.4 times the host's
  for 2.4 under the JIT (`sqlite.insert` 1.7 for 10.9), as on Wasmtime and Node.js. A driver that measures
  nothing ends after 9 to 11 ms (5 ms for SQLite's), for 60 to 80 ms under the JIT, 7 ms compiled for the host
  (2 ms for SQLite's), 12 to 17 ms on Wasmtime and 45 to 50 ms on Node.js.
- **The executables** are 2.0 to 2.6 MB (3.9 MB for SQLite's), with the runtime and the host in them, and the SDK
  takes 8 to 20 seconds to make one.

**Precompiled for the runtime (ReadyToRun).** Five runs of seven subjects with Rilica `8ca97f4`:
`eng/bench/programs.sh --runs 5 native rilica r2r aot "aot-v3=aot -p:IlcInstructionSet=x86-64-v3" wasmtime node`.
`r2r` is the assembly and its host published with their code compiled ahead beside their CIL, on the same
runtime as `rilica`, and `aot-v3` is `aot` compiled for a processor that has AVX2 (the compiler ahead takes
x86-64-v2 else). The first column is the least of the runs compiled for the host, the others are the least
against it.

| Path | `native` | `rilica` | `r2r` | `aot` | `aot-v3` | `wasmtime` | `node` |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `zlib.deflate.9` | 319 ms | 1.22 | 1.22 | 1.23 | 1.23 | 1.26 | 1.24 |
| `zlib.deflate.1` | 132 ms | 1.25 | 1.25 | 1.28 | 1.26 | 1.26 | 1.23 |
| `zlib.deflate.6` | 369 ms | 1.20 | 1.21 | 1.22 | 1.22 | 1.25 | 1.22 |
| `zlib.inflate` | 41.7 ms | 1.05 | 1.05 | 1.07 | 1.07 | 1.18 | 1.10 |
| `zlib.crc32` | 2.72 ms | 1.43 | 1.43 | 1.44 | 1.42 | 2.02 | 1.84 |
| `zlib.adler32` | 4.21 ms | 1.08 | 1.08 | 1.08 | 1.05 | 1.29 | 0.98 |
| `zstd.compress.19` | 220 ms | 1.20 | 1.19 | 1.30 | 1.20 | 1.27 | 1.29 |
| `zstd.compress.1` | 31.6 ms | 1.38 | 1.36 | 1.49 | 1.45 | 1.38 | 1.34 |
| `zstd.compress.9` | 169 ms | 2.03 | 1.95 | 1.93 | 1.91 | 1.91 | 1.86 |
| `zstd.compress.3` | 45.6 ms | 1.37 | 1.38 | 1.47 | 1.43 | 1.34 | 1.32 |
| `zstd.decompress` | 10.1 ms | 1.59 | 1.57 | 1.56 | 1.56 | 1.56 | 1.62 |
| `lz4.compress.9` | 370 ms | 1.25 | 1.24 | 1.30 | 1.30 | 1.18 | 1.17 |
| `lz4.compress` | 27.1 ms | 1.35 | 1.36 | 1.41 | 1.41 | 1.26 | 1.30 |
| `lz4.decompress` | 7.66 ms | 1.02 | 1.02 | 1.03 | 1.02 | 1.06 | 1.03 |
| `bzip2.compress` | 329 ms | 1.49 | 1.22 | 1.18 | 1.18 | 1.23 | 1.14 |
| `bzip2.decompress` | 121 ms | 1.13 | 1.10 | 1.14 | 1.14 | 1.17 | 1.13 |
| `sqlite.insert` | 62.2 ms | 1.45 | 1.48 | 1.79 | 1.75 | 2.04 | 1.89 |
| `sqlite.index` | 55.8 ms | 1.21 | 1.20 | 1.28 | 1.27 | 1.42 | 1.34 |
| `sqlite.lookup` | 184 ms | 1.19 | 1.19 | 1.26 | 1.26 | 1.48 | 1.39 |
| `sqlite.scan` | 22.2 ms | 1.35 | 1.36 | 1.54 | 1.56 | 1.52 | 1.36 |
| `sqlite.group` | 185 ms | 1.23 | 1.25 | 1.29 | 1.28 | 1.41 | 1.34 |
| `sqlite.join` | 48.7 ms | 1.20 | 1.21 | 1.28 | 1.27 | 1.37 | 1.30 |
| `sqlite.change` | 73.3 ms | 1.32 | 1.32 | 1.42 | 1.40 | 1.44 | 1.36 |
| Geometric mean | | 1.29 | 1.28 | 1.33 | 1.32 | 1.38 | 1.32 |
| of the medians | | 1.29 | 1.27 | 1.33 | 1.31 | 1.37 | 1.32 |
| of the first passes | | 2.30 | 1.38 | 1.32 | 1.30 | 1.39 | 1.38 |

- **Precompiled, an assembly is as fast as under the JIT alone, and `bzip2.compress` is what it is elsewhere**:
  a path takes 0.99 of its time at the geometric mean (1.00 for zlib and LZ4, 0.99 for Zstandard, 1.01 for
  SQLite), and bzip2's compression 0.82 of it, 1.22 times the host's for 1.49, which is Wasmtime's 1.23. The
  runtime starts a method in its precompiled code, counts in code that is optimized as well, and its JIT compiles
  the methods that run often again with what was counted, so the code that runs in the end is the JIT's with its
  profile, as it was. Over all paths that is 0.92 of the time on Wasmtime and 0.97 of the time on Node.js.
- **The first pass is what it is on a runtime of WebAssembly**: 1.38 times the host's, for 2.30 under the JIT
  alone (`sqlite.insert` 2.2 for 10.1, `zstd.decompress` 1.6 for 5.3). A driver that measures nothing ends
  after 32 to 45 ms, for 62 to 84 ms.
- **The assembly is 2.7 to 3.3 times its size** with the code beside the CIL (SQLite's 4.4 MB for 1.6 MB).
- **Slower than on both runtimes is LZ4's compression still** (1.36 for 1.26 and 1.30, at level 9 1.24 for 1.18
  and 1.17), in every way an assembly is compiled.
- **For a processor with AVX2, ahead**, the executable takes 0.99 of its time: 0.97 for Zstandard
  (`zstd.compress.19` 1.20 for 1.30), and nothing that this machine tells for the others. The integer code of
  these programs has little that the newer instructions do. The host of `aot` is compiled by the SDK's own
  version of the compiler ahead now; it was .NET 10's, where `rilica` ran on .NET 11, and the two made code that
  takes the same time (0.99 to 1.00 over LZ4 and Zstandard).

### The JIT's tiers and one function

Why bzip2's compression is slow under the JIT alone was looked into again,
with the samples laid over every version of a method that the JIT made in a run.

- **The code that runs was compiled for a loop, with the counts of the loop before it.** `BZ2_blockSort` (the
  sort of a block, with what is inlined into it) is called once per block and stays in loops, one after
  another. Its first loop only clears a table. A call starts in code that counts, and when a loop has turned
  often enough the JIT compiles the method from that loop on (on-stack replacement), optimized with what was
  counted until then: the first loop, and nothing of the loops that follow, where the time is. The JIT's listing
  names that code `Tier1-OSR` "with Synthesized PGO": the counts it does not have are made up by rule. By them it
  keeps what the later loops use in the frame: 57% of the method's samples are on instructions that read or write
  the frame, and 26% in the code for the same loop compiled without a profile (`DOTNET_TieredPGO=0`), which is
  7,027 bytes for 10,232. The whole pass takes 507 ms so, 402 ms without the profile and 414 ms without tiers.
- **Optimized at once, that function is fast and others are slow.** A method marked
  `MethodImplOptions.AggressiveOptimization` has neither the code that counts nor a profile. With bzip2's five
  functions of that kind marked by name (a hook in the compiler, for the measurement), `bzip2.compress` takes
  0.86 of its time and `bzip2.decompress` 0.99. With every function that has a loop marked, or every one with
  loops one after another, bzip2's compression is as fast, and `lz4.compress` takes 1.14 times its time,
  `lz4.compress.9` 1.10, `lz4.decompress` 1.04, `bzip2.decompress` 1.06, Zstandard's paths 1.00 to 1.07 and
  zlib's 0.97 to 1.04 (four runs, by the least).
- **What the profile gives** is the registers, to the blocks that run. In LZ4's compressor 14% of the samples
  are on instructions that touch the frame with the profile and 27% without; `sqlite3VdbeExec`, the loop that
  runs SQLite's bytecode, costs 5 ms of a pass of inserts with it and 24 ms without, with the place in the
  bytecode and its counters in the frame.
- **Precompiled, such a method is not taken over in a loop**: the listing has `BZ2_blockSort` as a method that is
  optimized and counts (`Instrumented Tier1`) and then as `Tier1`, compiled with the counts of whole calls. That
  is the 0.82 above, with the profile kept everywhere else, so no function is marked by the compiler
  ([compiler-codegen.md](design/compiler-codegen.md#the-jits-tiers), The JIT's tiers).
- **Nothing else was found to take out.** In the optimized code of all that runs in the five programs, the only
  calls into Rilica's runtime are the copy of a long block (`CopyLong`), the traps, and the image's load, and
  divisions are 2 to 109 instructions in a program. With functions of up to 200 or 400 bytes inlined wherever
  they are called (100 is the plan's size) and no profile, SQLite's paths take 0.97 to 1.00 of their time
  without it: more inlining is not what the profile gives. And with the JIT tracking twice the locals it tracks
  in a method (`DOTNET_JitMaxLocalsToTrack=800`, which is 2,048), a pass takes 0.99 of its time at the geometric
  mean, under the JIT alone and precompiled (three runs), which is nothing on this machine.

**Vectors.** `vector` is ten loops of the driver's own, which clang makes vectors of where its target has them,
and for WebAssembly it has them with `-msimd128` only. Three runs of seven subjects; the host's code is clang's
for x86-64 as it is by default (vectors of 128 bits), and the machine has AVX2 and AVX-512. The least time of a
pass, against the host's:

| Path | `native` | `rilica` | with `-msimd128` | `wasmtime` | with `-msimd128` | `node` | with `-msimd128` |
|---|---|---|---|---|---|---|---|
| `vector.sum` | 1.09 ms | 3.64 | 1.66 | 3.62 | 1.64 | 3.65 | 1.13 |
| `vector.count` | 1.68 ms | 3.58 | 1.25 | 3.12 | 1.17 | 3.09 | 1.78 |
| `vector.upper` | 0.79 ms | 35.65 | 1.01 | 10.29 | 1.08 | 9.13 | 1.07 |
| `vector.max` | 0.41 ms | 1.47 | 0.61 | 3.48 | 0.63 | 3.43 | 0.60 |
| `vector.mix` | 0.39 ms | 25.15 | 1.60 | 6.76 | 2.07 | 6.33 | 2.88 |
| `vector.blend` | 2.14 ms | 1.37 | 1.35 | 1.24 | 1.22 | 1.30 | 1.26 |
| `vector.gray` | 0.50 ms | 2.75 | 7.05 | 2.28 | 3.07 | 2.13 | 2.77 |
| `vector.saxpy` | 0.54 ms | 2.14 | 1.05 | 1.83 | 1.09 | 1.53 | 1.12 |
| `vector.length` | 0.35 ms | 3.28 | 1.30 | 2.98 | 1.27 | 3.09 | 1.20 |
| `vector.matrix` | 0.83 ms | 3.23 | 1.62 | 4.36 | 1.44 | 2.54 | 1.40 |
| Geometric mean | | 4.14 | 1.46 | 3.36 | 1.35 | 3.07 | 1.38 |

- **With vectors an assembly takes a third of its time** over the ten (1.46 times the host's for 4.14), and is
  where the runtimes of WebAssembly are with theirs (1.35 and 1.38). Every subject made the same of every path.
- **`vector.gray` is slower with vectors**, everywhere: for WebAssembly clang's vectorizer reads every fourth
  byte one by one, sixteen loads and sixteen elements put into a vector, with the addresses out of a vector of
  sixteen indices. An assembly has that vector as one of 512 bits and takes the elements out of it again, 2.6
  times the time of its scalar loop; Wasmtime and Node.js take 1.3 times theirs.
- **`vector.blend` is not vectorized for WebAssembly** (clang leaves its loop over the four bytes of a point
  scalar there), so it says nothing of vectors.
- **Two scalar loops of an assembly are far slower than a runtime's**: `vector.upper` 3.5 times Wasmtime's and
  `vector.mix` 3.7 times (a byte or a sample chosen by a comparison in each turn). That is the code without
  vectors, which this measurement only found; it is not looked into.

**The five libraries with vectors.** Compiled with `-msimd128` they have vectors in 194 of their 2,311
functions, of integers and pointers, and of 256 and 512 bits among them. All five are compiled and make what
they make on Wasmtime. Three runs of `rilica` and `wasmtime`, each with and without: an assembly takes 1.01 of
its time at the geometric mean, and the module on Wasmtime 1.01 of its own. Nothing in them is a loop that
vectors carry. The one path that differs in both is `lz4.decompress`, 1.19 and 1.18 of its time with vectors, so
by what clang makes of it and not by how it is run: its checksum, as below.

**With vectors, for AArch64.** clang makes vectors for AArch64 without being asked, and among them some of more
than 512 bits, which an assembly computes in parts ([design.md](design/compiler-codegen.md#vectors)). Three runs of `native`,
`musl --address-model host -march=armv8-a+nosimd` and `musl --address-model host` (700 ms of warm-up, 300 ms and
five passes timed), on a Xeon of 2.1 GHz with AVX-512, .NET 11.0.1 and clang 18. The least time of a pass against
the host's, as geometric means, and the paths that vectors change by more than a tenth of their time:

| Paths | Without vectors | With |
|---|---:|---:|
| zlib (6) | 1.05 | 1.06 |
| Zstandard (5) | 1.21 | 1.17 |
| LZ4 (3) | 1.07 | 1.17 |
| bzip2 (2) | 1.19 | 1.20 |
| SQLite (7) | 1.21 | 1.21 |
| The five libraries (23) | 1.15 | 1.15 |
| `vector` (10) | 3.30 | 0.85 |
| `zstd.decompress` | 1.27 | 1.09 |
| `lz4.decompress` | 0.93 | 1.15 |

- **Loops of arithmetic take a quarter of their time**, and less than the host's where the JIT has 512 bits for what
  clang compiled to 128 for x86-64 (`vector.sum`, `count` and `max`: 0.48, 0.38 and 0.64).
- **The libraries take the time that they took.** LZ4's decompression is slower with vectors, by its checksum (below).
- Every subject made the same of every path. With `DOTNET_EnableAVX512=0` an assembly with vectors still takes 0.03 to
  0.71 of its time without them in `vector`, and 0.85 to 1.21 in the libraries. On
  Arm64 .NET has 128 bits, and computes wider vectors by halves: the next measurement.

**On Apple silicon.** An Apple M4 (10 cores, macOS 27.2) with .NET 11.0.0 and Homebrew's clang 22.1.8, three runs, a
warm-up of 500 ms, 300 ms and five passes timed. The code is an assembly's on Arm64 here, and the host's own is compiled
for the same architecture. The least time of a pass against the host's, as geometric means. The columns are of two
measurements, `native rilica "musl --address-model host"` and, after a merge that did not change the last of them by
more than 0.02 in the libraries, `native "nosimd=musl --address-model host -march=armv8-a+nosimd" "musl --address-model
host"`:

| Paths | `rilica` (wasm32) | `musl`, addresses of the host | the same without vectors |
|---|---:|---:|---:|
| zlib without `crc32` (5) | 1.22 | 1.09 | 1.14 |
| Zstandard (5) | 1.58 | 1.21 | 1.25 |
| LZ4 (3) | 1.31 | 1.19 | 1.10 |
| bzip2 (2) | 1.45 | 1.22 | 1.25 |
| SQLite (7) | 1.43 | 1.20 | 1.18 |
| The five libraries without `crc32` (22) | 1.40 | 1.18 | 1.18 |
| `zlib.crc32` | 6.47 | 5.82 | 5.88 |
| `vector` (10) | 9.20 | 1.79 | 8.71 |

- **A program for AArch64 is nearer to the host's code than one for wasm32**, by a sixth over the libraries: it has 64
  bits and vectors as the host has them.
- **`crc32` is another program on the host.** clang compiles for Apple's processors as they are, which have an
  instruction for the CRC, and zlib uses it where the compiler says so. Compiled for any Armv8 (`native
  -march=armv8-a`) the host takes 3.3 times as long, and an assembly 1.8 times that.
- **The JIT's vectors of 128 bits are enough for most loops of `vector`**: `count`, `upper` and `matrix` take the host's
  time (1.00 to 1.06). `blend` (4.9 to 5.3), `sum` (3.3) and `mix` (2.9 to 3.4) are the furthest from it, for which no
  reason was looked for. `length` has two times, 0.12 and 0.65 ms, in the runs of one subject.
- **In the libraries vectors give and take**: Zstandard and zlib are a little faster with them, and LZ4's decompression is
  slower here too (1.08 for 0.88), as is `sqlite.group` (1.30 for 1.14).
- The first pass takes 3.6 times the host's, and a driver that measures nothing ends after 35 to 63 ms (5 to 11 ms
  compiled for the host).
- The programs of the table had musl's `malloc`, which now takes `malloc-musl.o` to have. With .NET's, measured in the
  same turns, the libraries take the same time (1.26 for 1.26, `crc32` among them). What an allocation alone takes is in
  [linux-syscalls.md](design/linux-syscalls.md#a-malloc-that-is-nets) (A `malloc` that is .NET's).

**LZ4's decompression with vectors is slower by its checksum.** The driver's frames have a checksum of what was
compressed (XXH32), which compression and decompression compute over the whole input. Its loop has four independent
sums, each multiplied by a constant in every turn, and clang puts the four into a `<4 x i32>`. A turn cannot begin
before the multiplication of the last has ended, and `vpmulld` takes 10 cycles on this Xeon where `imul` takes 3.
`musl --address-model host` with LZ4's files compiled in one way or the other, four or five rounds in turns, the least
time of a pass:

| `lz4.c`, `lz4frame.c`, `lz4hc.c` | `xxhash.c` | `lz4.decompress` |
|---|---|---:|
| Without vectors | Without | 6.0 ms |
| With | With | 7.3 ms |
| With | Without (`-fno-slp-vectorize`) | 6.1 ms |
| Without | With | 7.2 ms |

- **It is the same everywhere that clang does so.** For wasm32 with `-msimd128` a pass takes 8.0 ms, and 6.7 with this
  file compiled without (6.6 with no vectors at all). For the host clang does it as well, by `pmuludq` where there is no
  SSE4.1: 6.5 ms, and 5.6 with `-fno-slp-vectorize` (6.8 and 5.6 with `-mavx2`). That is why the assembly without
  vectors was faster than the host's code.
- **The compiler does nothing about it.** The code of the loop is what the loop says. In C, on the same input, the
  loop takes 1.8 ms with four `imul` and 2.9 with `vpmulld`. With two `vpmuludq` for it, or a rotation in one
  instruction, it takes 2.6 at best. And it depends on the processor: `vpmulld` takes 3 cycles on Zen 3 and 4
  ([uops.info](https://uops.info/html-instr/VPMULLD_XMM_XMM_XMM.html)), and an assembly does not know where it will run.
- **What a program can do**: compile `xxhash.c` with `-fno-slp-vectorize`, or use a newer xxHash than the 0.6.5 that
  LZ4 1.10.0 comes with. Version 0.8.2 keeps the loop from being vectorized, for AArch64 and WebAssembly too, and says
  why where it does so. In LZ4's place for its own it gives 6.1 ms. A frame has no checksum unless it is asked for
  (`contentChecksumFlag`), and `LZ4_decompress_safe` computes none.

**How far the numbers go.** The machine is a virtual one, and a path takes one of two times on it for seconds at
a stretch, in every subject (Zstandard's decompression 10 or 15 ms compiled for the host). The least of seven
runs is mostly of the faster, and the medians are a tenth to a third above the least. The table tells 1.2 from
1.5; it does not tell 1.30 from 1.35, and a change of the compiler of a few percent is to be measured on a quiet
machine with more runs.

## Packed subtraction and JIT timing

A separate run on a Xeon Platinum 8573C VM (Debian 13 x64, clang 19.1.7, .NET 11.0.1,
Wasmtime 52.0.0 and Node.js 24.22.3) compared two changes independently. The old compiler was
`c2db47f`. The first change is in the generated assembly. The second is an experiment with runtime
settings and changes no CIL.

The same drivers, input, bitcode and WebAssembly modules were reused across three rounds. The order
of the subjects rotated each round. The table gives the median of the three per-run medians, in
milliseconds per warm pass. Each path warmed up for at least 500 ms and three passes, then ran for
at least 250 ms and three more passes. This is a shorter run than the historical measurements above.
The first pass is reported separately. To repeat the comparison with an unmodified checkout beside this one
(the script prints minimums as well, and runs both checkouts even where they emit identical code):

```sh
eng/bench/programs.sh --runs 3 --warm-up 500 --time 250 --passes 3 --values results.txt \
  before=../Rilica-before rilica \
  "timing=rilica DOTNET_TC_CallCountThreshold=2 DOTNET_TC_CallCountingDelayMs=0 DOTNET_OSR_HitLimit=1000" \
  wasmtime node
```

| Path | Before | Rilica | Timing | Wasmtime | Node.js |
|---|---:|---:|---:|---:|---:|
| `bzip2.compress` | 433.97 | 433.97 | 343.63 | 336.79 | 327.42 |
| `bzip2.decompress` | 131.41 | 131.41 | 125.31 | 121.80 | 124.92 |
| `zlib.deflate.9` | 326.29 | 340.67 | 322.06 | 356.69 | 364.86 |
| `zlib.deflate.1` | 149.26 | 138.87 | 131.11 | 145.30 | 135.46 |
| `zlib.deflate.6` | 400.34 | 367.76 | 387.05 | 387.15 | 386.34 |
| `zlib.inflate` | 35.57 | 35.28 | 35.39 | 41.39 | 38.10 |
| `zlib.crc32` | 3.28 | 3.26 | 3.26 | 4.57 | 3.87 |
| `zlib.adler32` | 3.81 | 3.80 | 3.80 | 4.62 | 3.65 |
| `lz4.compress.9` | 389.69 | 389.69 | 382.60 | 365.27 | 397.77 |
| `lz4.compress` | 30.18 | 30.18 | 30.56 | 28.33 | 29.16 |
| `lz4.decompress` | 6.66 | 6.66 | 6.65 | 6.74 | 6.67 |
| `zstd.compress.19` | 238.47 | 238.47 | 208.26 | 223.82 | 222.32 |
| `zstd.compress.1` | 35.26 | 35.26 | 35.17 | 35.74 | 35.12 |
| `zstd.compress.9` | 263.52 | 263.52 | 261.53 | 265.13 | 251.80 |
| `zstd.compress.3` | 53.44 | 53.44 | 53.22 | 51.21 | 50.70 |
| `zstd.decompress` | 12.76 | 12.76 | 14.41 | 12.67 | 13.10 |
| `sqlite.insert` | 78.92 | 78.92 | 84.09 | 108.49 | 95.56 |
| `sqlite.index` | 62.00 | 62.00 | 60.40 | 65.15 | 59.98 |
| `sqlite.lookup` | 206.52 | 206.52 | 202.21 | 220.29 | 205.40 |
| `sqlite.scan` | 25.53 | 25.53 | 26.38 | 27.73 | 25.03 |
| `sqlite.group` | 201.69 | 201.69 | 188.61 | 216.30 | 200.86 |
| `sqlite.join` | 50.66 | 50.66 | 49.39 | 55.65 | 52.13 |
| `sqlite.change` | 77.49 | 77.49 | 77.49 | 84.87 | 78.35 |
| Warm, relative to before | 1.000 | 0.994 | 0.976 | 1.042 | 0.993 |
| First, relative to before | 1.000 | 0.988 | 0.859 | 0.571 | 0.660 |

The Timing column runs the new assembly with three CoreCLR settings changed. Only zlib matched the
packed operation. For the other four libraries the old and new assemblies were identical, so
the Before and Rilica columns share one observation in each round. All 32-bit subjects produced the
same check value on every path. The last two rows are geometric means of the per-path ratios.
Treat differences of a few percent with caution on this VM.

**What the JIT generated.** In `fill_window`, clang unrolled a backwards loop four times. The compiler
then [packed four independent saturating subtractions](design/compiler-codegen.md#values) into one word. With
`DOTNET_JitDisasm='*fill_window*'`, the Tier1 loop on this processor loads eight bytes with `vmovq`,
subtracts with `vpsubusw` and stores eight bytes with `vmovq`. The JIT moved the broadcast and saturating
narrowing of the amount out of the loop. A prototype with `Math.Min` on the amount instead still had a
comparison, a branch and a broadcast per four entries. The scalar code handles the remainder in both.

**What the runtime settings changed.** Call counting starts immediately and requests promotion after
two calls. Raising the OSR hit limit delays replacement of a running loop (CoreCLR reads the numeric
environment variable as hexadecimal, so `1000` is 4096 hits, not a number of loop iterations).
These are implementation settings for experiments. They apply to the entire process and are not set
by Rilica. In a separate three-run check of `bzip2.compress` alone the default median was 421 ms.
Changing only the OSR hit limit gave 404 ms. Combining it with the two call-counting settings gave
331 ms. Turning on instrumentation from the first call as well gave 338 ms.

**Other trials.** In LZ4, the IR clamps distances to 65535 before storing them in a table.
Compiling `llvm.umin.i32(x, 65535)` without a jump, by OR-ing in the negative of the unsigned comparison
and keeping the low 16 bits, gave 378 ms against 384 ms at level 9 and 30.1 against 30.3 ms at the
default level (three runs). Compiling the library at `-Os` gave 390 and 30.5 ms. Neither provided
enough evidence for a change.

**When to use the settings.** The measured warm geometric mean was close to Node.js with or without
the settings. Most of the improvement from changing JIT timing came from bzip2 compression and
Zstandard level 19. Zstandard decompression went the other way. At the first pass of bzip2 compression
the cost rose from 628 to 754 ms. An application doing one pass could lose more than a warm pass saves.
Measure the particular workload before using these settings.

The current driver caps bzip2 input at 4 MiB. Relinking the native driver with GNU ld
`--wrap=BZ2_blockSort` and `--wrap=BZ2_compressBlock` and counting both functions gave **five** calls
of each per pass, with the same result hash as the 32-bit subjects. At three warm-up and three timed
passes that is just 30 calls in the entire run, before allowing for any delay in counting. In a separate
JIT listing of the short run, `BZ2_blockSort` had only instrumented Tier0 and Tier1-OSR versions
(10,202 bytes for the latter) by default. With the settings it also reached ordinary Tier1 (7,544 bytes).
Both optimized listings reported synthesized PGO. Code size by itself does not explain the difference.

**Does the difference last?** Two longer comparisons ran only `bzip2.compress` with 1 s of warm-up
(at least three passes) and 24 timed passes, reversing the order for the second pair. In the first
pair the JIT listings confirmed that **both** configurations reached ordinary Tier1 for both methods.
The medians of the final ten passes were 433 ms by default and 341 ms with the settings. With the
listing off in the second pair they were 371 and 338 ms. The default improved over time (437 ms in
the first five timed passes of that second run). The short test overstates what a long job can expect
in that run, and the two pairs do not establish a single steady-state speedup.

**The compiler change alone.** The packed code reduced the time of zlib levels 1 and 6 in each
round. Level 9 had a higher median but a lower minimum (320 vs 323 ms). Five more rounds running just
levels 9 and 1 in alternating subject order (850 ms warm-up, at least 450 ms and five passes timed)
gave 337.31 to 332.13 ms at level 9 and 145.67 to 134.18 ms at level 1. The direction at level 9
varied. Level 1 improved in all five pairs. A separate run of level 1 alone with .NET 10.0.16
(three rounds, 700 ms warm-up, at least 350 ms and five passes timed) also improved, from 142.50
to 134.66 ms.

**With addresses of the host.** The change above recognized the loop as clang writes it for wasm32, and only
with 32-bit pointers. Level 1 was therefore slower for `musl --address-model host` than for wasm32, while
the other levels were faster. Samples of the running code showed that the whole difference was in
`fill_window`: 23 ms of a pass at level 1, where wasm32 took 6 ms (with `adler32_z`, which the JIT inlined
into it for the host). Every other function was as fast or faster. The compiler now finds the neighbors by
[computing with their addresses](design/compiler-codegen.md#values), and `fill_window` takes 9 ms. Five rounds of all of
zlib's paths, in turns, the least milliseconds of each and the ratio to native:

| Path | Native | wasm32 before | wasm32 | Host before | Host |
|---|---:|---:|---:|---:|---:|
| `zlib.deflate.9` | 277 | 341 (1.23) | 329 (1.19) | 301 (1.08) | 282 (1.02) |
| `zlib.deflate.1` | 117 | 136 (1.16) | 131 (1.12) | 148 (1.27) | 127 (1.09) |
| `zlib.deflate.6` | 321 | 380 (1.18) | 373 (1.16) | 364 (1.13) | 334 (1.04) |
| `zlib.inflate` | 35.6 | 37.1 (1.04) | 37.3 (1.05) | 35.1 (0.99) | 34.3 (0.96) |
| `zlib.crc32` | 2.30 | 3.30 (1.44) | 3.30 (1.44) | 2.58 (1.12) | 2.58 (1.12) |
| `zlib.adler32` | 3.60 | 3.85 (1.07) | 3.86 (1.07) | 3.88 (1.08) | 3.86 (1.07) |

For wasm32 the loop still subtracts from four entries at a time, so the differences between its two columns
are mostly the machine's. Level 1 run alone gave 151.5 to 135.6 ms for the host on .NET 11.0.1, and 145.4
to 131.9 ms on .NET 10.0.16. The assemblies of Zstandard, LZ4, bzip2 and SQLite are the same as before.

### The CRC of zlib

zlib's `crc32` has two ways, and the compiler chooses: tables, or AArch64's instructions for it where clang is given
`-march=armv8-a+crc` (`"crc=musl -march=armv8-a+crc --address-model host"`). On a processor of AArch64 the second is what
the native library has too. x64 has no such instruction, and what stands for it there ([compiler-memory-and-calls.md](design/compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64), The
instructions for a CRC) is not slower than the tables but for a single byte. One call from an aligned address on a Xeon
of 2.1 GHz with .NET 11.0.1, the least of 6 rounds in nanoseconds; native is the same C by clang for x64, with the
tables:

| Bytes | Native | Tables | `+crc` | `+crc` / tables |
|---:|---:|---:|---:|---:|
| 1 | 2.9 | 3.2 | 4.3 | 1.33 |
| 4 | 10.1 | 10.3 | 10.3 | 1.00 |
| 8 | 19.5 | 19.6 | 5.0 | 0.26 |
| 16 | 38.5 | 38.2 | 9.1 | 0.24 |
| 64 | 133 | 131 | 21.2 | 0.16 |
| 256 | 146 | 148 | 30.6 | 0.21 |
| 1,024 | 309 | 328 | 50.0 | 0.15 |
| 4,096 | 873 | 965 | 154 | 0.16 |
| 16,384 | 3,278 | 3,656 | 607 | 0.17 |
| 65,536 | 12,553 | 14,042 | 12,386 | 0.88 |
| 1,048,576 | 201,829 | 225,762 | 204,077 | 0.90 |

- **From 19,200 bytes on zlib has three sums in one loop**, a third of the data each, so that a processor of AArch64 has
  an instruction to begin while it waits for another. Such a loop is compiled as it is written: about 5 GB/s, where the
  loop with one sum, which is folded, comes to 27.
- **The single byte** takes a nanosecond more, for the count of the words that are not there.
- From an address that is not aligned the bytes before the first word are looked up one by one (2.5 ns each), as they are
  with the tables: 0.17 to 1.01 times the tables' time from 4 bytes on.

### Images, for AArch64 on x64

`webp` and `image` were added to see at the level of machine code what an assembly does more than the host's own program,
and `vector` measured again. The drivers are compiled for Linux on AArch64 with `--address-model host`, and run by the JIT
(`musl --address-model host`) and as Native AOT (`musl-aot`). Before is Rilica `fcb00d0`. The median of five runs, each
divided by one of `native` beside it, on a Xeon with AVX-512 (Emerald Rapids), clang 18.1.3 and .NET 11.0.1 (the machine is
shared, and one path differs by 10% from one time to the next):

| Path | `native` | JIT before | JIT | AOT before | AOT |
|---|---:|---:|---:|---:|---:|
| `image.blur` | 0.92 ms | 0.71 | 0.63 | 4.10 | 0.76 |
| `image.edges` | 1.46 ms | 0.64 | 0.51 | 2.23 | 0.84 |
| `image.mean` | 0.51 ms | 11.81 | 1.30 | 20.90 | 1.23 |
| `image.median` | 0.50 ms | 2.54 | 0.91 | 2.49 | 0.93 |
| `image.resize` | 4.18 ms | 1.20 | 1.16 | 1.18 | 1.15 |
| `image.equalize` | 0.81 ms | 1.23 | 1.26 | 1.25 | 1.24 |
| `image.ycc` | 5.27 ms | 1.35 | 0.40 | 1.33 | 0.65 |
| `image.turn` | 1.88 ms | 0.99 | 0.99 | 1.00 | 0.99 |
| Geometric mean of `image` | | 1.51 | 0.83 | 2.35 | 0.95 |
| `webp.lossy.encode` | 50.23 ms | 1.79 | 1.31 | 1.78 | 1.25 |
| `webp.lossy.decode` | 2.86 ms | 1.80 | 1.45 | 7.28 | 1.50 |
| `webp.lossless.encode` | 72.54 ms | 1.51 | 1.46 | 1.55 | 1.52 |
| `webp.lossless.decode` | 3.18 ms | 1.39 | 1.23 | 1.36 | 1.29 |
| `webp.scale` | 2.81 ms | 1.76 | 1.62 | 3.85 | 1.96 |
| Geometric mean of `webp` | | 1.64 | 1.41 | 2.54 | 1.48 |
| `vector.sum` | 1.33 ms | 0.52 | 0.61 | 1.42 | 0.79 |
| `vector.count` | 2.74 ms | 0.29 | 0.32 | 0.90 | 0.42 |
| `vector.upper` | 1.04 ms | 0.88 | 0.87 | 0.88 | 0.90 |
| `vector.max` | 0.59 ms | 0.62 | 0.62 | 0.60 | 0.60 |
| `vector.mix` | 0.50 ms | 1.20 | 0.99 | 1.54 | 1.07 |
| `vector.blend` | 2.02 ms | 0.86 | 0.33 | 0.55 | 0.43 |
| `vector.gray` | 0.71 ms | 0.77 | 0.42 | 0.63 | 0.46 |
| `vector.saxpy` | 0.67 ms | 0.97 | 1.01 | 0.97 | 0.97 |
| `vector.length` | 0.47 ms | 0.99 | 0.98 | 0.99 | 1.03 |
| `vector.matrix` | 0.83 ms | 1.31 | 1.33 | 1.28 | 1.30 |
| Geometric mean of `vector` | | 0.78 | 0.68 | 0.92 | 0.74 |

What the time had been spent on, by samples of both programs' machine code:

- **Shuffles.** libwebp's intrinsics for NEON turn matrices and put halves of vectors together. Each `shufflevector` was a
  shuffle by places in memory, and one of two vectors three instructions. `ITransform` was 1,485 bytes of code with those,
  and is 633 now; the host's version with SSE2 has 869.
- **Products of 16 bits** were computed in 32, by an instruction of ten cycles, and so were the rounded higher halves that
  a quantizer is made of.
- **Vectors of 256 and 512 bits under Native AOT**, which are calls of methods there: 7.3 times the host's time for a
  decompressed image, most of it in the conversion of its colours. `--widest-vector 128` has none
  ([design.md](design/compiler-codegen.md#vectors)).
- **Bytes that become numbers of 32 bits**, four vectors of one: each quarter was taken out of the 16 bytes and widened
  twice. The halves are widened once now, and those again. This was found on an Apple M4, whose loops of sums had become
  slower than before by vectors of 128 bits.
- **Vectors of 48 bytes**, which is 16 points of three colours, went through memory in pieces of other sizes than they
  were read in.
- **Divisions by a constant** (`image.mean`: nine points added and divided by 9) were done for one element after the other,
  by a call of the runtime for each vector.
- **The least and the greatest of two bytes** were a jump each, which a processor cannot foretell: 73% of the time of
  `image.median` was the 14 points of each row that are left over from its vectors.
- **Sums of two products and averages**, of which libwebp's transformations and its filters are made, took three to six
  instructions where there is one.
- **Shifts by another count for each element** took a loop of 80 instructions without AVX2, so under Native AOT: 6% of what
  `webp.lossless.encode` runs.

What is left:

- **Other algorithms.** The host's `native` is not always the same C: `webp.scale` and `webp.lossless.encode` have loops
  with SSE2 in libwebp where the version for AArch64 has only C.
- **`vector.sum` and `vector.count`** take 0.76 and 0.85 times as long with `--widest-vector 512`, where there is AVX-512.

An address that several loads share (`table[i].bits`, `table[i].value`) was tried as an address of each, which is no
instruction of its own on x64: 1 to 3% fewer instructions were run over seven programs, and no path took less time.

### Images, on Arm64

The same programs were looked at in what the JIT makes of them for Arm64. There is an emulator that counts each block of
code (`qemu-aarch64` 9.2 with a plugin), which runs .NET for Arm64 as well as a program of the machine's own; the two are
made of the same bitcode here, so their functions can be laid side by side. The instructions that one pass of the paths runs,
with the driver's checks, each divided by those of the program in machine code. Before is Rilica `8193801`:

| | Machine code | JIT before | JIT |
|---|---:|---:|---:|
| `webp.lossy.decode` | 660 million | 1.49 | 1.24 |
| `webp.lossy.encode` | 1,632 million | 1.52 | 1.29 |
| `webp.scale` | 455 million | 1.23 | 1.12 |
| all paths of `image` | 832 million | 1.38 | 1.22 |
| all paths of `vector` | 548 million | 1.22 | 1.12 |

More than half of what libwebp ran more were NEON's operations that the assembly took two to six instructions for, and its
shuffles. They are one each now, where .NET has the instruction ([design.md](design/compiler-codegen.md#vectors)). For x64 the code is the
same but for the points of an image, which are taken apart in fewer steps: `vector.blend` takes 0.79 of the time under the
JIT and `webp.lossy.decode` 0.89, and the compressors and SQLite run the same instructions as before.

In time, on an Apple M4 (macOS 27.2, .NET 11.0.0, clang 22.1.8), the geometric means of the medians of five runs, each divided
by one of `native`; the JIT with vectors of 256 bits and Native AOT with 128. The paths of zlib and SQLite are within 2.5% of
what they were:

| | JIT before | JIT | AOT before | AOT |
|---|---:|---:|---:|---:|
| `image` | 1.38 | 1.19 | 1.41 | 1.19 |
| `vector` | 1.38 | 1.16 | 1.31 | 1.03 |
| `webp` | 1.35 | 1.23 | 1.32 | 1.19 |

**Computations in 16 bits.** `image.edges` was 1.60 there after that: it subtracts bytes in 32 bits, and so does the machine's
own program, whose compiler has shorter ways to widen them. Neither needs 32 bits, nor does `image.blur`
([design.md](design/compiler-codegen.md#vectors)). In 16 bits the two functions run 0.50 and 0.80 of the instructions on Arm64, 0.63 and
0.93 of what machine code runs. On x64, with the machine of the tables above, they take 0.50 and 0.49 of the time under the JIT and
run 0.58 and 0.76 of the instructions as Native AOT. No other path of `image`, `vector` or `webp` runs anything else than before.
On the M4 `image.edges` takes 0.69 of the time of machine code (1.53 before; as Native AOT 0.75 for 1.60), which makes the mean of
`image` 1.08 and 1.09. `image.blur` takes as long as before, 1.25 and 1.13, and so does everything else.

**Loops for Apple's processors.** Clang has a loop of vectors take two of them at each turn for an AArch64 that it knows nothing
of, and four for an Apple M1, which is what `native` is compiled for on a Mac. A sum or a greatest element of each turn waits
for that of the turn before, so that a processor which could add four vectors at once adds two. `-mtune=apple-m1` changes that
and not what processors the code runs on: `vector.max` goes from 1.64 to 0.98 on the M4, and `webp.scale` from 1.36 to 1.31 (as
Native AOT 1.18 to 1.14). `vector.count` goes from 0.54 to 0.57 under the JIT and the mean of SQLite's paths from 1.13 to 1.15,
which is little more than what two runs differ by; the other paths of `image`, `vector`, `webp` and zlib stay. `vector.sum`
needs the next change as well.

**Loops that add everything up** take `udot` now too, though clang was not told that there is one
([design.md](design/compiler-codegen.md#vectors)). `vector.sum` runs 10.3 million instructions in its loop on Arm64 for 36.8 million before and 23.5
million of the machine's program, which is compiled for any AArch64. On x64 it takes 0.73 of the time under the JIT, and as Native
AOT 0.58 of the time for 0.38 of the instructions. On the M4 it goes from 2.05 to 1.86, and to 1.01 with `-mtune=apple-m1`:
a turn is hardly more than two `udot`, each of which waits for that of the turn before, and four at a turn take no longer. Machine
code takes twice as long itself without either of the two. No other path of the programs is such a loop. Others in C, over 16 Ki
elements on the x64 machine, by how long they take of what they took, the least of three runs with vectors of 256 and of 128
bits:

| | 256 | 128 |
|---|---:|---:|
| Bytes, in 32 bits | 0.49 | 0.30 |
| Bytes, in 64 bits | 0.23 | 0.14 |
| Bytes with a sign | 0.45 | 0.29 |
| Shorts with a sign | 0.84 | 0.58 |
| Absolute differences of bytes | 0.20 | 0.15 |
| Squares of differences of bytes | 0.46 | 0.34 |
| Products of shorts | 0.65 | 0.58 |
| Products of bytes | 0.66 | 0.52 |
| Products of bytes with a sign | 0.56 | 0.47 |

**Calls through pointers.** `VP8Decimate` calls libwebp's transformations through pointers, and each such call found the method
in the program's table, and asked whether there is one and whether its type is the right one: about ten instructions, and a
jump through a pointer. libwebp sets most of its pointers to one function, whichever processor of AArch64 runs it, and those
calls are of that function now ([design.md](design/compiler-memory-and-calls.md#calls)). As Native AOT on x64, by the instructions of
one pass:

| | Instructions | Reads | Mispredicted jumps |
|---|---:|---:|---:|
| `webp.lossy.encode` | 0.92 | 0.88 | 0.87 |
| `webp.lossy.decode` | 0.94 | 0.89 | 0.90 |
| `webp.lossless.encode` | 0.98 | 0.96 | 0.99 |
| `webp.lossless.decode` | 0.98 | 0.96 | 0.99 |

In time that is 0.98 of what the program took there, which is hardly more than two runs differ by. On an Apple M4, as multiples
of native code's time, `webp.lossy.encode` goes from 1.33 to 1.30 under the JIT and from 1.32 to 1.30 as Native AOT, where
`webp.lossless.encode` goes from 1.19 to 1.16 and `webp.lossy.decode` from 1.22 to 1.20. Under the JIT `webp.lossless.encode` went
from 1.18 to 1.20, about as much as its runs differ by; the others take as long as before. None of the other
programs has such a pointer: SQLite's are in structures that are copied as a whole.

**Vectors of 64 bits.** clang 22 has what `arm_neon.h` calls `int64x1_t` as a number between two vectors, where clang 18 had
vectors all the way, so that libwebp's transposed matrices went through general registers and back. They stay vectors now, and
two of them that are stored side by side are one store. On the Apple M4, with IR of clang 22 (`main` before it is `0891120`; the
median of nine runs by turns), of native code's time:

| Path | JIT before | JIT | Native AOT before | Native AOT |
|---|---:|---:|---:|---:|
| `webp.lossy.encode` | 1.32 | 1.21 | 1.30 | 1.20 |
| `webp.lossy.decode` | 1.21 | 1.20 | 1.19 | 1.18 |
| `webp.lossless.encode` | 1.18 | 1.18 | 1.14 | 1.14 |
| `webp.lossless.decode` | 1.13 | 1.14 | 1.12 | 1.13 |
| `webp.scale` | 1.18 | 1.18 | 1.18 | 1.18 |

Nearly all of it is `FTransform_NEON`, which took 5.89 ms of a pass as Native AOT and takes 3.32, where native code takes 2.17.
No other program of the benchmark has such code.

**Choices.** A choice between two values left the chosen one on the stack of CIL behind a jump, where the JIT stores and loads
it for each way, and conditions that are asked together (`a || b`) were a jump each. A choice assigns the value's own local
now, and the conditions are one number ([design.md](design/compiler-codegen.md#values)). On Arm64 LZ4 runs 0.952 of the
instructions, `image.mean` 0.865, and SQLite, zlib, Zstandard and libwebp 0.995 to 0.998. On the Apple M4 (medians of nine
runs by turns, `new` divided by `before`, and by `native`'s):

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `image.mean` | 0.809 | 1.26 to 1.02 | 0.813 | 1.26 to 1.02 |
| `image.edges` | 0.916 | 0.75 to 0.69 | 0.925 | 0.75 to 0.70 |
| `webp.lossy.encode` | 0.978 | 1.21 to 1.18 | 0.967 | 1.18 to 1.14 |
| `webp.lossless.encode` | 0.997 | 1.15 to 1.15 | 0.986 | 1.14 to 1.12 |
| `lz4.compress.9` | 0.987 | 1.24 to 1.23 | 0.989 | 1.24 to 1.23 |
| `sqlite.change` | 1.007 | 1.21 to 1.22 | 1.014 | 1.07 to 1.09 |
| `bzip2.decompress` | 1.014 | 1.17 to 1.18 | 1.020 | 1.17 to 1.19 |
| all 36 paths of the libraries and `image` | 0.992 | 1.180 to 1.170 | 0.992 | 1.159 to 1.150 |

`image.mean` and `image.edges` widen the upper halves of vectors where they are; in `webp.lossy.encode` it is the question
whether any of 16 coefficients is large, which data decides. The two before the last row lose most. `BZ2_decompress` runs 0.7%
fewer instructions than before, but one value of its inner loops that had a register is on the stack now: which one
that is the JIT decides anew for each change of the code.

**Products of a counter.** `image.turn` reads the points of a row and writes those of a column, and computed both places from
its counter at each turn, one by a product. That is a variable now which goes up by the length of a line
([design.md](design/compiler-codegen.md#values)). It runs 0.65 of the instructions on Arm64, 11 a turn for 9 of machine code; SQLite runs
0.14% more, and the others as many as before. On the M4, measured as above, it takes 0.95 of the time (1.31 to 1.25 of native
code's, JIT and Native AOT alike), and `image.resize`, 0.90 (1.27 to 1.14): as many instructions, but one of the 18 products
of its turn is an addition. The mean of all 36 paths is 0.995 under the JIT and 0.998 as Native AOT. `webp.scale` takes 1.085
as Native AOT and 1.001 under the JIT, by the same instructions as before: its loops lie 32 bytes further on.

**Values that one branch uses.** The optimizer computes ahead what is cheap, also what only one way behind a jump uses. That
is computed on the way that uses it now ([design.md](design/compiler-codegen.md#values)). On Arm64 LZ4 runs 0.972 of the instructions and
Zstandard 0.983. On the M4, measured as above:

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `zstd.compress.3` | 0.947 | 1.32 to 1.25 | 0.943 | 1.32 to 1.25 |
| `zstd.compress.19` | 0.982 | 1.05 to 1.03 | 0.987 | 1.04 to 1.03 |
| `lz4.compress.9` | 0.958 | 1.23 to 1.18 | 0.972 | 1.22 to 1.19 |
| `lz4.compress` | 1.007 | 1.20 to 1.21 | 1.008 | 1.20 to 1.21 |
| SQLite, the mean of 7 paths | 1.001 | 1.153 to 1.154 | 0.989 | 1.071 to 1.059 |
| all 36 paths | 0.996 | 1.166 to 1.161 | 0.993 | 1.149 to 1.140 |

`webp.scale` as Native AOT is where it was before the products of a counter, 1.18 times native code's time: its loops lie
elsewhere again.

**`memcmp`.** musl's compares byte by byte, and is the runtime's comparison now
([design.md](design/linux-syscalls.md#musl-for-linux-on-aarch64-engmusl)). On the M4 a call for two runs that are the same takes (ns, the
median of three runs, with a `memcmp` that `native` calls in the system's library):

| bytes | musl's C | now | `native` |
|---|---:|---:|---:|
| 4 | 1.36 | 1.68 | 1.57 |
| 8 | 2.26 | 1.64 | 1.57 |
| 16 | 4.65 | 1.88 | 1.12 |
| 32 | 8.35 | 2.28 | 1.12 |
| 64 | 15.6 | 4.3 | 2.0 |
| 256 | 68.3 | 7.6 | 4.8 |
| 4,096 | 984 | 76 | 74 |

No program of the benchmark compares runs like the longer of these often. SQLite's sorts compare names that differ in their
first three bytes, where a loop over bytes is the least: `sqlite.index` and `sqlite.group` take 1.017 and 1.009 of the time,
`sqlite.lookup` 0.991, and the other four 0.994 to 1.002.

**Variables near the start of the data.** An address in the program's data was two instructions more than the JIT needs for
one that is within 4 KiB of its start. The variables that loops use are there now
([design.md](design/ir-and-linker.md#the-linker-rilicalinker)). On Arm64 `zstd.compress.19` runs 0.956 of the instructions,
`zstd.compress.3` 0.981, libwebp 0.990, zlib 0.993, and bzip2 and SQLite 0.994. On the M4, measured as above:

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `zstd.decompress` | 0.914 | 1.23 to 1.12 | 0.928 | 1.24 to 1.15 |
| `zlib.crc32` | 0.919 | 6.03 to 5.54 | 0.919 | 6.03 to 5.54 |
| `webp.lossy.encode` | 0.989 | 1.18 to 1.17 | 0.995 | 1.15 to 1.14 |
| `zstd.compress.19` | 0.993 | 1.04 to 1.03 | 0.994 | 1.03 to 1.02 |
| `sqlite.group` | 1.001 | 1.11 to 1.11 | 1.013 | 1.03 to 1.04 |
| all 36 paths | 0.994 | 1.163 to 1.156 | 0.995 | 1.141 to 1.135 |

Fewer of these instructions are less time than of others: a processor makes such a number beside the rest.

**Choices in loops.** The JIT makes a jump of each choice between two values that is in a loop, which data decides in the
compressors, so that a processor predicts many of them wrongly. Some are computed without a jump now
([design.md](design/compiler-codegen.md#where-values-are-held), A choice in a loop). On the M4, measured as above:

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `image.edges` | 0.928 | 0.69 to 0.64 | 0.938 | 0.68 to 0.64 |
| `zstd.compress.1` | 0.957 | 1.19 to 1.13 | 0.953 | 1.19 to 1.13 |
| `zstd.compress.9` | 0.959 | 1.31 to 1.26 | 0.954 | 1.32 to 1.25 |
| `lz4.compress` | 0.961 | 1.22 to 1.17 | 0.968 | 1.21 to 1.17 |
| `zstd.compress.3` | 0.969 | 1.25 to 1.21 | 0.977 | 1.24 to 1.21 |
| `lz4.compress.9` | 0.970 | 1.19 to 1.15 | 0.981 | 1.18 to 1.16 |
| `webp.lossy.encode` | 0.984 | 1.17 to 1.15 | 0.995 | 1.14 to 1.13 |
| `sqlite.scan` | 1.002 | 1.23 to 1.23 | 1.013 | 1.06 to 1.07 |
| all 36 paths | 0.994 | 1.155 to 1.148 | 0.994 | 1.134 to 1.127 |

`sqlite.scan` and `sqlite.lookup` (1.012) take longer as Native AOT and not with the JIT. Why has not been looked for.

**Points of three and four elements.** Pixels that are read or written as a whole are one instruction of Arm64's now, `ld3`,
`ld4`, `st3` or `st4`, and so is a vector that is widened and shifted ([design.md](design/compiler-codegen.md#vectors)). On the M4,
measured as above:

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `image.ycc` | 0.922 | 0.96 to 0.88 | 0.924 | 0.96 to 0.88 |
| `webp.lossy.decode` | 0.937 | 1.19 to 1.12 | 0.942 | 1.18 to 1.11 |
| `image.blur` | 1.001 | 1.13 to 1.13 | 0.977 | 1.15 to 1.13 |
| `webp.lossless.encode` | 0.999 | 1.14 to 1.14 | 1.017 | 1.12 to 1.14 |
| `zstd.decompress` | 1.022 | 1.13 to 1.16 | 1.000 | 1.13 to 1.13 |
| all 36 paths | 0.997 | 1.148 to 1.144 | 0.995 | 1.127 to 1.122 |

The last two paths before the mean are slower only in one of the two ways to compile them. Why has not been looked for.

What is left there: the address of an array on the stack is computed at each access.

### The compressors and SQLite

Their code is of numbers one by one, and nothing above changed it. It was looked at in the same way afterwards. Times on
this machine differ by more from one run to the next than there was to gain, so the table has what Valgrind's `cachegrind`
counts: the instructions of all paths of each program as Native AOT, and how often they read and write memory, each divided
by those of `native`. Before is Rilica `d486d6b`:

| Program | Instructions before | Instructions | Reads before | Reads | Writes before | Writes |
|---|---:|---:|---:|---:|---:|---:|
| zlib | 1.44 | 1.33 | 1.28 | 1.29 | 1.10 | 1.10 |
| Zstandard | 1.40 | 1.37 | 1.47 | 1.44 | 2.06 | 1.99 |
| LZ4 | 1.32 | 1.25 | 1.62 | 1.37 | 3.01 | 2.45 |
| bzip2 | 1.34 | 1.21 | 1.11 | 1.09 | 1.47 | 1.45 |
| SQLite (mean of its paths) | 1.53 | 1.48 | 1.40 | 1.38 | 1.87 | 1.77 |

In time, by seven to nine runs of both beside each other, Native AOT takes 0.97 of what it took on the mean of the 23 paths
(`lz4.compress.9` 0.91, `bzip2.compress` and `zlib.deflate.1` 0.94), and the JIT as long as before. What the instructions
had been:

- **Values far from their uses** took a register from where they are computed to there, and the JIT puts others on the
  stack for them: a comparison, the lower half of a number, an address a few bytes from another. They are computed at each
  use now ([design.md](design/compiler-codegen.md#where-values-are-held)).
- **Bytes that a loop carries** were extended to 32 bits at every turn, though nothing else could be in them: zlib's search
  for a match spent one of its 20 instructions on that.
- **zlib's `slide_hash`** subtracted its shorts in 32 bits, and turned each vector round and back: 48 instructions for 16
  shorts, where `native` has 12, and so has Rilica now.
- **musl's `memcpy`** is C for a processor that it has no assembly for. `sqlite.insert` guesses 8% fewer jumps wrongly
  with the one of .NET.
- **The sign of a byte**, which SQLite asks for with each byte of a number in a row, took two instructions.

On Arm64 zlib's search for a match had one thing more. It goes from place to place by a table (`cur = prev[cur & mask]`), and
each load waits for the one before. Arm64's instruction for a load extends an index and scales it, but the JIT left that to an
instruction before the load, which every turn waits for as well. The load does it now
([design.md](design/compiler-codegen.md#where-values-are-held)). On an Apple M4 (.NET 11.0.0, medians of seven runs, divided by `native`'s):

| | JIT before | JIT | AOT before | AOT |
|---|---:|---:|---:|---:|
| `zlib.deflate.9` | 1.23 | 0.99 | 1.23 | 1.01 |
| `zlib.deflate.6` | 1.09 | 0.96 | 1.09 | 0.96 |
| `zlib.deflate.1` | 1.11 | 1.10 | 1.07 | 1.06 |
| `zlib.inflate` | 1.02 | 1.02 | 1.06 | 1.06 |

They run 0.945 and 0.966 of the instructions that they ran on Arm64, so what the time was lost to is the wait and not the
number of instructions. LZ4 and bzip2 have a few such loads too and take as long as before. On x64 `zlib.deflate.9` runs 0.956
of the instructions as Native AOT, by a copy fewer, in the same time.

And values shared locals, as they share registers in machine code. To the JIT such a local is one variable, which it writes
back to the stack each time that it takes its register away; what is written at one place it stores once. So with addresses
of the host each value has a local of its own, as long as the JIT has room for them
([design.md](design/compiler-codegen.md#where-values-are-held)). On Arm64 libwebp, Zstandard and bzip2 run 0.8 to 1.6% fewer instructions for
it, SQLite 0.6%, zlib 0.3% and LZ4 as many. On the M4 (medians of seven runs, `new` divided by `before`, and by `native`'s):

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `webp.lossless.decode` | 0.905 | 1.13 to 1.02 | 0.911 | 1.11 to 1.01 |
| `zstd.decompress` | 0.967 | 1.27 to 1.23 | 0.961 | 1.27 to 1.22 |
| `sqlite.change` | 0.960 | 1.25 to 1.20 | 1.012 | 1.06 to 1.07 |
| `sqlite.lookup` | 0.982 | 1.17 to 1.15 | 0.978 | 1.11 to 1.09 |
| `zlib.deflate.1` | 1.019 | 1.06 to 1.08 | 1.002 | 1.07 to 1.07 |
| `zstd.compress.3` | 1.015 | 1.29 to 1.31 | 1.013 | 1.28 to 1.30 |
| all 36 paths of the libraries and `image` | 0.992 | 1.189 to 1.180 | 0.994 | 1.166 to 1.159 |

The two before the last row are the paths that lose most; the ranges of the runs do not touch for the first two, and for `sqlite.change`
under the JIT.

What is left:

- **Values on the stack.** Where a loop has more values than there are registers, the JIT writes more of them to the stack
  than clang does, and copies more between registers. Two more ways of helping it were tried on LZ4: the inner loop as a
  method of its own, and values that a loop does not use kept in memory while it runs. The best took 0.97 of the time, so
  neither is there.
- **The C library.** About half of what `sqlite.insert` runs more than `native` is musl's `printf`, which formats the rows'
  text, against glibc's.
- **bzip2 under the JIT** takes as long as before to compress, with a ninth fewer instructions: how the JIT arranges the
  code by the counts of its first runs weighs more. Without them (`DOTNET_TieredPGO=0`) it takes 0.89 of the time, before
  and now.

### An interpreter

Lua's `luaV_execute` is one function with the code of all 83 instructions, each of which ends with a jump by a table of
addresses to the next (`goto *`), as the interpreters of many languages are written. Rilica compared the address with that of
each block in turn, so that an instruction in the middle of the table was forty comparisons away. It is one jump by a table
of the JIT's now ([design.md](design/compiler-codegen.md#a-jump-to-the-address-of-a-block)). On Arm64 `lua.calls` and
`lua.loops` run 0.40 of the instructions, `lua.nbody` 0.58, and the others 0.76 to 0.87. Times on a Xeon of 2.3 GHz with .NET 11.0.1 (the
least of five runs, and by `native`'s; `node` runs the module for WASI):

| | `native` | WASI before | WASI | `node` | `musl` before | `musl` | Native AOT before | Native AOT |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `lua.calls` | 9.3 ms | 3.26 | 1.25 | 1.30 | 3.21 | 1.13 | 5.96 | 1.17 |
| `lua.loops` | 2.4 ms | 4.32 | 1.51 | 1.46 | 4.32 | 1.26 | 8.18 | 1.41 |
| `lua.sort` | 4.7 ms | 1.15 | 1.01 | 1.32 | 0.86 | 0.70 | 1.44 | 1.07 |
| `lua.strings` | 2.0 ms | 1.26 | 1.08 | 1.66 | 1.09 | 0.93 | 1.75 | 1.29 |
| `lua.nbody` | 3.4 ms | 2.64 | 1.64 | 1.57 | 2.44 | 1.24 | 3.92 | 1.15 |
| `lua.objects` | 4.2 ms | 1.39 | 1.04 | 1.31 | 1.62 | 1.23 | 2.25 | 1.23 |
| Geometric mean | | 2.05 | 1.23 | 1.43 | 1.93 | 1.06 | 3.20 | 1.22 |

`musl` and Native AOT are with addresses of the host.

On an Apple M4 (nine runs, medians), new divided by before, and of `native`'s time:

| | JIT | of `native` | Native AOT | of `native` |
|---|---:|---:|---:|---:|
| `lua.calls` | 0.169 | 1.69 | 0.157 | 1.57 |
| `lua.loops` | 0.142 | 1.09 | 0.135 | 1.03 |
| `lua.sort` | 0.689 | 1.06 | 0.683 | 1.03 |
| `lua.strings` | 0.709 | 1.22 | 0.691 | 1.18 |
| `lua.nbody` | 0.289 | 1.73 | 0.268 | 1.59 |
| `lua.objects` | 0.550 | 1.32 | 0.506 | 1.18 |
| Geometric mean | 0.351 | 1.33 | 0.333 | 1.24 |

What else lay between two instructions of the interpreter was taken out after that
([design.md](design/compiler-codegen.md#from-one-instruction-of-an-interpreter-to-the-next)). Instructions on Arm64 of `native`'s, in the program's own functions:

| | Jump by a table | Now |
|---|---:|---:|
| `lua.calls` | 1.58 | 1.28 |
| `lua.loops` | 1.90 | 1.41 |
| `lua.sort` | 1.17 | 1.13 |
| `lua.strings` | 1.14 | 1.10 |
| `lua.nbody` | 1.63 | 1.31 |
| `lua.objects` | 1.12 | 1.05 |

On the M4 (nine runs, medians), new divided by the jump by a table alone, and of `native`'s time:

| | JIT | of `native` | Native AOT | of `native` |
|---|---:|---:|---:|---:|
| `lua.calls` | 0.827 | 1.41 | 0.846 | 1.34 |
| `lua.loops` | 0.873 | 1.04 | 1.015 | 1.04 |
| `lua.sort` | 0.978 | 1.05 | 0.997 | 1.03 |
| `lua.strings` | 0.978 | 1.19 | 0.982 | 1.15 |
| `lua.nbody` | 0.672 | 1.20 | 0.736 | 1.16 |
| `lua.objects` | 0.973 | 1.29 | 0.971 | 1.14 |
| Geometric mean | 0.876 | 1.19 | 0.919 | 1.14 |

LZ4, Zstandard and libwebp take as long as before (0.994 to 1.000 in the mean of each).

QuickJS's `JS_CallInternal` is such a function too, and past every limit of the JIT by itself, so that it was never optimized:
functions with a frame of variable size weren't compiled as several methods
([design.md](design/compiler-codegen.md#a-function-as-several-methods)). Times on the Xeon by `native`'s (the least of three runs), before the three
changes of this section and after them:

| | `native` | WASI before | WASI | `node` | `musl`, isolated before | `musl`, isolated | `musl` before | `musl` | Native AOT before | Native AOT |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `quickjs.calls` | 3.1 ms | 34.4 | 1.53 | 1.42 | 37.0 | 2.34 | 13.9 | 1.41 | 25.0 | 1.55 |
| `quickjs.loops` | 5.2 ms | 14.7 | 1.52 | 1.57 | 16.0 | 2.75 | 14.3 | 1.53 | 26.3 | 1.77 |
| `quickjs.sort` | 3.0 ms | 16.4 | 1.38 | 1.35 | 18.8 | 2.04 | 6.5 | 1.28 | 11.5 | 1.32 |
| `quickjs.strings` | 7.2 ms | 1.32 | 1.03 | 1.38 | 2.88 | 2.51 | 2.00 | 1.79 | 2.21 | 1.71 |
| `quickjs.arrays` | 2.5 ms | 9.55 | 1.44 | 1.39 | 10.6 | 2.76 | 9.28 | 1.45 | 17.0 | 1.42 |
| `quickjs.objects` | 1.9 ms | 10.2 | 1.23 | 1.36 | 11.9 | 2.47 | 5.74 | 1.67 | 9.72 | 1.79 |
| Geometric mean | | 10.1 | 1.34 | 1.41 | 12.6 | 2.46 | 7.19 | 1.51 | 11.8 | 1.58 |

`musl` and Native AOT are with addresses of the host again, but for the columns that say isolated. A value of QuickJS's is 8 bytes on a
machine of 32 bits, as WASI's is, and 16 on one of 64, so WASI's programs copy less.

What the interpreter carries from one instruction to the next then was in memory still, since it is needed after calls
([design.md](design/compiler-codegen.md#the-registers-of-an-interpreters-loop)). With that changed, new divided by old, with addresses of the host (instructions
on Arm64 of `native`'s and with the JIT; time on the M4 of nine runs, on the Xeon of six pairs, medians):

| | Instructions before | Instructions | M4, JIT | M4, Native AOT | Xeon, JIT | Xeon, Native AOT |
|---|---:|---:|---:|---:|---:|---:|
| `quickjs.calls` | 2.15 | 1.51 | 0.775 | 0.569 | 0.908 | 0.662 |
| `quickjs.loops` | 2.04 | 1.52 | 0.611 | 0.402 | 0.867 | 0.986 |
| `quickjs.sort` | 1.67 | 1.51 | 0.961 | 0.993 | 0.935 | 1.038 |
| `quickjs.strings` | 0.81 | 0.80 | 0.991 | 0.987 | 1.004 | 0.998 |
| `quickjs.arrays` | 1.88 | 1.50 | 0.679 | 0.498 | 0.883 | 0.930 |
| `quickjs.objects` | 1.38 | 1.17 | 0.938 | 0.735 | 0.935 | 1.024 |
| Geometric mean | | | 0.812 | 0.659 | 0.921 | 0.929 |

To leave in registers what the loop only carries along was tried too: 0.795 and 0.648 on the M4, and 1.015 on the Xeon with the JIT, whose
processor has fewer registers.

### Sound

Opus was the first program here with many sums that stop at the ends of their type and with sums of floating point in order, and
each of those was a call of the runtime's. They are computed in place now, as are divisions of vectors
([design.md](design/compiler-codegen.md#values), and [there](design/compiler-codegen.md#vectors) for vectors). Instructions on Arm64 of `native`'s, in the program's own functions, with addresses of the host and the JIT:

| | Before | Now |
|---|---:|---:|
| `opus.music.encode` | 1.60 | 1.35 |
| `opus.music.decode` | 1.54 | 1.43 |
| `opus.speech.encode` | 1.80 | 1.37 |
| `opus.speech.decode` | 1.75 | 1.36 |

Times on the Xeon with .NET 11.0.1 (the least of three runs, and by `native`'s), where `musl` takes 0.88, 1.00, 0.85 and 0.94 of what it did:

| | `native` | WASI | `node` | `musl` | Native AOT, x86-64-v3 |
|---|---:|---:|---:|---:|---:|
| `opus.music.encode` | 12.1 ms | 1.32 | 1.25 | 1.03 | 1.06 |
| `opus.music.decode` | 3.4 ms | 1.29 | 1.27 | 1.06 | 1.23 |
| `opus.speech.encode` | 32.5 ms | 1.63 | 1.42 | 1.14 | 1.17 |
| `opus.speech.decode` | 2.3 ms | 1.69 | 1.77 | 1.13 | 1.37 |

On the M4 (.NET 11.0.0, nine runs), new divided by old (medians), and the least by `native`'s before and after; the JIT's against `native`
is with .NET's own settings:

| | `native` | JIT | of `native` | Native AOT | of `native` |
|---|---:|---:|---:|---:|---:|
| `opus.music.encode` | 7.43 ms | 0.887 | 1.53 to 1.44 | 0.872 | 1.33 to 1.18 |
| `opus.music.decode` | 1.85 ms | 1.004 | 1.94 to 1.94 | 0.990 | 1.16 to 1.18 |
| `opus.speech.encode` | 20.85 ms | 0.808 | 1.49 to 1.27 | 0.806 | 1.52 to 1.24 |
| `opus.speech.decode` | 1.29 ms | 0.910 | 1.26 to 1.18 | 0.888 | 1.24 to 1.16 |
| Geometric mean | | 0.900 | 1.54 to 1.43 | 0.887 | 1.31 to 1.19 |

`musl` and Native AOT are with addresses of the host. Native AOT compiles for an x64 processor of any age unless it is told
(`-p:IlcInstructionSet=x86-64-v3`), and one without FMA has no instruction for `vfmaq_f32` and `vfmaq_f64` of `arm_neon.h`, which round once.
Each of them was a call of the C library's `fmaf` or `fma` for every element: `opus.music.encode` took 4.6 times native's time. The runtime
and the compiler do without most of the calls since ([Vectors](design/compiler-codegen.md#vectors)), and shift elements of 16 bits by products. Native AOT on a cloud
machine (a Xeon, .NET 11.0.1, the least of three runs), the paths that this changes:

| | before | after | x86-64-v3 | JIT |
|---|---:|---:|---:|---:|
| `flac.encode.5` | 36.1 ms | 0.20 | 0.15 | 0.15 |
| `flac.encode.8` | 140.9 ms | 0.19 | 0.13 | 0.13 |
| `opus.music.encode` | 58.4 ms | 0.43 | 0.23 | 0.25 |
| `opus.music.decode` | 5.0 ms | 0.90 | 0.86 | 0.89 |
| `opus.speech.encode` | 52.4 ms | 0.89 | 0.81 | 0.78 |
| `jpeg.encode` | 4.9 ms | 0.77 | 0.72 | 0.59 |
| `jpeg.pencode` | 10.4 ms | 0.91 | 0.88 | 0.81 |
| `jpeg.aencode` | 8.6 ms | 0.88 | 0.95 | 0.82 |

Over 49 paths of eight programs it is 0.91, and 0.88 with `x86-64-v3`. What the JIT gains beyond that is AVX-512, which this
machine has: with `DOTNET_EnableAVX512=0` it takes as long as Native AOT does.

The bytes it makes of music differ between AArch64 and the others: its functions of `arm_neon.h` add the products of
two rows of numbers up in another order than the ones in C do. What it makes of speech is the same everywhere. It is compiled with
`-ffp-contract=off`, without which clang makes one operation of a product and a sum where the processor has it.

### Where a large function is divided

Three interpreters are past the JIT's limits and compiled as several methods: SQLite's `sqlite3VdbeExec`, PCRE2's `match` and QuickJS's
`JS_CallInternal`. Which of their blocks are a method was decided by size alone until then, and SQLite's loop called one 34.2 million times for
75.1 million instructions of its bytecode. It is decided by how often a block is estimated to run now, and the methods hand less to each other
([design.md](design/compiler-codegen.md#a-function-as-several-methods)): 17.8 million calls. New divided by old, with the JIT and addresses of the host
(instructions on Arm64; time on the M4 of nine runs, on the Xeon of six pairs, medians):

| | Instructions | M4 | Xeon |
|---|---:|---:|---:|
| `sqlite.insert` | | 0.959 | 0.976 |
| `sqlite.index` | | 0.973 | 1.001 |
| `sqlite.lookup` | | 0.970 | 0.960 |
| `sqlite.scan` | | 0.869 | 0.899 |
| `sqlite.group` | | 0.970 | 0.993 |
| `sqlite.join` | | 0.984 | 0.988 |
| `sqlite.change` | | 0.901 | 0.949 |
| SQLite, all of them | 0.942 | 0.946 | 0.966 |
| `pcre2.words` | 1.063 | 1.057 | 1.011 |
| `pcre2.calls` | 0.893 | 0.803 | 0.937 |
| `pcre2.lines` | 0.933 | 0.844 | 0.941 |
| `pcre2.numbers` | 0.900 | 0.771 | 0.872 |
| `quickjs.calls` | 0.969 | 0.884 | 0.862 |
| `quickjs`, the other five | 1.011 | 0.990 | 0.998 |

In `pcre2.words` the place where a try of the pattern returns to is a part, which is called at each of them. An estimate from the function alone
cannot tell that. PCRE2 is not one of the script's programs: it is 10.44, `pcre2_match` with four patterns over the first MB of the input.

### Threads and locks

Threads that a C program starts ([Threads](design/linux-syscalls.md#threads)), on a 4-core Xeon at 2.1 GHz, against native C with glibc:

| | Rilica | Native |
|---|---:|---:|
| Starting and joining a thread | 200 µs | 45 µs |
| Locking and unlocking an uncontended mutex | 19 to 24 ns | 16 ns |
| Locking and unlocking a mutex that 4 threads contend for | 235 ns | 58 ns |
| Waking a thread through a condition variable and being woken by it | 15 µs | 11 µs |
| Reading a clock, on one thread | 52 ns | 27 ns |
| Reading a clock, on each of four threads | 62 ns | 30 ns |

### Compiled ahead with a measured profile

Native AOT takes counts of an earlier run (`<MibcFile Include="..." />` in the project that publishes the program), by which
it arranges the code, chooses what to inline, and knows the blocks that matter to its register allocation. Without them it
guesses all of that. No tool makes such a file out of a program that was compiled ahead, but the assembly is the same under
the JIT, and that can count:

1. The assembly that is to be compiled ahead (`--whole-functions`) is run by the JIT, with counters in every method from its
   first call: `DOTNET_TieredPGO_InstrumentOnlyHotCode=0`, and no code that replaces the counting one, neither in a loop
   (`DOTNET_TC_OnStackReplacement=0`) nor after so many calls (`DOTNET_TC_CallCountThreshold=1000000`).
2. `dotnet-trace collect --providers Microsoft-Windows-DotNETRuntime:0x1E000080018:5` writes the counts to a trace.
3. `dotnet-pgo create-mibc --trace ... --output program.mibc -r ...` makes the profile of it. The tool is part of the
   runtime's build and only on its feed (`dotnet11-transport` for .NET 11), not on nuget.org.

With the profile of the paths that are measured, so at the best, zlib runs 2 to 13% fewer instructions, Zstandard 1 to 8%,
SQLite 4 to 7%, LZ4 4%, `bzip2.compress` 3% more, and the paths of `image` as many as without. On x64 SQLite takes about 0.9
of the time and zlib 0.97, and Zstandard is between 0.93 and 1.02. It is not a part of the script.

## What is not measured

- **A program precompiled as one image with the runtime's libraries** (composite), and ReadyToRun with a profile.
- **A kernel with the phis' locals.** Every function with a phi is compiled otherwise than it was, a kernel's as
  well, and a kernel's speed is not measured again yet ([kernel.md](kernel.md), Speed, is of the compiler before).
- **Instructions counted.** The times do not tell a few percent. `eng/bench/count.c` counts a kernel's paths by
  the processor's counters, and is not used for these programs yet. Valgrind does not count them for an assembly:
  under it the JIT gives up optimizing some methods and compiles them without (its listing has the method twice,
  the second time as `MinOpts`; `handle_compress` and `BZ2_compressBlock` were such), so an assembly ran twice the
  instructions of the module on Wasmtime there, which it does not on a processor.
- **Other kinds of program**: C++, floating point, and an error in Lua (`longjmp`, an exception of .NET). Every path here is in memory: what a file costs through the host of WASI is not measured.
