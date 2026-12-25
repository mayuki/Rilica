# Programs other than a kernel

Rilica compiles a C program with its C library to an assembly ([design.md](design.md), The host of WASI). How fast
such an assembly is, is measured on libraries that many programs are made of, by
[eng/bench/programs.sh](../eng/bench/programs.sh): each library is compiled with a driver that times paths of it,
in several ways, and the ways are run in turns. [kernel.md](kernel.md) has what was measured of a kernel; this is
what is measured of everything else.

## The programs

| Library | Release | Paths |
|---|---|---|
| zlib | 1.3.1 | `deflate` at levels 1, 6 and 9, `inflate`, `crc32`, `adler32` |
| Zstandard | 1.5.7 | compression at levels 1, 3, 9 and 19 (four of its strategies), decompression |
| LZ4 | 1.10.0 | compression as it is by default and at level 9 (the high-compression half), decompression, in the frame format |
| bzip2 | 1.0.8 | compression in blocks of 900 kB, decompression |
| SQLite | 3.53.0 | a database in memory: rows inserted, an index built, rows looked up by key and by index, a table read through with a condition, groups and an order, a join, rows changed and deleted |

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
Zstandard 19 one). SQLite's driver makes a table of 100,000 rows of its own numbers and touches no file.

The libraries are not in the repository. The script fetches each as its release and checks the archive's SHA-256,
and what it fetched and what clang made of it stays in `artifacts/bench/programs`.

## The subjects

A subject is a way to compile the drivers and to run them:

| Subject | |
|---|---|
| `native` | The C compiled for the host by the same clang at `-O2`: what the C costs with nothing in between |
| `rilica` | Compiled for `wasm32-wasip1` to bitcode, linked with wasi-libc and compiled to an assembly by `rilica compile`, which [samples/WasiRun](../samples/WasiRun) runs on the latest .NET runtime installed |
| `wasmtime`, `node` | The same C compiled for `wasm32-wasip1` and linked to a module of WebAssembly by wasm-ld with wasi-sdk's `libc.a`, on Wasmtime or on Node.js: what a runtime of WebAssembly makes of the same program of 32 bits |
| a directory | As `rilica`, by another checkout of Rilica: a worktree of the commit before a change |

After `rilica` or a directory, an option of `rilica compile` or a variable of the runtime makes one more subject,
and `LABEL=` names it:

```sh
eng/bench/programs.sh                                   # native, rilica, and wasmtime and node where they are installed
eng/bench/programs.sh --programs zlib,zstd native rilica "lto=rilica --lto"
eng/bench/programs.sh --runs 9 before=../Rilica-before rilica
eng/bench/programs.sh rilica "nopgo=rilica DOTNET_TieredPGO=0"
```

The first subject is what the others are compared with. The script prints two tables: every subject's least and
median milliseconds for a pass of each path with the ratio of its least to the first subject's, and the geometric
means of those ratios; and the same for the first pass of each path and for the start of the driver (a run that
measures nothing). `--values FILE` keeps every run's values.

Three things about the subjects are to be known when the table is read:

- **The host's code is of 64 bits and the others' of 32.** A library may do its work in another way on each:
  Zstandard reads its bits and compares its matches eight bytes at a time on the host and four in a program of
  32 bits, and LZ4 hashes five bytes on the host for four (its compressed bytes differ, which the script says).
  The ratio to `native` has that in it, for a runtime of WebAssembly as for Rilica. There is no C library for
  `wasm64`, so the programs cannot be compiled for 64 bits here.
- **The module of WebAssembly is linked as Rilica links.** It has a stack of 1 MiB, which is Rilica's default,
  and copies and fills are instructions (`-mbulk-memory`), since Rilica makes block copies of `llvm.memcpy` as
  well. Zstandard is compiled without its file of assembly for x86-64 (`ZSTD_DISABLE_ASM`), so the host runs the
  C that the others run.
- **What the three of 32 bits made is compared.** They run the same program, so a path's number is the same for
  `rilica`, `wasmtime` and `node`, or one of them is wrong: the script says which and fails.

