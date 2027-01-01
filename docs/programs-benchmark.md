<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# The benchmark of programs

[eng/bench/programs.sh](../eng/bench/programs.sh) measures how fast C programs run as assemblies compiled by Rilica. It
uses libraries that many programs contain. Each library is compiled with a driver that times several of its code paths,
in several ways, and the ways run in turns. This page describes what the benchmark runs, how to read its tables, and
what it measured. [The host of WASI](design/runtime-and-wasi.md#the-host-of-wasi-rilicawasi) describes how such a
program is compiled; for kernel benchmarks see [Speed](kernel.md#speed) in kernel.md.

[Native AOT and clang](native-aot-comparison.md) compares the final x86-64 instructions side by side, with timings after
the packed subtraction change and experiments with word width.

## The programs

| Library | Release | Paths |
|---|---|---|
| zlib | 1.3.1 | `deflate` at levels 1, 6, and 9, `inflate`, `crc32`, `adler32` |
| Zstandard | 1.5.7 | compression at levels 1, 3, 9, and 19 (four of its strategies), decompression |
| LZ4 | 1.10.0 | default compression, compression at level 9 (the high-compression half), and decompression, in the frame format |
| bzip2 | 1.0.8 | compression in blocks of 900 kB, decompression |
| SQLite | 3.53.0 | an in-memory database: inserting rows, building an index, looking up rows by key and by index, reading a table with a condition, grouping and ordering, a join, changing and deleting rows |
| libwebp | 1.6.0 | lossy compression and decompression of a 1,024 × 768 image, lossless compression and decompression of a quarter of it, and scaling it down |
| Lua | 5.4.8 | its interpreter running Lua programs: calls, integer loops, a sort, strings, floating point in tables, garbage-collected objects |
| QuickJS | 2024-01-13 | its interpreter running JavaScript programs: calls, integer loops, a sort with a callback, strings and regular expressions, typed arrays, class instances |
| Opus | 1.5.2 | two seconds of stereo sound encoded and decoded, as music (a transform and floating point) and as speech (predictions and saturating integers) |
| Loops over arrays (`vector`) | the driver's own | bytes summed, counted, and made upper case; the maximum of numbers; sound samples mixed with saturation; image pixels blended and made gray; a scaled sum and the lengths of `float`; a product of `double` matrices |
| Image operations (`image`) | the driver's own | plain loops over 1,280 × 960 pixels: a blur, edges (Sobel), the mean and the median of nine pixels, resizing, histogram equalization, conversion to YCbCr and back, rotation by 90 degrees |

A driver ([eng/bench/programs](../eng/bench/programs), one file per library and `bench.h` for shared code) is a C
program that uses only the standard library and `clock_gettime`, so the same file compiles for the host and for WASI. It
reads its whole input and then, for each path:

- **warms it up** for a second and at least three passes (a pass runs the path once over the input), so that a runtime
  that compiles while running has produced its final code;
- **times single passes** for another half second and at least five passes. It prints the minimum and the median time,
  the time of the very first pass, and a checksum of the path's result (a hash of the compressed bytes or of a query's
  rows), which every pass must reproduce.

The compressors pass data through the libraries' streams in the chunk size that a tool uses to read a file (64 KiB, or
the library's recommendation) and keep their contexts between passes where the library supports it. A pass therefore
calls a library function many times, and a tiered runtime compiles it fully within the warm-up.

**Input.** The input is the tar file of Zstandard's release followed by wasi-libc's object archive: 11.8 MB of C, text,
and code. The slowest levels use only the first megabytes (four for zlib 9 and bzip2, one for Zstandard 19). SQLite's
driver generates a table of 100,000 rows and uses no file. The image of `webp` and `image` is also generated
(`photo.h`): overlaid noise of several sizes, edges, and sensor noise. So is the sound of `opus`: two gliding voices and
noise.

**Sources.** The libraries are not in the repository. The script downloads each release and checks the archive's
SHA-256. Downloads and clang's output stay in `artifacts/bench/programs`.

The script runs on Linux and on macOS (with the bash that macOS has). On macOS, `--clang` or `CLANG` must name a clang
with a WebAssembly target, which Apple's lacks: `CLANG=/opt/homebrew/opt/llvm@22/bin/clang`.

## The subjects

A subject is a way to compile the drivers and to run them:

| Subject | How it is compiled and run |
|---|---|
| `native` | The C compiled for the host by the same clang at `-O2`: the baseline cost of the C code |
| `rilica` | Compiled for `wasm32-wasip1` to bitcode, linked with wasi-libc, and compiled to an assembly by `rilica compile`. [A host of the benchmark's](../eng/bench/programs/wasi-run) runs it on the latest installed .NET runtime |
| `r2r` | The same assembly and host, published with precompiled code beside their CIL ([eng/bench/programs/r2r](../eng/bench/programs/r2r), ReadyToRun): the runtime starts with that code, counts in it, and its JIT recompiles what runs often |
| `aot` | The program and its [host](../eng/bench/programs/aot), published together with Native AOT for speed. The benchmark passes `--whole-functions` to Rilica by default, because no JIT will compile this program, and `--widest-vector 128` unless the SDK is told of the processor's vectors (`-p:IlcInstructionSet=...`; see [Vector width](design/compiler-codegen.md#vector-width)) |
| `musl` | The same C compiled for AArch64 Linux and linked with musl (build it once beforehand with `eng/musl/build.sh`), run by [another host](../eng/bench/programs/musl-run): a 64-bit linear-memory program. With `--address-model host` its pointers are process addresses, like those of a library that .NET code calls ([Addresses of the host](design/compiler-memory-and-calls.md#addresses-of-the-host)) |
| `musl-aot` | The AArch64 Linux program with `--address-model host` and its [host](../eng/bench/programs/musl-aot), published together with Native AOT like `aot` |
| `wasmtime`, `node` | The same C compiled for `wasm32-wasip1` and linked to a WebAssembly module by wasm-ld with wasi-sdk's `libc.a`, on Wasmtime or on Node.js: the same 32-bit program on a WebAssembly runtime |
| a directory | Like `rilica`, but with another checkout of Rilica, such as a worktree of the commit before a change |

**Options.** To create another subject, append an option of `rilica compile` or an environment variable of the runtime
to `rilica`, `r2r`, `aot`, `musl`, `musl-aot`, or a directory. `r2r`, `aot`, and `musl-aot` also accept a property for
the SDK that publishes them (`-p:NAME=VALUE`). `LABEL=` names the subject:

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

The `rilica` and `r2r` subjects keep the usual JIT limits. Use `"split=aot --whole-functions=false"` to compile the same
way for Native AOT. The historical tables below use that setting for `aot` and `aot-v3`. The old `aot-whole` subject
corresponds to today's `aot`.

After any subject, an option that begins with `-m` goes to the clang that compiles the C for it. With `-msimd128` clang
generates WebAssembly vectors, which `rilica compile` turns into .NET vectors
([Vectors](design/compiler-codegen.md#vectors)). The objects of such a subject are kept separately.

```sh
eng/bench/programs.sh --programs vector native rilica "simd=rilica -msimd128" "wasmtime-simd=wasmtime -msimd128"
```

**Output.** The first subject is the baseline. The script prints two tables. The first has every subject's minimum and
median milliseconds per pass for each path, the ratio of its minimum time to the first subject's, and the geometric
means of those ratios. The second has the same for the first pass of each path and for the driver's startup (a run that
measures nothing). `--values FILE` keeps every run's values.

Keep in mind when reading the tables:

- **`native` and `musl` are 64-bit code, the others 32-bit.** A library may work differently on each: Zstandard reads
  bits and compares matches eight bytes at a time on the host and four in a 32-bit program, and LZ4 hashes five bytes on
  the host instead of four (its compressed bytes differ, which the script reports). The ratio to `native` includes this,
  for WebAssembly runtimes as for Rilica. `musl` avoids it, but uses a third C library and code that clang generated for
  a different architecture than the host's. (There is no C library for `wasm64`, the other way to a 64-bit program.)
- **The WebAssembly module is linked the way Rilica links.** It has a 1 MiB stack, Rilica's default, and uses
  instructions for copies and fills (`-mbulk-memory`), because Rilica also compiles `llvm.memcpy` to block copies.
  Zstandard is compiled without its x86-64 assembly file (`ZSTD_DISABLE_ASM`), so the host runs the same C as the
  others.
- **The results of the 32-bit subjects are compared.** They run the same program, so a path's checksum must be the same
  for `rilica`, `r2r`, `aot`, `wasmtime`, and `node`. If one differs, the script names it and fails.
- **Node.js runs without V8's fast API calls** (`--no-turbo-fast-api-calls`): Node.js 22 crashes in some runs when its
  garbage collector starts inside an `fd_write` made that way. The drivers call WASI only a few times per pass, so this
  does not affect the times.
- **Wasmtime caches compiled code** between runs, so after the first run its startup excludes compilation.

## What was measured

This first measurement ran on a virtual machine with four cores (an Intel Xeon at 2.1 GHz) with clang 18.1.3, .NET
11.0.1, Wasmtime 52.0.0, and Node.js 22.24.0, seven runs of each subject in turns. `before` is Rilica `49180d9`;
`rilica` is the compiler after two changes that this measurement led to (described below the table). The table shows the
time of a pass as a multiple of native time, from the minimum of the runs:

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

By library, the geometric means are:

| Library | `rilica` | `wasmtime` | `node` |
|---|---|---|---|
| zlib | 1.27 | 1.41 | 1.24 |
| Zstandard | 1.48 | 1.51 | 1.49 |
| LZ4 | 1.20 | 1.17 | 1.13 |
| bzip2 | 1.30 | 1.21 | 1.15 |
| SQLite | 1.26 | 1.50 | 1.37 |

- **All five compile and run unmodified.** They required no compiler change, and every path produced the same result as
  on Wasmtime and Node.js in every run.
- **An assembly is as fast as the same program on a WebAssembly runtime**: 1.30 times native time, where Wasmtime takes
  1.40 and Node.js 1.31. A path takes 0.93 times as long as on Wasmtime and 1.00 times as long as on Node.js (geometric
  means). It is the fastest of the three in SQLite (0.84 of Wasmtime's time and 0.92 of Node.js's) and in `crc32` (1.37,
  against 1.91 and 1.60). LZ4 decompression, which mostly copies, takes native time in all three.
- **Paths that are slow in all three are slow because of the program itself**, which is 32-bit and uses a different C
  library than the host. Zstandard at level 9 takes 2.2 times native time and its decompression 1.5 times, whatever runs
  them.
- **Two functions exceeded the JIT's optimization limits.** They were where the assembly was slower than both runtimes
  (`before`). The JIT compiles a method without optimization, at every tier, when the method exceeds one of its limits
  (60,000 bytes of CIL, 20,000 instructions, 2,000 blocks, 2,000 locals, 8,000 uses of locals). No other function of the
  five libraries exceeds a limit (the next largest are 27,790 bytes in SQLite and 25,275 in bzip2), and no function of a
  kernel does ([What was measured](kernel.md#what-was-measured)).
  - `BZ2_decompress`, all of bzip2's decoding in one function, had 105,029 bytes of CIL (33,427 instructions, 2,086
    locals). Seven tenths of its instructions loaded or stored a local, mostly for phi values. With a phi and its values
    in one local ([In locals](design/compiler-codegen.md#in-locals)) it has 21,295 bytes and 88 locals, and
    `bzip2.decompress` improved from 2.74 to 1.16.
  - `sqlite3VdbeExec`, the loop that runs SQLite's bytecode, had 78,418 bytes (43,750 instructions, 3,269 blocks), and
    still 65,014 with shared phi locals. It is now compiled as 40 methods, the loop with the short instructions (28,725
    bytes) and 39 of the long ones, each of which the JIT optimizes
    ([A function as several methods](design/compiler-codegen.md#a-function-as-several-methods)). SQLite's paths take
    0.76 of their previous time (`sqlite.insert` 0.62, `sqlite.scan` 0.71).
- **Shared phi locals help a little everywhere**: the other three libraries take 0.98 to 0.99 of their previous time,
  and their largest functions have a fifth less CIL (`inflate` has 11,442 bytes and 41 locals instead of 16,323 and
  144).
- **Three paths were still slower than on both runtimes with every function optimized**: `zlib.deflate.1` (1.60, against
  1.36 and 1.33), `lz4.compress` (1.42, against 1.31 and 1.29), and `bzip2.compress` (1.46, against 1.21 and 1.14). The
  next section explains them.

### Paths slower than on both runtimes

These three paths were examined with clock samples (`perf record -e cpu-clock`, with `DOTNET_PerfMapEnabled=1` and
`DOTNET_EnableWriteXorExecute=0` so that samples carry method names), mapped to the JIT's listing of each method
(`DOTNET_JitDisasm`, `DOTNET_JitDisasmWithCodeBytes`). The table shows five runs after the resulting changes, on the
same machine at another time (`main` is Rilica `0454db0`, the `rilica` of the table above):

| Path | `main` | after | `wasmtime` | `node` |
|---|---|---|---|---|
| `zlib.deflate.1` | 1.57 | 1.25 | 1.26 | 1.23 |
| `zlib.deflate.6` | 1.31 | 1.20 | 1.25 | 1.21 |
| `zlib.deflate.9` | 1.26 | 1.22 | 1.26 | 1.22 |
| `lz4.compress` | 1.36 | 1.37 | 1.28 | 1.32 |
| `lz4.compress.9` | 1.25 | 1.26 | 1.18 | 1.18 |
| `bzip2.compress` | 1.47 | 1.50 | 1.23 | 1.15 |
| Geometric mean of the 23 | 1.30 | 1.28 | 1.39 | 1.33 |

- **zlib: a data-dependent branch.** When its window moves, `deflate` subtracts the window's size from every entry of
  its position table, stopping at zero (`slide_hash`); LLVM turns this into `llvm.usub.sat`. The JIT compiled its helper
  to a comparison and a branch whose direction depends on the data. The JIT emits conditional moves for such code only
  outside loops, so inside a loop every helper that chooses (a `select`, a minimum) becomes a branch. That is fine for
  most of them, but not for this one. Without the branch ([Values](design/compiler-codegen.md#values)), `deflate` takes
  0.80 of its time at level 1, 0.92 at level 6, and 0.96 at level 9, and is as fast as on the two runtimes.
- **bzip2 compression is slow because of the JIT's profile, not because of its code.** Without the profile
  (`DOTNET_TieredPGO=0`) or without tiers, `main` takes 1.23 to 1.25 times native time, the same as Wasmtime.
  - `BZ2_blockSort` and `BZ2_compressBlock` are called once per 900 kB block (five times per pass with the current input
    cap, as measured [below](#packed-subtraction-and-jit-timing)). Without the profile they were fully compiled after 30
    calls. With it they did not reach that point during the run: `DOTNET_JitDisasmSummary` lists only instrumentation
    and loop replacement. Each call starts in instrumented code and moves to code compiled for its current loop
    (on-stack replacement).
  - Full compilation with the profile (`DOTNET_TieredPGO_InstrumentOnlyHotCode=0` counts from the first call) does not
    help either: the pass still takes 1.5 times native time, because the counts only cover the iterations before each
    loop was replaced.
  - CIL cannot express how a method should be profiled. A method marked for immediate optimization
    (`AggressiveOptimization`) avoids both effects but also loses the profile where it helps: with every loop compiled
    that way (`DOTNET_TC_QuickJitForLoops=0`), the geometric mean is 1.37 instead of 1.30, and SQLite's inserts take
    1.77 instead of 1.41. This was not changed. For later findings, and what makes this path as fast as on Wasmtime, see
    [Precompiled for the runtime](#precompiled-for-the-runtime-readytorun) and
    [The JIT's tiers and one function](#the-jits-tiers-and-one-function).
- **LZ4 compression is unexplained.** Its functions are optimized, and its selects and minimums are no longer calls,
  which did not change the time. The samples show values moving between registers and the frame in its loops. That is
  the JIT's register allocation, and no change to the CIL is known to improve it.
- **Some methods called their helpers.** In bzip2's five hottest methods, 44 selects were calls of `Ops.Select32`, as
  were 22 minimums or maximums and 5 double-word shifts. The JIT had stopped inlining into these methods, as it does
  when a method reaches its local-variable limit
  ([A function as several methods](design/compiler-codegen.md#a-function-as-several-methods)). These operations now
  compile without a helper, which did not measurably change the times of these programs.

### The first pass and startup

The first pass of a path includes compiling the code and running the code as first compiled. At the median of the runs
it takes 2.3 times native time in an assembly (geometric mean over the paths; 1.2 to 11), and 1.4 times on Wasmtime,
which compiles the module before starting it, and on Node.js. A driver that reads the input and measures nothing ends
after 57 ms as an assembly (75 ms for SQLite's), 6 ms compiled for the host, 12 to 15 ms on Wasmtime (with cached code
from the previous run), and 45 ms on Node.js.

### Runtime settings and `--lto`

Before the two changes, five runs compared these variants with the default `rilica`:

| Variant | Time of a pass |
|---|---|
| `--lto` | 1.01 |
| without the JIT's profile (`DOTNET_TieredPGO=0`) | 1.00 |
| without tiers (`DOTNET_TieredCompilation=0`) | 0.99 |

These geometric means are within this machine's noise, where single paths differed by a tenth either way. First passes
take 0.88 of their time without the profile and 0.80 without tiers, where code is optimized when it is first compiled;
startup then takes 100 ms instead of 65 ms.

Three runs with the compiler of `main`, relative to native time: 1.30 by default, 1.36 without the profile, 1.37 with
every method that has a loop optimized at once (`DOTNET_TC_QuickJitForLoops=0`), and 1.34 without tiers. The profile
helps SQLite most (its inserts 1.41 instead of 1.80, its paths 1.2 to 1.4 instead of 1.3 to 1.8) and LZ4 compression at
level 9 (1.22 instead of 1.30), and hurts bzip2 compression (1.50 instead of 1.23). Assemblies therefore run with .NET's
default settings.

### Compiled ahead (Native AOT)

This five-run comparison used the earlier benchmark command `eng/bench/programs.sh --runs 5 native rilica aot
"aot-whole=aot --whole-functions" wasmtime node`. `aot` is the assembly and its host as one executable; `aot-whole` is
the same without splitting any function into several methods. In this table and the next, the first column is the
minimum native time and the others are the minimum time relative to it.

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

- **Code compiled ahead is not faster than the JIT's warmed-up code**: a path takes 1.04 times as long in `aot` as in
  `rilica` at the geometric mean, at the edge of what this machine can resolve. By library: 1.02 for zlib, 1.04 for
  Zstandard, 1.05 for LZ4, 1.08 for SQLite, and 0.91 for bzip2. The JIT compiles for the actual processor and with the
  counts of the first passes; the ahead-of-time compiler has neither.
- **Only `bzip2.compress` is much faster ahead of time** (1.18 instead of 1.48), and then matches Wasmtime and Node.js
  (1.22, 1.17). It is one of the [three slow paths](#paths-slower-than-on-both-runtimes), and its cause, the JIT's
  profile, does not exist ahead of time. The other two are as under the JIT (`zlib.deflate.1` 1.58 against 1.57,
  `lz4.compress` 1.44 against 1.37); these runs predate the branch-free saturating subtraction.
- **Whole functions are as fast or faster where no JIT limit applies**: SQLite's paths take 0.93 of their time with
  `sqlite3VdbeExec` as one method (`sqlite.scan` 0.83, `sqlite.insert` 0.93). The others take 0.98 to 1.00, as expected,
  because none of their functions are split. A split part costs its calls and the locals passed to it. Use
  `--whole-functions` for an assembly that is only compiled ahead: `aot-whole` takes 1.32 overall, like `rilica` (1.31)
  and Node.js (1.32).
- **First passes and startup are much faster ahead of time.** The first pass of a path takes 1.4 times native time
  instead of 2.4 under the JIT (`sqlite.insert` 1.7 instead of 10.9), as on Wasmtime and Node.js. A driver that measures
  nothing ends after 9 to 11 ms (5 ms for SQLite's), against 60 to 80 ms under the JIT, 7 ms compiled for the host (2 ms
  for SQLite's), 12 to 17 ms on Wasmtime, and 45 to 50 ms on Node.js.
- **The executables** are 2.0 to 2.6 MB (3.9 MB for SQLite's), including the runtime and the host. The SDK takes 8 to 20
  seconds to build one.

### Precompiled for the runtime (ReadyToRun)

Five runs of seven subjects with Rilica `8ca97f4`: `eng/bench/programs.sh --runs 5 native rilica r2r aot "aot-v3=aot
-p:IlcInstructionSet=x86-64-v3" wasmtime node`. `r2r` is the assembly and its host published with precompiled code
beside their CIL, on the same runtime as `rilica`. `aot-v3` is `aot` compiled for a processor with AVX2 (the
ahead-of-time compiler otherwise targets x86-64-v2).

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

- **A precompiled assembly is as fast as under the JIT alone, and `bzip2.compress` is no longer slow.** A path takes
  0.99 of its time at the geometric mean (1.00 for zlib and LZ4, 0.99 for Zstandard, 1.01 for SQLite). bzip2 compression
  takes 0.82 of it: 1.22 times native time instead of 1.49, like Wasmtime's 1.23. The runtime starts a method in its
  precompiled code, counts in code that is also optimized, and its JIT recompiles frequently used methods with those
  counts, so the final code is still the JIT's with its profile. Over all paths that is 0.92 of the time on Wasmtime and
  0.97 of the time on Node.js.
- **The first pass matches a WebAssembly runtime's**: 1.38 times native time, against 2.30 under the JIT alone
  (`sqlite.insert` 2.2 instead of 10.1, `zstd.decompress` 1.6 instead of 5.3). A driver that measures nothing ends after
  32 to 45 ms instead of 62 to 84 ms.
- **The assembly grows to 2.7 to 3.3 times its size** with the code beside the CIL (SQLite's from 1.6 MB to 4.4 MB).
- **LZ4 compression is still slower than on both runtimes** (1.36, against 1.26 and 1.30; at level 9 1.24, against 1.18
  and 1.17), however the assembly is compiled.
- **Targeting AVX2 ahead of time**, the executable takes 0.99 of its time: 0.97 for Zstandard (`zstd.compress.19` 1.20
  instead of 1.30), and no measurable difference for the others. The integer code of these programs has little use for
  the newer instructions. The host of `aot` is now compiled by the SDK's own version of the ahead-of-time compiler;
  before, it was .NET 10's, while `rilica` ran on .NET 11, and the two produced equally fast code (0.99 to 1.00 over LZ4
  and Zstandard).

### The JIT's tiers and one function

A second investigation of why bzip2 compression is slow under the JIT alone mapped the samples to every version of a
method that the JIT compiled in a run.

- **The running code was compiled for one loop with the counts of an earlier loop.**
  - `BZ2_blockSort` (sorts a block, with everything inlined into it) is called once per block and runs several loops one
    after another. The first only clears a table. A call starts in instrumented code. When a loop has iterated often
    enough, the JIT compiles the method from that loop on (on-stack replacement), optimized with the counts so far.
    These cover the first loop but not the later ones, where the time goes.
  - The JIT's listing names this code `Tier1-OSR` "with Synthesized PGO": missing counts are estimated by rule. Based on
    them, the JIT keeps the values of the later loops in the frame: 57% of the method's samples are on instructions that
    access the frame, against 26% in the code for the same loop compiled without a profile (`DOTNET_TieredPGO=0`), which
    has 7,027 bytes instead of 10,232.
  - The whole pass takes 507 ms, against 402 ms without the profile and 414 ms without tiers.
- **Optimizing immediately makes that function fast but others slow.** A method marked
  `MethodImplOptions.AggressiveOptimization` has neither instrumented code nor a profile. With bzip2's five functions of
  that kind marked by name (a compiler hook for the measurement), `bzip2.compress` takes 0.86 of its time and
  `bzip2.decompress` 0.99. Marking every function with a loop, or every one with consecutive loops, makes bzip2
  compression equally fast, but `lz4.compress` takes 1.14 times its time, `lz4.compress.9` 1.10, `lz4.decompress` 1.04,
  `bzip2.decompress` 1.06, Zstandard's paths 1.00 to 1.07, and zlib's 0.97 to 1.04 (four runs, by the minimum).
- **The profile gives registers to the blocks that run.** In LZ4's compressor 14% of the samples are on instructions
  that access the frame with the profile and 27% without. `sqlite3VdbeExec`, the loop that runs SQLite's bytecode, costs
  5 ms of a pass of inserts with it and 24 ms without, when the bytecode position and its counters are in the frame.
- **A precompiled method is not replaced inside a loop**: the listing shows `BZ2_blockSort` as an optimized method that
  counts (`Instrumented Tier1`) and then as `Tier1`, compiled with the counts of whole calls. This gives the 0.82 above
  and keeps the profile everywhere else, so the compiler does not mark any function
  ([The JIT's tiers](design/compiler-codegen.md#the-jits-tiers)).
- **Nothing else was found to remove.** In the optimized code of everything that runs in the five programs, the only
  calls into Rilica's runtime are long block copies (`CopyLong`), the traps, and the image's load. A program has 2 to
  109 division instructions.
  - Inlining functions of up to 200 or 400 bytes wherever they are called (the plan's size is 100), without a profile,
    SQLite's paths take 0.97 to 1.00 of their time without it: the profile's benefit is not more inlining.
  - With the JIT tracking twice as many locals per method (`DOTNET_JitMaxLocalsToTrack=800`, which is 2,048), a pass
    takes 0.99 of its time at the geometric mean, under the JIT alone and precompiled (three runs), which is within this
    machine's noise.

### Vectors

`vector` is ten loops of the driver's own. clang vectorizes them where its target has vectors, and for WebAssembly only
with `-msimd128`. Three runs of seven subjects; the native code is clang's default for x86-64 (128-bit vectors), and the
machine has AVX2 and AVX-512. Minimum time of a pass, relative to native time:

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

- **With vectors an assembly takes a third of its time** over the ten loops (1.46 times native time instead of 4.14),
  like the WebAssembly runtimes with theirs (1.35 and 1.38). Every subject produced the same results.
- **`vector.gray` is slower with vectors** everywhere. For WebAssembly, clang's vectorizer reads every fourth byte
  individually: sixteen loads and sixteen element inserts, with the addresses taken from a vector of sixteen indices. An
  assembly holds that vector as a 512-bit one and extracts the elements again, which takes 2.6 times as long as its
  scalar loop; Wasmtime and Node.js take 1.3 times as long as theirs.
- **`vector.blend` is not vectorized for WebAssembly** (clang leaves its loop over the four bytes of a pixel scalar), so
  it says nothing about vectors.
- **Two scalar loops of an assembly are far slower than a runtime's**: `vector.upper` takes 3.5 times Wasmtime's time
  and `vector.mix` 3.7 times (each iteration chooses a byte or a sample by a comparison). This affects only the code
  without vectors and was not investigated.

**The five libraries with vectors.** Compiled with `-msimd128`, 194 of their 2,311 functions contain integer and pointer
vectors, including 256-bit and 512-bit ones. All five compile and produce the same results as on Wasmtime. Over three
runs of `rilica` and `wasmtime`, each with and without vectors, an assembly takes 1.01 of its time at the geometric
mean, and the module on Wasmtime 1.01 of its own: no hot loop in them benefits from vectors. The one path that differs
in both is `lz4.decompress`, at 1.19 and 1.18 of its time with vectors, so the cause is clang's code and not how it is
run: its checksum ([below](#the-checksum-of-lz4)).

**Vectors for AArch64.** clang generates vectors for AArch64 by default, some of them wider than 512 bits, which an
assembly computes in parts ([Representation](design/compiler-codegen.md#representation)). Three runs of `native`,
`musl --address-model host -march=armv8-a+nosimd`, and `musl --address-model host` (700 ms of warm-up, 300 ms and five
passes timed), on a 2.1 GHz Xeon with AVX-512, .NET 11.0.1, and clang 18. Geometric means of the minimum time of a pass
relative to native time, and the paths that vectors change by more than a tenth:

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

- **Arithmetic loops take a quarter of their time**, and less than native time where the JIT uses 512 bits for what
  clang compiled to 128 for x86-64 (`vector.sum`, `count`, and `max`: 0.48, 0.38, and 0.64).
- **The libraries take as long as before.** LZ4 decompression is slower with vectors because of
  [its checksum](#the-checksum-of-lz4).
- Every subject produced the same results. With `DOTNET_EnableAVX512=0`, an assembly with vectors still takes 0.03 to
  0.71 of its time without them in `vector`, and 0.85 to 1.21 in the libraries. On Arm64, .NET has 128-bit vectors and
  computes wider ones in halves: see the next measurement.

### Apple silicon

An Apple M4 (10 cores, macOS 27.2) with .NET 11.0.0 and Homebrew's clang 22.1.8, three runs, 500 ms of warm-up, 300 ms
and five passes timed. Here the assembly runs on Arm64, and the native code is compiled for the same architecture.
Geometric means of the minimum time of a pass, relative to native time. The columns come from two measurements:
`native rilica "musl --address-model host"` and, after a merge that changed the last of them by at most 0.02 in the
libraries, `native "nosimd=musl --address-model host -march=armv8-a+nosimd" "musl --address-model host"`:

| Paths | `rilica` (wasm32) | `musl --address-model host` | the same without vectors |
|---|---:|---:|---:|
| zlib without `crc32` (5) | 1.22 | 1.09 | 1.14 |
| Zstandard (5) | 1.58 | 1.21 | 1.25 |
| LZ4 (3) | 1.31 | 1.19 | 1.10 |
| bzip2 (2) | 1.45 | 1.22 | 1.25 |
| SQLite (7) | 1.43 | 1.20 | 1.18 |
| The five libraries without `crc32` (22) | 1.40 | 1.18 | 1.18 |
| `zlib.crc32` | 6.47 | 5.82 | 5.88 |
| `vector` (10) | 9.20 | 1.79 | 8.71 |

- **An AArch64 program is closer to native code than a wasm32 one**, by a sixth over the libraries: like the native
  code, it has 64-bit operations and vectors.
- **`crc32` is a different program on this host.** clang compiles for Apple's own processors, which have a CRC
  instruction, and zlib uses it when the compiler announces it. Compiled for any Armv8 (`native -march=armv8-a`), the
  native code takes 3.3 times as long, and an assembly 1.8 times that.
- **The JIT's 128-bit vectors are enough for most loops of `vector`**: `count`, `upper`, and `matrix` take native time
  (1.00 to 1.06). `blend` (4.9 to 5.3), `sum` (3.3), and `mix` (2.9 to 3.4) are the furthest from it; the reason was not
  investigated. `length` takes either 0.12 or 0.65 ms, varying between runs of one subject.
- **In the libraries vectors help and hurt**: Zstandard and zlib are slightly faster with them, LZ4 decompression is
  slower here too (1.08 instead of 0.88), and so is `sqlite.group` (1.30 instead of 1.14).
- **First pass and startup**: the first pass takes 3.6 times native time, and a driver that measures nothing ends after
  35 to 63 ms (5 to 11 ms compiled for the host).
- **`malloc`**: the programs of the table used musl's `malloc`, which now requires linking `malloc-musl.o`. With .NET's,
  measured in the same turns, the libraries take the same time (1.26 and 1.26, including `crc32`).
  [A `malloc` that is .NET's](design/linux-syscalls.md#a-malloc-that-is-nets) has the time of a single allocation.

### The checksum of LZ4

LZ4 decompression is slower with vectors because of its checksum. The driver's frames contain a checksum of the original
data (XXH32), which compression and decompression compute over the whole input. Its loop has four independent sums, each
multiplied by a constant in every iteration, and clang puts the four into a `<4 x i32>`. An iteration cannot start
before the multiplication of the previous one has finished, and on this Xeon `vpmulld` takes 10 cycles where `imul`
takes 3. The table shows `musl --address-model host` with LZ4's files compiled either way, four or five rounds in turns,
minimum time of a pass:

| `lz4.c`, `lz4frame.c`, `lz4hc.c` | `xxhash.c` | `lz4.decompress` |
|---|---|---:|
| Without vectors | Without | 6.0 ms |
| With | With | 7.3 ms |
| With | Without (`-fno-slp-vectorize`) | 6.1 ms |
| Without | With | 7.2 ms |

- **The same happens wherever clang vectorizes this loop.** For wasm32 with `-msimd128` a pass takes 8.0 ms, and 6.7
  with this file compiled without vectors (6.6 with no vectors at all). In native code clang does it too, with `pmuludq`
  where SSE4.1 is missing: 6.5 ms, and 5.6 with `-fno-slp-vectorize` (6.8 and 5.6 with `-mavx2`). This is why the
  assembly without vectors was faster than the native code.
- **The compiler does not work around it.** The generated loop matches the source loop. In C, on the same input, the
  loop takes 1.8 ms with four `imul` and 2.9 with `vpmulld`; with two `vpmuludq` instead, or a rotation in one
  instruction, 2.6 at best. It also depends on the processor: `vpmulld` takes 3 cycles on Zen 3 and 4
  ([uops.info](https://uops.info/html-instr/VPMULLD_XMM_XMM_XMM.html)), and an assembly does not know where it will run.
- **What a program can do**: compile `xxhash.c` with `-fno-slp-vectorize`, or use a newer xxHash than the 0.6.5 that LZ4
  1.10.0 includes. Version 0.8.2 prevents the vectorization, for AArch64 and WebAssembly too, and its source explains
  why. Replacing LZ4's copy with it gives 6.1 ms. A frame only has a checksum when requested (`contentChecksumFlag`),
  and `LZ4_decompress_safe` computes none.

### How far the numbers go

The machine is a virtual one. For seconds at a stretch, a path takes one of two times on it, in every subject (Zstandard
decompression 10 or 15 ms compiled for the host). The minimum of seven runs is mostly the faster one, and the medians
are a tenth to a third above the minimum. The table can distinguish 1.2 from 1.5, but not 1.30 from 1.35. To measure a
compiler change of a few percent, use a quiet machine and more runs.

## Packed subtraction and JIT timing

A separate run on a Xeon Platinum 8573C VM (Debian 13 x64, clang 19.1.7, .NET 11.0.1, Wasmtime 52.0.0, and Node.js
24.22.3) compared two changes independently. The old compiler was `c2db47f`. The first change is in the generated
assembly. The second is an experiment with runtime settings and does not change the CIL.

The same drivers, input, bitcode, and WebAssembly modules were reused across three rounds, rotating the order of the
subjects each round. The table gives the median of the three per-run medians, in milliseconds per warm pass. Each path
warmed up for at least 500 ms and three passes, then ran for at least 250 ms and three more passes. This is a shorter
run than the historical measurements above. The first pass is reported separately. To repeat the comparison with an
unmodified checkout beside this one (the script prints minimums as well, and runs both checkouts even if they emit
identical code):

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

**Host-addressed programs.** The change above only recognized the loop as clang writes it for wasm32, with 32-bit
pointers. Level 1 was therefore slower for `musl --address-model host` than for wasm32, while the other levels were
faster. Samples of the running code located the whole difference in `fill_window`: 23 ms of a pass at level 1, where
wasm32 took 6 ms (including `adler32_z`, which the JIT inlined into it for host addresses). Every other function was as
fast or faster. The compiler now finds the neighbors by
[computing with their addresses](design/compiler-codegen.md#values), and `fill_window` takes 9 ms. Five rounds of all of
zlib's paths, in turns, with the minimum milliseconds of each and the ratio to native:

| Path | Native | wasm32 before | wasm32 | Host-addressed before | Host-addressed |
|---|---:|---:|---:|---:|---:|
| `zlib.deflate.9` | 277 | 341 (1.23) | 329 (1.19) | 301 (1.08) | 282 (1.02) |
| `zlib.deflate.1` | 117 | 136 (1.16) | 131 (1.12) | 148 (1.27) | 127 (1.09) |
| `zlib.deflate.6` | 321 | 380 (1.18) | 373 (1.16) | 364 (1.13) | 334 (1.04) |
| `zlib.inflate` | 35.6 | 37.1 (1.04) | 37.3 (1.05) | 35.1 (0.99) | 34.3 (0.96) |
| `zlib.crc32` | 2.30 | 3.30 (1.44) | 3.30 (1.44) | 2.58 (1.12) | 2.58 (1.12) |
| `zlib.adler32` | 3.60 | 3.85 (1.07) | 3.86 (1.07) | 3.88 (1.08) | 3.86 (1.07) |

For wasm32 the loop still subtracts from four entries at a time, so the differences between its two columns are mostly
noise. Level 1 run alone improved from 151.5 to 135.6 ms for the host-addressed program on .NET 11.0.1, and from 145.4
to 131.9 ms on .NET 10.0.16. The assemblies of Zstandard, LZ4, bzip2, and SQLite did not change.

### The CRC of zlib

zlib's `crc32` has two implementations, and the compiler's target selects one: tables, or AArch64's CRC instructions if
clang is given `-march=armv8-a+crc` (`"crc=musl -march=armv8-a+crc --address-model host"`). On an AArch64 processor the
native library also uses the second. x64 has no such instruction; its replacement there
([CRC instructions](design/compiler-codegen.md#crc-instructions)) is slower than the tables only for a single byte. One
call from an aligned address on a 2.1 GHz Xeon with .NET 11.0.1, minimum of 6 rounds in nanoseconds; native is the same
C compiled by clang for x64, with the tables:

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

- **From 19,200 bytes on, zlib computes three sums in one loop**, each over a third of the data, so that an AArch64
  processor can start one instruction while waiting for another. Such a loop is compiled as written and reaches about 5
  GB/s. The loop with one sum is folded and reaches 27 GB/s.
- **A single byte** takes a nanosecond more, spent on counting the words, of which there are none.
- From an unaligned address, the bytes before the first word are looked up one by one (2.5 ns each), as with the tables:
  0.17 to 1.01 times the tables' time from 4 bytes on.

### Images, for AArch64 on x64

`webp` and `image` were added to compare the machine code of an assembly with the native program's, and `vector` was
measured again. The drivers are compiled for AArch64 Linux with `--address-model host` and run by the JIT
(`musl --address-model host`) and as Native AOT (`musl-aot`). "Before" is Rilica `fcb00d0`. Median of five runs, each
divided by one of `native` beside it, on a Xeon with AVX-512 (Emerald Rapids), clang 18.1.3, and .NET 11.0.1 (the
machine is shared, and one path varies by 10% between runs):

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

Samples of both programs' machine code showed what the time had been spent on. All of these are fixed, except that wide
vectors under Native AOT need an option:

- **Shuffles.** libwebp's NEON intrinsics transpose matrices and combine halves of vectors. Each `shufflevector` was a
  shuffle with its indices in memory, and one of two vectors took three instructions. `ITransform` had 1,485 bytes of
  code that way and now has 633; the native SSE2 version has 869.
- **16-bit products** were computed in 32 bits, by an instruction of ten cycles, and so were the rounded high halves
  that a quantizer consists of.
- **256-bit and 512-bit vectors under Native AOT** are method calls there: decompressing an image took 7.3 times native
  time, mostly in the color conversion. `--widest-vector 128` avoids such vectors
  ([Vector width](design/compiler-codegen.md#vector-width)).
- **Widening bytes to 32 bits** makes four vectors from one: each quarter was extracted from the 16 bytes and widened
  twice. Now the halves are widened once, and then those again. This was found on an Apple M4, where 128-bit vectors had
  made summing loops slower than before.
- **48-byte vectors** (16 pixels of three colors) went through memory in pieces of different sizes than they were read
  in.
- **Division by a constant** (`image.mean` adds nine pixels and divides by 9) was done one element at a time, in a
  runtime call per vector.
- **The minimum and maximum of two bytes** were an unpredictable branch each: 73% of the time of `image.median` was
  spent on the 14 pixels of each row that are left over from its vectors.
- **Sums of two products, and averages**, which libwebp's transforms and filters consist of, took three to six
  instructions where one exists.
- **Shifts by a different count per element** took a loop of 80 instructions without AVX2, and therefore under Native
  AOT: 6% of what `webp.lossless.encode` runs.

Remaining differences:

- **Other algorithms.** `native` does not always run the same C: libwebp has SSE2 loops for `webp.scale` and
  `webp.lossless.encode` where the AArch64 version has only C.
- **`vector.sum` and `vector.count`** take 0.76 and 0.85 times as long with `--widest-vector 512`, where AVX-512 is
  available.

An experiment gave each load its own address computation where several loads share one (`table[i].bits`,
`table[i].value`), which costs no extra instruction on x64. Seven programs ran 1 to 3% fewer instructions, but no path
took less time, so it was not adopted.

### Images, on Arm64

The same programs were examined in the JIT's Arm64 code. `qemu-aarch64` 9.2 with a plugin counts each block of code and
runs .NET for Arm64 as well as native programs. Both are built from the same bitcode here, so their functions can be
compared side by side. The table shows the instructions that one pass of the paths runs, including the driver's checks,
relative to the native program. "Before" is Rilica `8193801`:

| | Native | JIT before | JIT |
|---|---:|---:|---:|
| `webp.lossy.decode` | 660 million | 1.49 | 1.24 |
| `webp.lossy.encode` | 1,632 million | 1.52 | 1.29 |
| `webp.scale` | 455 million | 1.23 | 1.12 |
| all paths of `image` | 832 million | 1.38 | 1.22 |
| all paths of `vector` | 548 million | 1.22 | 1.12 |

More than half of the additional instructions in libwebp were NEON operations for which the assembly used two to six
instructions, and its shuffles. Each is now one instruction where .NET has it
([Arm64 instructions](design/compiler-codegen.md#arm64-instructions)). On x64 the code is unchanged except that image
pixels are split in fewer steps: `vector.blend` takes 0.79 of its time under the JIT and `webp.lossy.decode` 0.89. The
compressors and SQLite run the same instructions as before.

The next table shows the time on an Apple M4 (macOS 27.2, .NET 11.0.0, clang 22.1.8): geometric means of the medians of
five runs, each divided by one of `native`, with 256-bit vectors under the JIT and 128-bit ones as Native AOT. The paths
of zlib and SQLite are within 2.5% of their previous times:

| | JIT before | JIT | AOT before | AOT |
|---|---:|---:|---:|---:|
| `image` | 1.38 | 1.19 | 1.41 | 1.19 |
| `vector` | 1.38 | 1.16 | 1.31 | 1.03 |
| `webp` | 1.35 | 1.23 | 1.32 | 1.19 |

#### Computations in 16 bits

After that change, `image.edges` still took 1.60 times native time on the M4 as Native AOT. It subtracts bytes in 32
bits. The native program does too, but its compiler has shorter ways to widen them. Neither `image.edges` nor
`image.blur` needs 32 bits ([Narrowing, widening, and sums](design/compiler-codegen.md#narrowing-widening-and-sums)). In
16 bits:

- **Arm64:** the two functions run 0.50 and 0.80 of their previous instructions, which is 0.63 and 0.93 of the native
  count.
- **x64**, on the machine of the tables above: they take 0.50 and 0.49 of their time under the JIT, and run 0.58 and
  0.76 of their instructions as Native AOT.
- **M4:** `image.edges` takes 0.69 times native time (1.53 before; as Native AOT 0.75 instead of 1.60), which brings the
  mean of `image` to 1.08 and 1.09. `image.blur` takes as long as before, 1.25 and 1.13.

No other path of `image`, `vector`, or `webp` changed.

#### Loops for Apple's processors

For an unspecified AArch64 processor, clang processes two vectors per loop iteration; for an Apple M1, which `native`
targets on a Mac, four. A sum or a maximum in each iteration waits for that of the previous one, so a processor that
could add four vectors at once adds two. `-mtune=apple-m1` changes this without changing which processors the code runs
on. On the M4:

- `vector.max` improves from 1.64 to 0.98, and `webp.scale` from 1.36 to 1.31 (1.18 to 1.14 as Native AOT).
- `vector.count` goes from 0.54 to 0.57 under the JIT, and the mean of SQLite's paths from 1.13 to 1.15, which is little
  more than the difference between two runs.
- The other paths of `image`, `vector`, `webp`, and zlib do not change. `vector.sum` also needs the next change.

#### Loops that add everything up

These loops now use `udot`, although clang was not told that the instruction exists
([Narrowing, widening, and sums](design/compiler-codegen.md#narrowing-widening-and-sums)). `vector.sum`, the only such
loop in the programs, changed as follows:

- **Arm64:** its loop runs 10.3 million instructions instead of 36.8 million; the native program, compiled for any
  AArch64, runs 23.5 million.
- **x64:** it takes 0.73 of its time under the JIT. As Native AOT it takes 0.58 of its time with 0.38 of its
  instructions.
- **M4:** it goes from 2.05 to 1.86, and to 1.01 with `-mtune=apple-m1`. An iteration is hardly more than two `udot`,
  each of which waits for that of the previous iteration, and four per iteration take no longer. Native code without
  either change also takes twice as long.

The next table shows other such loops in C, over 16 Ki elements on the x64 machine: their time relative to before, the
minimum of three runs, with 256-bit and 128-bit vectors:

| | 256 | 128 |
|---|---:|---:|
| Sum of bytes, in 32 bits | 0.49 | 0.30 |
| Sum of bytes, in 64 bits | 0.23 | 0.14 |
| Sum of signed bytes | 0.45 | 0.29 |
| Sum of signed shorts | 0.84 | 0.58 |
| Absolute differences of bytes | 0.20 | 0.15 |
| Squared differences of bytes | 0.46 | 0.34 |
| Products of shorts | 0.65 | 0.58 |
| Products of bytes | 0.66 | 0.52 |
| Products of signed bytes | 0.56 | 0.47 |

#### Calls through pointers

`VP8Decimate` calls libwebp's transforms through pointers. Each call looked up the method in the program's table and
checked that it exists and has the right type: about ten instructions and an indirect jump. libwebp sets most of its
pointers to the same function on every AArch64 processor, and those calls now go directly to that function
([Calls](design/compiler-memory-and-calls.md#calls)). As Native AOT on x64, instructions of one pass relative to before:

| | Instructions | Reads | Mispredicted branches |
|---|---:|---:|---:|
| `webp.lossy.encode` | 0.92 | 0.88 | 0.87 |
| `webp.lossy.decode` | 0.94 | 0.89 | 0.90 |
| `webp.lossless.encode` | 0.98 | 0.96 | 0.99 |
| `webp.lossless.decode` | 0.98 | 0.96 | 0.99 |

The time there is 0.98 of what it was, hardly more than the difference between two runs. On an Apple M4, relative to
native time:

- `webp.lossy.encode` goes from 1.33 to 1.30 under the JIT and from 1.32 to 1.30 as Native AOT.
- As Native AOT, `webp.lossless.encode` goes from 1.19 to 1.16 and `webp.lossy.decode` from 1.22 to 1.20.
- Under the JIT, `webp.lossless.encode` went from 1.18 to 1.20, about as much as its runs differ. The others did not
  change.

No other program has such a pointer: SQLite's are in structures that are copied as a whole.

#### 64-bit vectors

clang 22 represents `int64x1_t` of `arm_neon.h` as a scalar between two vectors, where clang 18 kept vectors throughout.
libwebp's transposed matrices therefore went through general-purpose registers and back. They now stay vectors, and two
that are stored next to each other use one store. On the Apple M4, with IR of clang 22 (`main` before it is `0891120`;
median of nine runs in turns), relative to native time:

| Path | JIT before | JIT | Native AOT before | Native AOT |
|---|---:|---:|---:|---:|
| `webp.lossy.encode` | 1.32 | 1.21 | 1.30 | 1.20 |
| `webp.lossy.decode` | 1.21 | 1.20 | 1.19 | 1.18 |
| `webp.lossless.encode` | 1.18 | 1.18 | 1.14 | 1.14 |
| `webp.lossless.decode` | 1.13 | 1.14 | 1.12 | 1.13 |
| `webp.scale` | 1.18 | 1.18 | 1.18 | 1.18 |

Nearly all of this is `FTransform_NEON`, which took 5.89 ms of a pass as Native AOT and now takes 3.32; native code
takes 2.17. No other program of the benchmark has such code.

#### Choices

A choice between two values left the chosen one on the CIL stack across a branch, where the JIT stores and loads it on
both paths, and combined conditions (`a || b`) were a branch each. Now a choice assigns the value's own local, and the
conditions are computed as one number ([Values](design/compiler-codegen.md#values), "Conditional selects"). On Arm64,
LZ4 runs 0.952 of its instructions, `image.mean` 0.865, and SQLite, zlib, Zstandard, and libwebp 0.995 to 0.998. On the
Apple M4 (medians of nine runs in turns; new time relative to the old, and relative to `native` before and after):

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

- `image.mean` and `image.edges` widen the upper halves of vectors in place. In `webp.lossy.encode` the change affects a
  data-dependent check whether any of 16 coefficients is large.
- The two rows before the last lose most. `BZ2_decompress` runs 0.7% fewer instructions than before, but one value of
  its inner loops moved from a register to the stack; the JIT chooses anew which one with every change of the code.

#### Products of a counter

`image.turn` reads the pixels of a row and writes those of a column. It computed both addresses from its counter in
every iteration, one of them with a multiplication. That is now a variable that grows by the length of a line
([In loops](design/compiler-codegen.md#in-loops), "Loop-counter strength reduction").

- **Arm64:** `image.turn` runs 0.65 of its instructions, 11 per iteration where native code has 9. SQLite runs 0.14%
  more, and the others as many as before.
- **M4**, measured as above: `image.turn` takes 0.95 of its time (from 1.31 to 1.25 times native time, under the JIT and
  as Native AOT). `image.resize` takes 0.90 (1.27 to 1.14) with the same number of instructions, because one of the 18
  multiplications of its iteration became an addition. The mean of all 36 paths is 0.995 under the JIT and 0.998 as
  Native AOT.
- `webp.scale` takes 1.085 as Native AOT and 1.001 under the JIT with unchanged instructions: its loops moved by 32
  bytes.

#### Values that one branch uses

The optimizer computes cheap values early, even if only one side of a branch uses them. They are now computed on the
side that uses them ([At their uses](design/compiler-codegen.md#at-their-uses), "Sunk into a branch"). On Arm64, LZ4
runs 0.972 of its instructions and Zstandard 0.983. On the M4, measured as above:

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `zstd.compress.3` | 0.947 | 1.32 to 1.25 | 0.943 | 1.32 to 1.25 |
| `zstd.compress.19` | 0.982 | 1.05 to 1.03 | 0.987 | 1.04 to 1.03 |
| `lz4.compress.9` | 0.958 | 1.23 to 1.18 | 0.972 | 1.22 to 1.19 |
| `lz4.compress` | 1.007 | 1.20 to 1.21 | 1.008 | 1.20 to 1.21 |
| SQLite, the mean of 7 paths | 1.001 | 1.153 to 1.154 | 0.989 | 1.071 to 1.059 |
| all 36 paths | 0.996 | 1.166 to 1.161 | 0.993 | 1.149 to 1.140 |

`webp.scale` as Native AOT is back where it was before [Products of a counter](#products-of-a-counter), at 1.18 times
native time: its loops moved again.

#### `memcmp`

musl's `memcmp` compares byte by byte. It was replaced by the runtime's comparison
([musl for Linux on AArch64](design/linux-syscalls.md#musl-for-linux-on-aarch64-engmusl)). Time of one call for two
equal blocks on the M4 (ns, median of three runs; `native` calls the system library's `memcmp`):

| Bytes | musl's C | Now | `native` |
|---|---:|---:|---:|
| 4 | 1.36 | 1.68 | 1.57 |
| 8 | 2.26 | 1.64 | 1.57 |
| 16 | 4.65 | 1.88 | 1.12 |
| 32 | 8.35 | 2.28 | 1.12 |
| 64 | 15.6 | 4.3 | 2.0 |
| 256 | 68.3 | 7.6 | 4.8 |
| 4,096 | 984 | 76 | 74 |

No program of the benchmark often compares blocks as long as the longer ones here. SQLite's sorts compare names that
differ in their first three bytes, where a byte loop is fastest: `sqlite.index` and `sqlite.group` take 1.017 and 1.009
of their time, `sqlite.lookup` 0.991, and the other four 0.994 to 1.002.

#### Functions for strings

musl's `strlen`, `memchr`, `strcmp`, `strcpy`, and the functions like them were replaced by the runtime's, which use
vectors ([musl for Linux on AArch64](design/linux-syscalls.md#musl-for-linux-on-aarch64-engmusl)). Time of one call on a
Xeon (Emerald Rapids) under the JIT (ns, strings of that length):

| | Bytes | musl's C | Now | glibc |
|---|---:|---:|---:|---:|
| `strlen` | 12 | 3.5 | 1.2 | 1.1 |
| | 200 | 18 | 5.8 | 3.5 |
| | 2,000 | 144 | 18 | 14 |
| `memchr` | 12 | 7.9 | 3.2 | 1.4 |
| | 2,000 | 194 | 22 | 18 |
| `strcmp` | 12 | 3.8 | 2.4 | 1.8 |
| | 200 | 76 | 7.5 | 6.9 |
| | 2,000 | 635 | 66 | 29 |
| `strcpy` | 4 | 1.9 | 2.6 | 2.2 |
| | 12 | 3.9 | 2.4 | 1.8 |
| | 2,000 | 487 | 41 | 31 |

Very short strings take longer than with musl's loops. On a Ryzen 7 255, `strcpy` of up to 4 bytes takes 0.6 to 1.0 ns
more, and of exactly 16 bytes 1.7; `strncpy` of up to 2 bytes 1.1 to 1.9; `memrchr` in up to 12 bytes 1 to 3; `strcmp`
of equal strings of up to 4 bytes 0.3 to 0.7, and of strings that end within 16 bytes of a page's end 2.

#### Variables near the start of the data

Addressing a variable in the program's data takes two instructions more than addressing one within 4 KiB of the start of
the data. The variables that loops use are now placed there
([The linker](design/ir-and-linker.md#the-linker-rilicalinker)). On Arm64, `zstd.compress.19` runs 0.956 of its
instructions, `zstd.compress.3` 0.981, libwebp 0.990, zlib 0.993, and bzip2 and SQLite 0.994. On the M4, measured as
above:

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `zstd.decompress` | 0.914 | 1.23 to 1.12 | 0.928 | 1.24 to 1.15 |
| `zlib.crc32` | 0.919 | 6.03 to 5.54 | 0.919 | 6.03 to 5.54 |
| `webp.lossy.encode` | 0.989 | 1.18 to 1.17 | 0.995 | 1.15 to 1.14 |
| `zstd.compress.19` | 0.993 | 1.04 to 1.03 | 0.994 | 1.03 to 1.02 |
| `sqlite.group` | 1.001 | 1.11 to 1.11 | 1.013 | 1.03 to 1.04 |
| all 36 paths | 0.994 | 1.163 to 1.156 | 0.995 | 1.141 to 1.135 |

Removing these instructions saves less time than removing others: a processor computes such an address in parallel with
the rest.

#### Choices in loops

In a loop, the JIT compiles each choice between two values to a branch. In the compressors these depend on the data, so
many are mispredicted. Some are now computed without a branch ([In loops](design/compiler-codegen.md#in-loops),
"Branchless selects in loops"). On the M4, measured as above:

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

`sqlite.scan` and `sqlite.lookup` (1.012) take longer as Native AOT but not under the JIT. The reason was not
investigated.

#### Points of three and four elements

Reading or writing whole pixels now uses one Arm64 instruction (`ld3`, `ld4`, `st3`, or `st4`), and so does widening and
shifting a vector ([Arm64 instructions](design/compiler-codegen.md#arm64-instructions)). On the M4, measured as above:

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `image.ycc` | 0.922 | 0.96 to 0.88 | 0.924 | 0.96 to 0.88 |
| `webp.lossy.decode` | 0.937 | 1.19 to 1.12 | 0.942 | 1.18 to 1.11 |
| `image.blur` | 1.001 | 1.13 to 1.13 | 0.977 | 1.15 to 1.13 |
| `webp.lossless.encode` | 0.999 | 1.14 to 1.14 | 1.017 | 1.12 to 1.14 |
| `zstd.decompress` | 1.022 | 1.13 to 1.16 | 1.000 | 1.13 to 1.13 |
| all 36 paths | 0.997 | 1.148 to 1.144 | 0.995 | 1.127 to 1.122 |

The last two paths before the mean are slower in only one of the two ways to compile them. The reason was not
investigated.

Remaining: the address of an array on the stack is computed at each access.

### The compressors and SQLite

These programs consist of scalar code, which nothing above changed. They were later examined in the same way. Times on
this machine vary more between runs than there was to gain, so the table shows what Valgrind's `cachegrind` counts: the
instructions, memory reads, and memory writes of all paths of each program as Native AOT, relative to `native`. "Before"
is Rilica `d486d6b`:

| Program | Instructions before | Instructions | Reads before | Reads | Writes before | Writes |
|---|---:|---:|---:|---:|---:|---:|
| zlib | 1.44 | 1.33 | 1.28 | 1.29 | 1.10 | 1.10 |
| Zstandard | 1.40 | 1.37 | 1.47 | 1.44 | 2.06 | 1.99 |
| LZ4 | 1.32 | 1.25 | 1.62 | 1.37 | 3.01 | 2.45 |
| bzip2 | 1.34 | 1.21 | 1.11 | 1.09 | 1.47 | 1.45 |
| SQLite (mean of its paths) | 1.53 | 1.48 | 1.40 | 1.38 | 1.87 | 1.77 |

Over seven to nine runs of both side by side, Native AOT takes 0.97 of its previous time in the mean of the 23 paths
(`lz4.compress.9` 0.91, `bzip2.compress` and `zlib.deflate.1` 0.94), and the JIT as long as before. The removed
instructions came from:

- **Values far from their uses.** A value occupied a register from its computation to its use, and the JIT moved others
  to the stack: a comparison, the lower half of a number, an address a few bytes from another. Such values are now
  computed at each use ([At their uses](design/compiler-codegen.md#at-their-uses)).
- **Bytes carried by a loop** were extended to 32 bits in every iteration although their upper bits were known to be
  zero: zlib's match search spent one of its 20 instructions on this.
- **zlib's `slide_hash`** subtracted shorts in 32 bits and reversed each vector twice: 48 instructions for 16 shorts,
  where `native` needs 12, as Rilica now does.
- **musl's `memcpy`** is generic C for processors without an assembly version. With .NET's, `sqlite.insert` mispredicts
  8% fewer branches.
- **The sign of a byte**, which SQLite checks for each byte of a variable-length number, took two instructions.

#### Chained table loads

On Arm64, zlib's match search had one more problem. It follows a chain through a table (`cur = prev[cur & mask]`), so
each load waits for the previous one. An Arm64 load instruction can extend and scale an index itself, but the JIT used a
separate instruction before the load, which every iteration also waited for. Now the load does it
([In loops](design/compiler-codegen.md#in-loops), "Pointer-chasing indices"). On an Apple M4 (.NET 11.0.0, medians of
seven runs, relative to `native`):

| | JIT before | JIT | AOT before | AOT |
|---|---:|---:|---:|---:|
| `zlib.deflate.9` | 1.23 | 0.99 | 1.23 | 1.01 |
| `zlib.deflate.6` | 1.09 | 0.96 | 1.09 | 0.96 |
| `zlib.deflate.1` | 1.11 | 1.10 | 1.07 | 1.06 |
| `zlib.inflate` | 1.02 | 1.02 | 1.06 | 1.06 |

`zlib.deflate.9` and `zlib.deflate.6` run 0.945 and 0.966 of their previous instructions on Arm64, so the time was lost
to waiting and not to the number of instructions. LZ4 and bzip2 also have a few such loads and take as long as before.
On x64 `zlib.deflate.9` runs 0.956 of its instructions as Native AOT, because of one copy less, in the same time.

#### One local per value

Values shared locals, as they share registers in machine code. To the JIT such a local is one variable, which it writes
back to the stack each time that it takes the register away; a local that is written in only one place is stored once.
In host-addressed programs each value therefore has its own local, as long as the JIT can track them
([In locals](design/compiler-codegen.md#in-locals)). On Arm64, libwebp, Zstandard, and bzip2 run 0.8 to 1.6% fewer
instructions, SQLite 0.6%, zlib 0.3%, and LZ4 as many as before. On the M4 (medians of seven runs; new time relative to
the old, and relative to `native` before and after):

| | JIT | of `native`'s | AOT | of `native`'s |
|---|---:|---:|---:|---:|
| `webp.lossless.decode` | 0.905 | 1.13 to 1.02 | 0.911 | 1.11 to 1.01 |
| `zstd.decompress` | 0.967 | 1.27 to 1.23 | 0.961 | 1.27 to 1.22 |
| `sqlite.change` | 0.960 | 1.25 to 1.20 | 1.012 | 1.06 to 1.07 |
| `sqlite.lookup` | 0.982 | 1.17 to 1.15 | 0.978 | 1.11 to 1.09 |
| `zlib.deflate.1` | 1.019 | 1.06 to 1.08 | 1.002 | 1.07 to 1.07 |
| `zstd.compress.3` | 1.015 | 1.29 to 1.31 | 1.013 | 1.28 to 1.30 |
| all 36 paths of the libraries and `image` | 0.992 | 1.189 to 1.180 | 0.994 | 1.166 to 1.159 |

The two rows before the last lose most. The ranges of the runs do not overlap for the first two rows, nor for
`sqlite.change` under the JIT.

#### Remaining differences

- **Values on the stack.** Where a loop has more values than there are registers, the JIT stores more of them on the
  stack than clang does, and copies more between registers. Two more workarounds were tried on LZ4: the inner loop as a
  separate method, and keeping values that a loop does not use in memory while it runs. The better one took 0.97 of the
  time, so neither was adopted.
- **The C library.** About half of the additional instructions of `sqlite.insert` come from musl's `printf`, which
  formats the text of the rows, compared with glibc's.
- **bzip2 under the JIT** takes as long as before to compress, with a ninth fewer instructions: the code layout that the
  JIT derives from the counts of the first runs matters more. Without them (`DOTNET_TieredPGO=0`) it takes 0.89 of the
  time, before and after.

### An interpreter

Lua's `luaV_execute` is one function with the code of all 83 instructions, each of which ends with a jump to the next
through a table of addresses (`goto *`), as in the interpreters of many languages. Rilica compared the address with that
of each block in turn, so an instruction in the middle of the table was forty comparisons away. It is now one jump
through a table of the JIT's
([A jump to the address of a block](design/compiler-codegen.md#a-jump-to-the-address-of-a-block)). On Arm64, `lua.calls`
and `lua.loops` run 0.40 of their instructions, `lua.nbody` 0.58, and the others 0.76 to 0.87.

Times on a 2.3 GHz Xeon with .NET 11.0.1 (minimum of five runs, relative to `native`; `node` runs the WASI module;
`musl` and Native AOT are host-addressed):

| | `native` | WASI before | WASI | `node` | `musl` before | `musl` | Native AOT before | Native AOT |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `lua.calls` | 9.3 ms | 3.26 | 1.25 | 1.30 | 3.21 | 1.13 | 5.96 | 1.17 |
| `lua.loops` | 2.4 ms | 4.32 | 1.51 | 1.46 | 4.32 | 1.26 | 8.18 | 1.41 |
| `lua.sort` | 4.7 ms | 1.15 | 1.01 | 1.32 | 0.86 | 0.70 | 1.44 | 1.07 |
| `lua.strings` | 2.0 ms | 1.26 | 1.08 | 1.66 | 1.09 | 0.93 | 1.75 | 1.29 |
| `lua.nbody` | 3.4 ms | 2.64 | 1.64 | 1.57 | 2.44 | 1.24 | 3.92 | 1.15 |
| `lua.objects` | 4.2 ms | 1.39 | 1.04 | 1.31 | 1.62 | 1.23 | 2.25 | 1.23 |
| Geometric mean | | 2.05 | 1.23 | 1.43 | 1.93 | 1.06 | 3.20 | 1.22 |

On an Apple M4 (nine runs, medians), new time relative to the old, and relative to `native`:

| | JIT | of `native` | Native AOT | of `native` |
|---|---:|---:|---:|---:|
| `lua.calls` | 0.169 | 1.69 | 0.157 | 1.57 |
| `lua.loops` | 0.142 | 1.09 | 0.135 | 1.03 |
| `lua.sort` | 0.689 | 1.06 | 0.683 | 1.03 |
| `lua.strings` | 0.709 | 1.22 | 0.691 | 1.18 |
| `lua.nbody` | 0.289 | 1.73 | 0.268 | 1.59 |
| `lua.objects` | 0.550 | 1.32 | 0.506 | 1.18 |
| Geometric mean | 0.351 | 1.33 | 0.333 | 1.24 |

Later changes removed other work between two instructions of the interpreter
([From one instruction of an interpreter to the next](design/compiler-codegen.md#from-one-instruction-of-an-interpreter-to-the-next)).
Instructions on Arm64 in the program's own functions, relative to `native`:

| | Jump through a table | Now |
|---|---:|---:|
| `lua.calls` | 1.58 | 1.28 |
| `lua.loops` | 1.90 | 1.41 |
| `lua.sort` | 1.17 | 1.13 |
| `lua.strings` | 1.14 | 1.10 |
| `lua.nbody` | 1.63 | 1.31 |
| `lua.objects` | 1.12 | 1.05 |

On the M4 (nine runs, medians), new time relative to the jump through a table alone, and relative to `native`:

| | JIT | of `native` | Native AOT | of `native` |
|---|---:|---:|---:|---:|
| `lua.calls` | 0.827 | 1.41 | 0.846 | 1.34 |
| `lua.loops` | 0.873 | 1.04 | 1.015 | 1.04 |
| `lua.sort` | 0.978 | 1.05 | 0.997 | 1.03 |
| `lua.strings` | 0.978 | 1.19 | 0.982 | 1.15 |
| `lua.nbody` | 0.672 | 1.20 | 0.736 | 1.16 |
| `lua.objects` | 0.973 | 1.29 | 0.971 | 1.14 |
| Geometric mean | 0.876 | 1.19 | 0.919 | 1.14 |

LZ4, Zstandard, and libwebp take as long as before (0.994 to 1.000 in the mean of each).

QuickJS's `JS_CallInternal` is also such a function. It exceeds every limit of the JIT and was never optimized, because
functions with a variable-size frame were not split into several methods
([A function as several methods](design/compiler-codegen.md#a-function-as-several-methods)). Times on the Xeon relative
to `native` (minimum of three runs), before and after the three changes of this section. `musl` and Native AOT are
host-addressed, except in the columns marked isolated:

| | `native` | WASI before | WASI | `node` | `musl`, isolated before | `musl`, isolated | `musl` before | `musl` | Native AOT before | Native AOT |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `quickjs.calls` | 3.1 ms | 34.4 | 1.53 | 1.42 | 37.0 | 2.34 | 13.9 | 1.41 | 25.0 | 1.55 |
| `quickjs.loops` | 5.2 ms | 14.7 | 1.52 | 1.57 | 16.0 | 2.75 | 14.3 | 1.53 | 26.3 | 1.77 |
| `quickjs.sort` | 3.0 ms | 16.4 | 1.38 | 1.35 | 18.8 | 2.04 | 6.5 | 1.28 | 11.5 | 1.32 |
| `quickjs.strings` | 7.2 ms | 1.32 | 1.03 | 1.38 | 2.88 | 2.51 | 2.00 | 1.79 | 2.21 | 1.71 |
| `quickjs.arrays` | 2.5 ms | 9.55 | 1.44 | 1.39 | 10.6 | 2.76 | 9.28 | 1.45 | 17.0 | 1.42 |
| `quickjs.objects` | 1.9 ms | 10.2 | 1.23 | 1.36 | 11.9 | 2.47 | 5.74 | 1.67 | 9.72 | 1.79 |
| Geometric mean | | 10.1 | 1.34 | 1.41 | 12.6 | 2.46 | 7.19 | 1.51 | 11.8 | 1.58 |

A QuickJS value is 8 bytes on a 32-bit machine such as WASI and 16 bytes on a 64-bit one, so the WASI programs copy
less.

The state that the interpreter carries from one instruction to the next was still in memory, because it is needed after
calls. It is now held in registers
([The registers of an interpreter's loop](design/compiler-codegen.md#the-registers-of-an-interpreters-loop)). The table
shows host-addressed programs: instructions on Arm64 relative to `native`, with the JIT, and new time relative to the
old (medians of nine runs on the M4 and of six pairs on the Xeon):

| | Instructions before | Instructions | M4, JIT | M4, Native AOT | Xeon, JIT | Xeon, Native AOT |
|---|---:|---:|---:|---:|---:|---:|
| `quickjs.calls` | 2.15 | 1.51 | 0.775 | 0.569 | 0.908 | 0.662 |
| `quickjs.loops` | 2.04 | 1.52 | 0.611 | 0.402 | 0.867 | 0.986 |
| `quickjs.sort` | 1.67 | 1.51 | 0.961 | 0.993 | 0.935 | 1.038 |
| `quickjs.strings` | 0.81 | 0.80 | 0.991 | 0.987 | 1.004 | 0.998 |
| `quickjs.arrays` | 1.88 | 1.50 | 0.679 | 0.498 | 0.883 | 0.930 |
| `quickjs.objects` | 1.38 | 1.17 | 0.938 | 0.735 | 0.935 | 1.024 |
| Geometric mean | | | 0.812 | 0.659 | 0.921 | 0.929 |

Keeping loop-invariant values in registers as well was also tried: 0.795 and 0.648 on the M4, but 1.015 on the Xeon
under the JIT, whose processor has fewer registers. It was not adopted.

### Sound

Opus was the first program here with many saturating sums and ordered floating-point sums, and each of those was a
runtime call. They are now computed inline, as are vector divisions ([Values](design/compiler-codegen.md#values) and
[Vectors](design/compiler-codegen.md#vectors)). Instructions on Arm64 in the program's own functions, relative to
`native`, host-addressed under the JIT:

| | Before | Now |
|---|---:|---:|
| `opus.music.encode` | 1.60 | 1.35 |
| `opus.music.decode` | 1.54 | 1.43 |
| `opus.speech.encode` | 1.80 | 1.37 |
| `opus.speech.decode` | 1.75 | 1.36 |

Times on the Xeon with .NET 11.0.1 (minimum of three runs, relative to `native`), where `musl` takes 0.88, 1.00, 0.85,
and 0.94 of its previous time. Here and in the next table, `musl` and Native AOT are host-addressed:

| | `native` | WASI | `node` | `musl` | Native AOT, x86-64-v3 |
|---|---:|---:|---:|---:|---:|
| `opus.music.encode` | 12.1 ms | 1.32 | 1.25 | 1.03 | 1.06 |
| `opus.music.decode` | 3.4 ms | 1.29 | 1.27 | 1.06 | 1.23 |
| `opus.speech.encode` | 32.5 ms | 1.63 | 1.42 | 1.14 | 1.17 |
| `opus.speech.decode` | 2.3 ms | 1.69 | 1.77 | 1.13 | 1.37 |

On the M4 (.NET 11.0.0, nine runs): new time relative to the old (medians), and the minimum time relative to `native`
before and after. The JIT's comparison with `native` uses .NET's default settings:

| | `native` | JIT | of `native` | Native AOT | of `native` |
|---|---:|---:|---:|---:|---:|
| `opus.music.encode` | 7.43 ms | 0.887 | 1.53 to 1.44 | 0.872 | 1.33 to 1.18 |
| `opus.music.decode` | 1.85 ms | 1.004 | 1.94 to 1.94 | 0.990 | 1.16 to 1.18 |
| `opus.speech.encode` | 20.85 ms | 0.808 | 1.49 to 1.27 | 0.806 | 1.52 to 1.24 |
| `opus.speech.decode` | 1.29 ms | 0.910 | 1.26 to 1.18 | 0.888 | 1.24 to 1.16 |
| Geometric mean | | 0.900 | 1.54 to 1.43 | 0.887 | 1.31 to 1.19 |

**Processors without FMA.** Native AOT compiles for any x64 processor by default, unless told otherwise
(`-p:IlcInstructionSet=x86-64-v3`). Without FMA there is no instruction for `vfmaq_f32` and `vfmaq_f64` of `arm_neon.h`,
which round once. Each was a call of the C library's `fmaf` or `fma` per element: `opus.music.encode` took 4.6 times
native time. The runtime and the compiler now avoid most of these calls
([Other operations](design/compiler-codegen.md#other-operations)) and shift 16-bit elements by multiplying. The table
shows the affected paths as Native AOT on a cloud machine (a Xeon, .NET 11.0.1, minimum of three runs). The columns
after "Before" are relative to it. FLAC 1.5.0 (`flac`) and libjpeg-turbo 3.0.1 (`jpeg`) are not among the script's
programs:

| | Before | After | x86-64-v3 | JIT |
|---|---:|---:|---:|---:|
| `flac.encode.5` | 36.1 ms | 0.20 | 0.15 | 0.15 |
| `flac.encode.8` | 140.9 ms | 0.19 | 0.13 | 0.13 |
| `opus.music.encode` | 58.4 ms | 0.43 | 0.23 | 0.25 |
| `opus.music.decode` | 5.0 ms | 0.90 | 0.86 | 0.89 |
| `opus.speech.encode` | 52.4 ms | 0.89 | 0.81 | 0.78 |
| `jpeg.encode` | 4.9 ms | 0.77 | 0.72 | 0.59 |
| `jpeg.pencode` | 10.4 ms | 0.91 | 0.88 | 0.81 |
| `jpeg.aencode` | 8.6 ms | 0.88 | 0.95 | 0.82 |

Over 49 paths of eight programs the mean is 0.91, and 0.88 with `x86-64-v3`. The JIT's additional gain comes from
AVX-512, which this machine has: with `DOTNET_EnableAVX512=0` it takes as long as Native AOT.

Opus's encoded music differs in its bytes between AArch64 and the other targets, because its `arm_neon.h` functions add
the products of two rows in a different order than the C ones. Encoded speech is the same everywhere. Opus is compiled
with `-ffp-contract=off`; otherwise clang fuses a product and a sum where the processor supports it.

### Where a large function is divided

Three interpreters exceed the JIT's limits and are compiled as several methods: SQLite's `sqlite3VdbeExec`, PCRE2's
`match`, and QuickJS's `JS_CallInternal`. Size alone used to decide which blocks became a method, and SQLite's loop made
34.2 million calls to one for 75.1 million bytecode instructions. Now the estimated execution frequency of a block
decides, and the methods pass less state to each other
([A function as several methods](design/compiler-codegen.md#a-function-as-several-methods)): 17.8 million calls. New
relative to old, host-addressed under the JIT (instructions on Arm64; time as the median of nine runs on the M4 and of
six pairs on the Xeon):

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

In `pcre2.words` the block to which each attempt to match the pattern returns became a separate method, which is called
every time. An estimate from the function alone cannot detect that. PCRE2 is not one of the script's programs: it is
version 10.44, `pcre2_match` with four patterns over the first MB of the input.

### Threads and locks

[Threads](design/linux-syscalls.md#threads) that a C program starts, on a 4-core Xeon at 2.1 GHz, against native C with
glibc:

| | Rilica | Native |
|---|---:|---:|
| Starting and joining a thread | 200 µs | 45 µs |
| Locking and unlocking an uncontended mutex | 19 to 24 ns | 16 ns |
| Locking and unlocking a mutex that 4 threads contend for | 235 ns | 58 ns |
| Waking a thread through a condition variable and being woken by it | 15 µs | 11 µs |
| Reading a clock, on one thread | 52 ns | 27 ns |
| Reading a clock, on each of four threads | 62 ns | 30 ns |

### Compiled ahead with the counts of a run

[`rilica profile`](usage.md#native-aot-with-the-counts-of-a-run) gives Native AOT the counts of an earlier run. The
table has the time with them by the time without them, for the same assembly (medians of 9 rounds, in which the variants
took turns). The counts are of one pass over the measured paths, which is the best case. They were made on x64, and used
for both processors.

The assemblies were compiled with `--address-model host --whole-functions --widest-vector 128`, and published for the
instruction set that Native AOT takes by default. These programs are not the script's: Zstandard 1.6.0, Brotli 1.1.0,
liblzma of xz 5.6.4, and Lua 5.4.7, each called once over a whole block of memory. Zstandard's block is 16 MiB of the
Silesia corpus (4 MiB at level 19). Brotli and xz take the first 2 MiB of [the script's input](#the-programs) (Brotli's
level 11 takes 256 KiB).

| Program | Ryzen 7 255 (x64, .NET 11.0.1) | Apple M4 (.NET 11.0.0) |
|---|---|---|
| Zstandard, compression at levels 1, 3, 9, and 19 | 0.95 (0.91 to 0.98) | 0.99 (0.97 to 1.00) |
| Zstandard, decompression | 0.87 (0.85 to 0.90) | 0.99 (0.99 to 1.00) |
| Lua, six scripts (calls, loops, a sort, strings, tables of numbers, objects) | 0.93 (0.86 to 1.03) | 0.89 (0.80 to 1.04) |
| Brotli, levels 1, 5, 9, and 11, and decoding | 0.88 (0.76 to 1.00) | 0.98 (0.93 to 1.02) |
| xz, levels 1 and 6, decoding, CRC-32, and CRC-64 | 1.00 (0.95 to 1.06) | 1.00 (0.99 to 1.02) |

The path that loses on both is the decoding of xz (1.06 and 1.02). Against clang's machine code for the same processor,
Zstandard with the counts compresses in 1.07 to 1.20 of the time on the Ryzen and in 1.03 to 1.20 on the M4, each time
with level 9 as the slowest, and it decompresses in 1.09 to 1.10 and in 0.96 of the time.

The counted run takes two to three times as long as an ordinary one: Zstandard's paths took 22 s instead of 8 s.
`eng/bench/programs.sh` does not include these measurements.

Earlier measurements of the script's programs with profiles made by `dotnet-pgo`: zlib ran 2 to 13% fewer instructions,
SQLite 4 to 7%, and LZ4 4%. `bzip2.compress` ran 3% more, and the paths of `image` as many as without. On x64, SQLite
took about 0.9 of its time, and zlib 0.97.

## What is not measured

- **A program precompiled as one image with the runtime's libraries** (composite), and ReadyToRun with a profile.
- **A kernel with shared phi locals.** They change every function with a phi, including a kernel's, and a kernel's speed
  has not been measured again yet ([Speed](kernel.md#speed) in kernel.md describes the compiler before).
- **Instruction counts under the JIT.** Times cannot resolve a few percent. `eng/bench/count.c` counts a kernel's paths
  with the processor's counters, but is not used for these programs yet. Valgrind cannot count an assembly that the JIT
  compiles: under Valgrind the JIT gives up optimizing some methods (its listing has such a method twice, the second
  time as `MinOpts`; `handle_compress` and `BZ2_compressBlock` were examples). An assembly therefore ran twice the
  instructions of the module on Wasmtime there, which it does not on a processor. Native AOT executables can be counted
  ([The compressors and SQLite](#the-compressors-and-sqlite)).
- **Other kinds of programs**: C++, floating point, and an error in Lua (`longjmp`, a .NET exception). Every path here
  runs in memory: the cost of file access through the WASI host is not measured.
