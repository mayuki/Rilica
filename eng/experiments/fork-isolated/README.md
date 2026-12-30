# Isolated fork experiment

This standalone harness compiles small AArch64 Linux programs to CIL and resumes a
child in a separate `LinearMemory`. The [technical note](../../../docs/design/fork-isolated.md)
covers the design, PostgreSQL results, costs, and limitations. The harness is outside
`Rilica.slnx`. Building the CLI or an ordinary host-addressed application does not
enable it.

## Build and check

Use Linux x86-64 with 4 KiB pages, the .NET 10 SDK (runtime 10.0.16 or later),
Clang and LLVM 19, GCC, Python 3, Bash and GNU userland tools. Make sure `clang`, `llvm-ar`,
`llvm-dis`, `llvm-as` and `llvm-link` are on PATH. Start at the repository root.

```bash
dotnet build src/Rilica.Cli -c Release -r linux-x64
eng/musl/build.sh
cd eng/experiments/fork-isolated
./verify.sh
```

Run the commands below from this directory. `setup.sh` locates the CLI and sysroot
in the checkout. Set `CLI` to the directory containing `rilica` and `S` to the sysroot
to override them. The scripts use `work/` for generated files. `./build` prepares
private copies of the compiler and syscall host and builds the harness.
`./verify.sh` also builds a runner that does not load LLVM, compares native and CIL executions, and writes
`work/report.txt`. For example, inspect the nested call trace with

```bash
FORKLAB_TRACE=1 dotnet work/runner/ForkLab.dll run work/nested-O2-default.dll token
```

To transform another small direct-call example, use the same compiler options as
the tests. The input must contain a supported path from `main` to `fork`.

```bash
(
    source ./setup.sh
    clang "${ccargs[@]}" -O2 cases/basic.c -o work/example.bc
    ./lab build "$S" work/root.bc work/example.bc work/example.dll
    ./lab run work/example.dll
)
```

## Run multithreaded guests

`./verify.sh` compares guest pthreads with native execution, including a fork
while four workers wait on a condition variable. It also checks that a busy
worker can cause a temporary `EAGAIN` and that a later fork succeeds. For an
application that never calls fork, skip the IR transformation with
`FORKLAB_PASS=none ./lab build ...`. See the `pool.bc` example in `verify.sh`.

To test an existing library, use an unpacked zstd 1.5.7 source tree.

```bash
ZSTD=/absolute/path/to/zstd-1.5.7 ./zstd.sh
```

The script builds the same portable C sources with `ZSTD_MULTITHREAD` for the
guest and native Linux. The test compresses and verifies 4 MiB twice, reusing
a three-worker pool in the parent after a fork between the two operations. The
child reads the snapshot and exits. Only the parent uses the existing pool.

## Run the PostgreSQL experiment

Use an unprivileged account, a checkout with no spaces in its path, and a writable
filesystem on which programs can run. This additionally needs GNU make, Perl,
`ld.lld`, `llvm-nm`, bzip2, and the libpq client library (`libpq.so.5`).
Use the [PostgreSQL 16.6 source release](https://ftp.postgresql.org/pub/source/v16.6/postgresql-16.6.tar.bz2).
The version is pinned for this experiment. `pgtest/prepare` verifies its SHA-256.

```bash
export PG_SOURCE=/absolute/path/to/postgresql-16.6.tar.bz2
export G="$PWD/work/pgbuild"
./pgtest/prepare
./pgtest/run
DSM=sysv ./pgtest/run
```

`G` must name a new directory for the build. Keep its value for subsequent runs.
Each run creates a new cluster. The default `DSM=posix` and `DSM=sysv` select
PostgreSQL's dynamic shared memory implementation.
Set `LLD` if the linker has a versioned name. Configure uses a temporary relocatable
musl object for cross-link probes. The final program uses Rilica's bitcode sysroot.
The build also produces a native `initdb` and matching bootstrap backend for making
a fresh cluster. No database, third-party source archive or guest DLL is required
from a previous run.

**Use only trusted input and disposable data.** The server sees the host filesystem.
The harness creates a fresh trust-authenticated cluster for the test role `forktest`,
disables TCP, and creates a private Unix socket directory in `/tmp`. It runs two
overlapping libpq sessions, checks transaction visibility and lock contention, then
shuts down and restarts the CIL server on the same cluster. It keeps the test data
and logs in a fresh subdirectory of `G` (override the parent with `PG_TMP`).
`work/evidence/` contains copies of the latest server and client logs.

## Reproduce the timing comparisons

After `./verify.sh`, point `Z` at an unpacked zlib 1.3.1 source tree. The measurement
scripts use Python 3 and its standard library.

```bash
Z=/absolute/path/to/zlib-1.3.1 ./ordinary.sh
./stock.sh
python3 compare.py
```

`work/ordinary.csv` contains timings and checksums. The first two modes use the
stock CLI. The last three use the same experimental host with different IR passes.
`python3 bench.py` separately measures snapshot and wait costs at 8, 64, 256 and
512 MiB, so allow memory for at least two 512 MiB guests. It writes `work/timings.csv`.