Node.js is run without V8's fast calls of its API (`--no-turbo-fast-api-calls`): Node.js 22 crashes in some runs
when its collector starts inside `fd_write` called that way. The drivers call WASI a few times in a pass, so
nothing of what is timed changes. Wasmtime keeps the code it compiled of a module between runs, so its start is
without that after the first.

## What was measured

Measured for Rilica `1ddbba1` on a virtual machine of four cores (an Intel Xeon at 2.1 GHz) with clang 18.1.3,
.NET 11.0.1, Wasmtime 52.0.0 and Node.js 22.24.0, seven runs of each subject in turns. The time of a pass as a
multiple of the host's own code, by the least of the runs:

| Path | `native` | `rilica` | `wasmtime` | `node` |
|---|---|---|---|---|
| `zlib.deflate.1` | 104 ms | 1.60 | 1.27 | 1.39 |
| `zlib.deflate.6` | 327 ms | 1.21 | 1.17 | 1.13 |
| `zlib.deflate.9` | 255 ms | 1.30 | 1.28 | 1.27 |
| `zlib.inflate` | 36.3 ms | 1.10 | 1.13 | 1.01 |
| `zlib.crc32` | 2.87 ms | 1.30 | 2.43 | 1.42 |
| `zlib.adler32` | 3.70 ms | 1.13 | 1.90 | 1.04 |
| `zstd.compress.1` | 26.7 ms | 1.34 | 1.38 | 1.32 |
| `zstd.compress.3` | 47.9 ms | 1.36 | 1.28 | 1.27 |
| `zstd.compress.9` | 164 ms | 2.66 | 2.28 | 2.38 |
| `zstd.compress.19` | 210 ms | 1.23 | 1.33 | 1.25 |
| `zstd.decompress` | 9.60 ms | 1.50 | 1.51 | 1.70 |
| `lz4.compress` | 23.9 ms | 1.40 | 1.13 | 1.20 |
| `lz4.compress.9` | 312 ms | 1.28 | 1.24 | 1.24 |
| `lz4.decompress` | 7.43 ms | 0.87 | 0.98 | 0.97 |
| `bzip2.compress` | 305 ms | 1.46 | 1.17 | 1.12 |
| `bzip2.decompress` | 123 ms | 2.76 | 1.12 | 1.05 |
| `sqlite.insert` | 54.5 ms | 2.28 | 1.99 | 1.81 |
| `sqlite.index` | 59.2 ms | 1.32 | 1.81 | 1.27 |
| `sqlite.lookup` | 180 ms | 1.54 | 1.42 | 1.34 |
| `sqlite.scan` | 18.3 ms | 1.99 | 1.48 | 1.52 |
| `sqlite.group` | 190 ms | 1.36 | 1.29 | 1.37 |
| `sqlite.join` | 50.3 ms | 1.44 | 1.39 | 1.26 |
| `sqlite.change` | 66.6 ms | 1.50 | 1.46 | 1.27 |
| Geometric mean | | 1.46 | 1.41 | 1.30 |
| of the medians | | 1.49 | 1.44 | 1.36 |

By library, the geometric means are 1.26, 1.47 and 1.20 for zlib (`rilica`, `wasmtime`, `node`), 1.55, 1.52 and
1.53 for Zstandard, 1.16, 1.11 and 1.13 for LZ4, 2.01, 1.14 and 1.08 for bzip2, and 1.60, 1.53 and 1.39 for
SQLite. So:

- **All five compile and run as they are.** Nothing of the compiler was changed for them, and every path made
  what it made on Wasmtime and on Node.js, in every run.
- **An assembly is as fast as the same program on a runtime of WebAssembly**: 1.46 times the host's own code,
  where Wasmtime has 1.41 and Node.js 1.30; a path takes 1.03 times what it takes on Wasmtime and 1.12 times
  what it takes on Node.js (geometric means). It is the fastest of the three in `crc32` (1.30 for 2.43 and
  1.42) and in LZ4's decompression, which is copies for the most part and takes about what the host's own code
  takes (0.87 by the least of the seven runs).
