<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Native AOT and clang on the same x86-64 host

The [program benchmark](programs-benchmark.md) took **1.32 times as long under Native AOT** as the C built
directly for Linux by clang, across 23 paths. The range was 1.07 for zlib inflate to 1.92 for Zstandard
compression at level 9. The warmed JIT took 1.29 times as long. The main benefit of publishing ahead was in
the first pass, where the ratios were 1.28 for AOT and 2.25 for the JIT.

The largest improvement in the follow-up experiments came from
[preserving LLVM prefetch hints](#zstandard-level-9-and-prefetch). This reduced time by 19% for AOT and
20% for the JIT on Zstandard level 9. A different option,
[`--whole-functions`](#sqlite-with-the-interpreter-in-one-method), saved 5.9% on SQLite under AOT.

The current compiler [preserves data prefetch hints](design/compiler-memory-and-calls.md#memory) automatically. To use this
optimization, recompile the original bitcode and use the matching version of `Rilica.Runtime`. The
baseline tables below predate this change. The [measurements after integration](#measurements-after-integration)
use the compiler in the repository.

## What was compared

Both executables contain x86-64 machine code. The two builds make different decisions well before the
last compiler sees them.

- **Host** uses clang 19.1.7 at `-O2` targeting x86-64 Linux with 64-bit pointers and `size_t`, and glibc.
- **AOT** uses the same clang at `-O2 -emit-llvm --target=wasm32-wasip1`. Rilica links the bitcode with
  wasi-libc and generates CIL. [The AOT project](../eng/bench/programs/aot/Aot.csproj) publishes it with
  its host for Linux x64 with `OptimizationPreference=Speed`. The C code still uses 32-bit offsets into
  linear memory and a 32-bit `size_t`. There is no WebAssembly interpreter or JIT in this path.
- **JIT** uses Rilica and the same bitcode, run by [WasiRun](../eng/bench/programs/wasi-run) under .NET with default tiering.

The machine was a Linux VM on an Intel Xeon Platinum 8573C with a two-CPU quota, .NET SDK 11.0.101 and
runtime 11.0.1. The baseline is `88422c7`, including the
[packed subtraction change](programs-benchmark.md#packed-subtraction-and-jit-timing). Zstandard's standalone
assembly was disabled on both builds. Its C code can still select intrinsics using target macros.
The command below is for that baseline. On the current benchmark script, replace `aot` with
`"aot --whole-functions=false"` to reproduce the original function splitting.

```sh
eng/bench/programs.sh --runs 3 --warm-up 600 --time 300 --passes 3 \
  --values values.txt native aot rilica
```

## Time per pass

The drivers, inputs and library versions are listed in [The programs](programs-benchmark.md#the-programs).
The order of the three builds rotated between runs. Each path warmed up for at least 600 ms and three
passes including the first. Each timed sample covered at least 300 ms and three passes. The table uses the
median of the three reported medians in milliseconds. Ratios divide times before rounding. Each path has
equal weight in the geometric mean. Using the fastest passes instead gave 1.32 for AOT and 1.28 for the JIT.
These short runs on a shared VM leave uncertainty in small differences.

| Path | Host (ms) | AOT (ms) | JIT (ms) | AOT / host | JIT / host |
|---|---:|---:|---:|---:|---:|
| `zlib.deflate.9` | 263.45 | 325.43 | 323.56 | 1.24 | 1.23 |
| `zlib.deflate.1` | 109.69 | 132.62 | 135.95 | 1.21 | 1.24 |
| `zlib.deflate.6` | 310.86 | 372.11 | 373.31 | 1.20 | 1.20 |
| `zlib.inflate` | 34.34 | 36.60 | 35.90 | 1.07 | 1.05 |
| `zlib.crc32` | 2.25 | 3.28 | 3.28 | 1.46 | 1.46 |
| `zlib.adler32` | 3.56 | 3.81 | 3.82 | 1.07 | 1.07 |
| `zstd.compress.19` | 176.03 | 231.39 | 232.94 | 1.31 | 1.32 |
| `zstd.compress.1` | 25.75 | 38.24 | 35.47 | 1.48 | 1.38 |
| `zstd.compress.9` | 141.06 | 270.63 | 262.33 | 1.92 | 1.86 |
| `zstd.compress.3` | 38.35 | 56.42 | 53.15 | 1.47 | 1.39 |
| `zstd.decompress` | 8.43 | 12.91 | 12.82 | 1.53 | 1.52 |
| `lz4.compress.9` | 306.89 | 399.76 | 380.74 | 1.30 | 1.24 |
| `lz4.compress` | 22.89 | 31.31 | 30.05 | 1.37 | 1.31 |
| `lz4.decompress` | 6.38 | 6.82 | 6.70 | 1.07 | 1.05 |
| `bzip2.compress` | 271.65 | 334.55 | 402.15 | 1.23 | 1.48 |
| `bzip2.decompress` | 102.85 | 124.18 | 119.93 | 1.21 | 1.17 |
| `sqlite.insert` | 51.05 | 88.14 | 85.43 | 1.73 | 1.67 |
| `sqlite.index` | 46.69 | 58.07 | 58.89 | 1.24 | 1.26 |
| `sqlite.lookup` | 166.90 | 191.03 | 184.06 | 1.14 | 1.10 |
| `sqlite.scan` | 19.11 | 27.97 | 25.24 | 1.46 | 1.32 |
| `sqlite.group` | 164.95 | 204.41 | 186.15 | 1.24 | 1.13 |
| `sqlite.join` | 40.86 | 51.57 | 49.65 | 1.26 | 1.22 |
| `sqlite.change` | 60.26 | 81.83 | 77.72 | 1.36 | 1.29 |
| Geometric mean | | | | **1.32** | **1.29** |

All 23 output checks agreed between the AOT and JIT runs. The host agreed on 22. The default LZ4
compressor hashes five bytes on x64 and four on wasm32. Its compressed bytes differed and the decompression
checks agreed. Excluding that compressor gives 1.31 for AOT and 1.29 for the JIT.

The first pass is the first invocation of each path in a driver. Earlier paths can have warmed shared code.
A separate launch that reads the input and exits without a benchmark took 7.19–8.53 ms for the four host
compressors, 10.81–13.37 ms for AOT and 51.75–64.37 ms for the JIT. SQLite uses no input file and took
1.81, 5.18 and 67.97 ms respectively. These launch times are separate from the table.

## What the binaries contain

For clang, read the function address and size with `nm -nS` on the executable. For AOT use the companion
`run.dbg` for the addresses, then disassemble **the published executable** at those addresses. The following
commands use GNU binutils from the repository root on Linux after the benchmark.

```bash
build=artifacts/bench/programs/build
host=$build/native/zlib/zlib
aot=$build/aot/aot/zlib/run
objdump -d -Mintel --disassemble=fill_window "$host"
read -r address size < <(nm -nS "$aot.dbg" | awk '$4=="zlib_Bench_F0__fill_window" {print "0x"$1,"0x"$2}')
objdump -d -Mintel --start-address="$address" --stop-address="$((address + size))" "$aot"
```

The table counts bytes in the named function and the instructions in that address range. For
`sqlite3VdbeExec` it includes the AOT entry and all 37 numbered parts. Other callees are excluded.
Inlining, function splitting and alignment affect these **static** counts. Execution frequencies and
cycles would require additional measurements.

| Function | Host bytes | AOT bytes | Host instructions | AOT instructions |
|---|---:|---:|---:|---:|
| `fill_window` | 1,077 | 1,227 | 270 | 337 |
| `crc32_z` | 2,240 | 1,600 | 603 | 395 |
| `ZSTD_RowFindBestMatch_noDict_5_4` | 1,536 | 1,893 | 410 | 518 |
| `LZ4_compress_fast_continue` | 13,923 | 17,455 | 3,462 | 4,499 |
| `BZ2_blockSort` | 5,620 | 6,752 | 1,271 | 1,730 |
| `sqlite3VdbeExec` | 45,574 | 84,457 | 10,413 | 21,478 |

### zlib sliding the hash table

One loop inside `fill_window`, in Intel syntax with local labels, shows why the same SIMD instruction
can still give different throughput. Clang updates eight 16-bit entries per iteration.

```asm
host_loop:
    movdqu  xmm2, [rdi+r11*2-0x10]
    psubusw xmm2, xmm1
    movdqu  [rdi+r11*2-0x10], xmm2
    add     r11, -8
    cmp     r10, r11
    jne     host_loop
```

AOT updates four per iteration. The write to `r8d` zero-extends the 32-bit offset and the next instruction
adds the base of linear memory. To update eight entries, this loop runs twice, executing 16 instructions
against six for the host loop. This comparison applies only to this loop.

```asm
aot_loop:
    add     eax, -8
    mov     r8d, eax
    add     r8, rbx
    movq    xmm3, [r8]
    psubusw xmm3, xmm0
    movq    [r8], xmm3
    add     edx, -4
    jne     aot_loop
```

## Isolating individual choices

These are separate comparisons, each with rotating build order and the same warm-up and timing options.
The probes used temporary copies of the sources or a compiler flag. Each comparison kept the C pointer
width of each build unchanged. All times are milliseconds per pass.

### Word width in Zstandard and zlib

Four runs of each of four variants changed only the following choices, with the same output checks.
For Zstandard, the comparison loop in `ZSTD_count` used 32-bit or 64-bit loads, XOR and trailing-zero
counts with the corresponding tail. For zlib, `crc32.c` used its own `Z_TESTW=4` or `Z_TESTW=8` option
with the default five braids. The regular host uses eight-byte words and regular AOT uses four.

| Path | Host 8 | Host 4 | AOT 4 | AOT 8 |
|---|---:|---:|---:|---:|
| `zstd.compress.19` | 175.20 | 184.75 | 229.37 | 225.71 |
| `zstd.compress.1` | 25.66 | 27.01 | 38.05 | 38.10 |
| `zstd.compress.9` | 140.32 | 150.07 | 270.96 | 266.83 |
| `zstd.compress.3` | 38.40 | 40.20 | 56.19 | 56.38 |
| `zlib.crc32` | 2.31 | 2.65 | 3.32 | 3.21 |

Widening the comparison alone reduced AOT time by 0.7% across the four Zstandard levels, within the
variation of these runs. The CRC time fell by 3.2%. With eight-byte words in both builds, AOT still
took 1.90 times as long at Zstandard level 9 and 1.39 times as long in CRC. The smaller AOT function
body in `crc32_z` is a useful example of why code size alone is a poor predictor of speed.

### SQLite with the interpreter in one method

One existing option can close some of the gap for AOT. A separate three-run comparison of all seven
SQLite paths compared the default with leaving functions whole during CIL generation.
The program benchmark can repeat this comparison.

```sh
eng/bench/programs.sh --programs sqlite --runs 3 --warm-up 600 --time 300 --passes 3 \
  native "split=aot --whole-functions=false" aot
```

| Path | Host | AOT | AOT whole | Whole / AOT |
|---|---:|---:|---:|---:|
| `sqlite.insert` | 51.19 | 91.23 | 86.52 | 0.95 |
| `sqlite.index` | 46.52 | 58.37 | 59.51 | 1.02 |
| `sqlite.lookup` | 156.07 | 192.91 | 190.32 | 0.99 |
| `sqlite.scan` | 18.32 | 28.04 | 23.65 | 0.84 |
| `sqlite.group` | 153.37 | 194.81 | 183.46 | 0.94 |
| `sqlite.join` | 40.51 | 51.41 | 48.28 | 0.94 |
| `sqlite.change` | 60.13 | 81.97 | 75.42 | 0.92 |

The machine code for `sqlite3VdbeExec` went from 84,457 bytes in 38 symbols to 80,223 bytes in one.
The geometric mean of the AOT / host ratios fell from 1.375 to 1.294. Time fell by 5.9% overall and
15.7% for the scan. Index creation took 2% longer. The default splitting addresses JIT limits, so this
experiment supports using the option specifically when publishing ahead.

### Zstandard level 9 and byte comparisons

This level uses the row match finder. In `ZSTD_RowFindBestMatch_noDict_5_4`, clang on the host emits
`pcmpeqb` and `pmovmskb` to compare 16 candidate tags and collect one bit per byte. The wasm32 C build
takes the integer path of `ZSTD_row_getMatchMask`. AOT emits four groups of shifts and arithmetic with
constants such as `0x80808080` and `0x204081`. This is a different operation from measuring the length
of a match in `ZSTD_count`.

A five-run comparison changed only the choice of the tag comparison in `zstd_lazy.c`. The host variants
disabled the two SSE2 branches in that file and used `U32` with `MEM_read32` or `U64` with `MEM_read64`
in the integer mask calculation. The AOT variant used the latter. All five produced the same output hash.

| Host SSE2 | Host integer 8 | Host integer 4 | AOT integer 4 | AOT integer 8 |
|---:|---:|---:|---:|---:|
| 142.02 | 149.51 | 154.58 | 271.87 | 268.52 |

The AOT / host ratio fell from 1.91 to 1.76 when both used the four-byte comparison. A separate three-run
probe imported a C# `Vector128<byte>` comparison into the AOT program. It produced `pcmpeqb` and
`pmovmskb` but retained a call to `LinearMemory.GetSpan` to check the row. The probe took 286.44 ms
against 276.89 ms for the unmodified AOT build. This measured the checked helper as a whole. It leaves
open how a direct lowering without the extra call would perform.

### Zstandard level 9 and prefetch

A larger difference was visible in the same function. Clang emitted 13 static `prefetcht0` instructions.
The wasm32 bitcode also requests prefetching. In `zstd_lazy.bc` the calls look like this.

```llvm
tail call void @llvm.prefetch.p0(ptr %115, i32 0, i32 3, i32 1)
```

At the baseline, [FunctionCompiler.Intrinsics.cs](../src/Rilica.Compiler/FunctionCompiler.Intrinsics.cs)
included `llvm.prefetch.` among the ignored intrinsics. The published function contained zero prefetch instructions.
To test this in both directions, one host build defined Zstandard's `NO_PREFETCH` for all its C files.
A separate experimental build of Rilica kept data prefetch hints. It translated the guest address with
`EmitAddress` and passed it and the constant locality to an inlinable runtime helper. With SSE available,
localities 0 through 3 selected `Sse.PrefetchNonTemporal`, `Prefetch2`, `Prefetch1` and `Prefetch0`
respectively. Other targets ignored the hint. The helper does no ordinary load. The AOT function then
contained nine `prefetcht0` instructions. Neither the compiler nor the C source in the main comparison
includes these experimental changes.

Six runs of each build rotated through the six positions. All 36 output checks were `244a1795b744de78`.
The ranges below are the lowest and highest of the six reported medians.

| Build | Median (ms) | Range (ms) | Relative to host |
|---|---:|---:|---:|
| Host | 150.41 | 142.04–172.31 | 1.00 |
| Host with `NO_PREFETCH` | 191.49 | 187.92–200.60 | 1.27 |
| AOT | 279.25 | 270.86–296.70 | 1.86 |
| AOT with prefetch | 225.52 | 223.40–232.40 | 1.50 |
| JIT | 278.45 | 263.05–303.20 | 1.85 |
| JIT with prefetch | 223.30 | 213.89–227.45 | 1.48 |

The hint reduced time by **19.2% under AOT** and **19.8% under the JIT**. Removing it from the host
increased time by 27.3%. The AOT change recovered about 42% of the gap in milliseconds within this
experiment. Code layout and register allocation can also change when hints are added or removed.
The remaining cost includes differences in the C target, memory model, libraries and code generation.

A separate four-run comparison repeated all five paths in the usual driver order. The large effect
recurred at level 9. The other AOT timings moved by at most 2.2%. Across all five paths, the prototype
reduced time by 5.4% for AOT and 6.6% for the JIT at the geometric mean.

| Path | AOT | AOT with prefetch | JIT | JIT with prefetch |
|---|---:|---:|---:|---:|
| `zstd.compress.19` | 237.91 | 239.30 | 242.50 | 241.23 |
| `zstd.compress.1` | 38.83 | 38.00 | 36.58 | 36.41 |
| `zstd.compress.9` | 286.02 | 223.20 | 277.14 | 218.49 |
| `zstd.compress.3` | 57.08 | 56.91 | 56.74 | 53.37 |
| `zstd.decompress` | 12.98 | 12.88 | 13.39 | 12.95 |

The isolated prototype passed all 686 tests in `Rilica.Compiler.Tests` on this x64 machine. Four new cases
checked that the compiler emitted the helper for each locality and that a hint could use an unaligned
address or the last 32-bit offset without an ordinary memory access. The experiment has no measured
result on other processor architectures. It does not establish the best prefetch strategy for other inputs.

### Comparing the prototype with Wasmtime and Node.js

A final five-run comparison selected `zstd.compress.9` alone, rotating all five builds. Wasmtime 52.0.0
and Node.js 24.22.3 ran the same wasm32 module built by the benchmark. The .NET builds here both used
the experimental compiler. Every output check agreed.

| Host | AOT with prefetch | JIT with prefetch | Wasmtime | Node.js |
|---:|---:|---:|---:|---:|
| 143.93 | 230.13 | 218.87 | 269.08 | 262.96 |

On this input the prototype AOT build took 14.5% less time than Wasmtime and 12.5% less than Node.js.
It still took 1.60 times the host time. The warmed JIT took 18.7% less than Wasmtime and 16.8% less
than Node.js. These results apply to this path only. Use the six-build comparison above for the effect
of the prefetch change, since absolute times varied between runs.

## Measurements after integration

On the same machine, four runs per build rotated the order of the drivers. They used the same input,
600 ms warm-up, 300 ms timed interval and three-pass minimum. Each cell is the median of four run
medians in milliseconds. Every output check matched.

### Prefetch

For Zstandard, the baseline was `88422c7` and the new compiler was `50562a3`. Both used default JIT
settings. No function in this driver needed splitting. In the Native AOT executable, the number of
`prefetcht0` instructions in `ZSTD_RowFindBestMatch_noDict_5_4` went from zero to nine.

| Path | AOT before | AOT after | JIT before | JIT after |
|---|---:|---:|---:|---:|
| `zstd.compress.19` | 237.09 | 239.32 | 239.03 | 238.56 |
| `zstd.compress.1` | 40.22 | 39.25 | 36.21 | 36.43 |
| `zstd.compress.9` | 287.94 | 233.13 | 274.19 | 222.19 |
| `zstd.compress.3` | 58.48 | 59.98 | 55.14 | 54.33 |
| `zstd.decompress` | 13.32 | 13.45 | 13.06 | 13.20 |

At level 9 time fell by 19% in both builds. Across the five paths the geometric mean of time ratios
fell by 3.8% for AOT and 4.1% for the JIT. The other changes were within 2.6% either way.

Separate disassembly runs with tiering disabled showed nine `prefetcht0` instructions in the same
function on both .NET 10.0.16 and 11.0.1. These runs were only for inspecting the generated code.

### Whole functions under Native AOT

With the integrated compiler, the two Native AOT builds differed only in the setting of
`--whole-functions`. The default benchmark build kept `sqlite3VdbeExec` in one method. With
`--whole-functions=false` its entry had 37 additional parts. In this comparison the JIT build still
produced byte-for-byte identical CIL to the baseline for SQLite.

| Path | Split (ms) | Whole (ms) |
|---|---:|---:|
| `sqlite.insert` | 90.21 | 85.27 |
| `sqlite.index` | 60.17 | 58.22 |
| `sqlite.lookup` | 197.71 | 194.19 |
| `sqlite.scan` | 28.76 | 24.25 |
| `sqlite.group` | 203.27 | 193.12 |
| `sqlite.join` | 53.04 | 50.64 |
| `sqlite.change` | 82.93 | 77.55 |

The geometric mean time ratio was 0.939, a 6.1% reduction across these seven paths. The scan took
15.7% less time. To compare the same builds with the current benchmark, run

```sh
eng/bench/programs.sh --programs sqlite --runs 4 --warm-up 600 --time 300 --passes 3 \
  --values sqlite.txt "split=aot --whole-functions=false" aot
```