- **What is slower in all three is the program itself**, of 32 bits and with another C library than the host's.
  Zstandard at level 9 takes 2.3 to 2.7 times the host's and its decompression 1.5 to 1.7, and SQLite's inserts
  1.8 to 2.3, whatever runs them.
- **Two functions are past what the JIT optimizes**, and those are where an assembly is slower than both
  runtimes. The JIT compiles a method without optimizing it when the method is past one of its limits (60,000
  bytes of CIL, 20,000 instructions, 2,000 blocks, 2,000 locals, 8,000 uses of locals), at every tier.
  `BZ2_decompress`, which is all of bzip2's decoding in one function, is 105,029 bytes of CIL here (33,427
  instructions, 2,086 locals): `bzip2.decompress` is 2.76 for 1.12 and 1.05. `sqlite3VdbeExec`, the loop that
  runs SQLite's bytecode, is 78,418 bytes (43,750 instructions, 3,269 blocks): every path of SQLite goes
  through it, and those that do little else are `sqlite.scan` (1.99 for 1.48 and 1.52) and `sqlite.insert`
  (2.28 for 1.99 and 1.81). No other function of the five is past a limit (the next are 29,032 bytes in SQLite
  and 27,987 in bzip2), and none of a kernel is ([kernel.md](kernel.md), What was measured).
- **Not looked into**: `zlib.deflate.1` (1.60 for 1.27 and 1.39), `lz4.compress` (1.40 for 1.13 and 1.20) and
  `bzip2.compress` (1.46 for 1.17 and 1.12) are slower than on both runtimes with every function optimized.

**The first pass and the start.** The first pass of a path has in it what compiled the code, and the code as it
was first compiled. At the median of the runs it takes 2.6 times the host's in an assembly (the geometric mean
over the paths; 1.3 to 10.7), and 1.5 times on Wasmtime, which compiles the module before it starts it, and on
Node.js. A driver that reads the input and measures nothing ends after 70 ms as an assembly, 7 ms compiled for
the host, 15 ms on Wasmtime (with the code it kept from the run before) and 55 ms on Node.js.

**Other ways to compile and to run an assembly** were five runs of four subjects, against `rilica` as it is by
default: with `--lto` a pass takes 1.01 times as long at the geometric mean, without the JIT's profile
(`DOTNET_TieredPGO=0`) 1.00 times and without its tiers (`DOTNET_TieredCompilation=0`) 0.99 times, which is
nothing on this machine, where single paths were a tenth apart either way. `bzip2.decompress` is the same in all
four (0.96 to 0.99): no tier optimizes its function. The first passes take 0.88 of their time without the profile
and 0.80 without the tiers, where the code is optimized when it is first compiled, and a start is 100 ms for
65 ms then.

**How far the numbers go.** The machine is a virtual one, and a path takes one of two times on it for seconds at
a stretch, in every subject (Zstandard's decompression 10 or 15 ms compiled for the host). The least of seven
runs is mostly of the faster, and the medians are a tenth to a third above the least. The table tells 1.2 from
1.5; it does not tell 1.30 from 1.35, and a change of the compiler of a few percent is to be measured on a quiet
machine with more runs.

## What is left

- **The functions past the JIT's limits.** A function of C that is very large is compiled to a method that the
  JIT does not optimize. What would bring one under the limits (fewer locals and shorter CIL for what a phi
  copies, as `BZ2_decompress` needs; a function compiled as several methods, as `sqlite3VdbeExec` would need) is
  not designed.
- **Assemblies compiled ahead.** A program's assembly precompiled by crossgen2, or linked into a Native AOT
  executable, is not a subject yet; a kernel is measured both ways ([kernel.md](kernel.md), Speed). The JIT
  applies its limits only where it compiles while the program runs (`!IsAot()` in its `compSetOptimizationLevel`),
  so the two functions above would be optimized there.
- **Instructions counted.** The times do not tell a few percent. `eng/bench/count.c` counts a kernel's paths by
  the processor's counters, and is not used for these programs yet.
- **Other kinds of program**: C++, floating point, and an interpreter (Lua needs `longjmp`, which is not
  compiled). Every path here is in memory: what a file costs through the host of WASI is not measured.
