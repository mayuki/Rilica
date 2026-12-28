## Repository layout
The projects are in `src` and `test` under the repository root.

- repository root
	- .gitignore
	- .github/workflows: what GitHub's machines run for a pull request (see "Tests on GitHub's machines" below)
	- Rilica.slnx
	- Directory.Build.props, Directory.Packages.props
	- THIRD-PARTY-NOTICES.md: the notices of what Rilica has of others
	- eng
		- aarch64: the script that writes the table of the AArch64 instructions from Arm's description of them (`encodings.sh`), the program that it runs, and what that description leaves out (`encodings/omitted.txt`)
		- bench: a micro-benchmark of a kernel's own work, for the guest, the script that runs it on Rulidot's host, and what counts the host's instructions for it; the script that runs Rulidot's own benchmark suite on Rulidot's kernel and on one of Rilica's in turns; and the script that times programs other than a kernel
			- rulidot: what Rulidot needs changed for that, as patches
			- programs: the drivers of the libraries that are timed as programs (zlib, Zstandard, LZ4, bzip2, SQLite), what they share, and the hosts that run them
		- executable: the project that has the .NET SDK make a file that the system starts of a program that `rilica compile --executable` wrote. It is not in Rilica.slnx, since it builds only with such a program named
		- kbuild: the tools a kernel's build runs for Rilica
		- libcxx: the script that builds LLVM's libc++ as bitcode into the musl sysroot
		- musl: the script that builds musl as bitcode for Linux on AArch64, the files that take the place of its assembly, and the list of the functions that do not work, which its headers warn of
		- rust: the linker wrapper script for rustc, which calls `rilica compile`
		- kernel: the script that builds a kernel
			- rulidot: the build of the kernels that Rulidot's host starts, and the C that goes into them for it
	- docs
	- samples
		- KernelBoot: a host that boots a compiled kernel
		- ZlibFromCSharp: a C# program that calls zlib, a library of C for Linux on AArch64, like any other library. It is not in Rilica.slnx, since it builds only after its `build.sh` has made the assembly of zlib
	- src
		- Rilica.IR: the model of LLVM IR that everything else works on
		- Rilica.Llvm: reads bitcode into that model (libLLVM)
		- Rilica.Wasm: reads objects of WebAssembly (files of assembly, a library's member that is no bitcode)
		- Rilica.AArch64: reads ELF objects for AArch64 as modules, decodes their instructions and translates them to IR (`Lifting`) when the program is linked
		- Rilica.Linker: symbols, linker scripts, layout, the data image
		- Rilica.Compiler: IR to CIL
		- Rilica.Runtime: what the generated code calls and runs in
		- Rilica.LinuxSyscalls: what a program built for Linux on AArch64 asks of its kernel (musl's system calls)
		- Rilica.Wasi: what a program built for WASI asks of its host (wasi-libc's files, clocks, arguments)
		- Rilica.Cli: the `rilica` command
	- test
		- Rilica.*.Tests
		- Rilica.TestSupport: what the tests share (clang, a compiled program, a program started as Rulidot's host starts one, a compiled library of C#)
		- Rulidot.Runtime.Double: a stand-in for the types of Rulidot.Runtime that an assembly for Rulidot's host refers to
		- Rulidot.Kernel.Modules.Double: a stand-in for the assembly that libraries of C# for a kernel are written against
		- Rilica.Compiler.Tests/Programs: the C programs of the conformance tests

## Project rules
- Keep the tree in a state where it always builds, runs and can be checked
- Keep the docs up to date so the developer can follow the progress
- .NET CLI tools must not be installed globally
- Commit messages follow the conventional commit format
- Dependencies must be licensed under MIT, Apache 2.0, BSD, ISC, MPL or be in the
  public domain
  - Exceptions may be granted for proprietary licenses such as the Windows SDK,
    or for LGPL packages that come in as a direct or transitive dependency of a
    development tool. Ask the user whenever one of those is needed
- NuGet packages are managed centrally (`Directory.Packages.props`)
- Warnings are errors, and nullable reference types are enabled

## Documentation
- When the implementation and the docs disagree, write the change back into the
  docs
- Before committing, review whether anything new needs to be specified and write
  it into the docs
- [usage.md](usage.md) covers user-facing CLI options and hosting APIs (`--executable`, `--hosted`, `ProgramOptions`,
  `ProgramNetwork`, and C# library calls), [design.md](design.md) (and its topic files under `docs/design/`) explains
  how the toolkit is built and why,
  [kernel.md](kernel.md) how a kernel is built with it and what was measured, [programs-benchmark.md](programs-benchmark.md)
  how the benchmark of programs other than a kernel is run and what it measured,
  [support-status.md](support-status.md) what is supported and what is not (a change that adds something of it, or takes
  it away, changes its row there);
  [kernel-direct-cil.md](kernel-direct-cil.md) is the study it started from

### Writing style
- **Use clear, concise, standard technical English.** Avoid roundabout, archaic, or overly literary phrasing:
  - Prefer *"an AArch64 Linux program"* over *"a program of Linux on AArch64"*.
  - Prefer *"a host-addressed program"* / *"a linear-memory program"* over *"a program with addresses of the host"* / *"a program with a memory of its own"*.
  - Prefer *"a precompiled library"* over *"a library that is compiled already"*, and *"a 128-bit value"* over *"a number of 128 bits"*.
  - Avoid filler lead-ins (*"what is left is ..."*, *"is what it was"*, unnecessary *"of its own"* or chained relative clauses).
- **Tighten wording without losing information.** Keep every technical fact, CLI option, symbol/type/method name,
  numeric measurement, edge case, caveat, and design rationale (*why* and *why not*).
- **Prefer direct sentences and scannable structure.** Use active voice, short paragraphs, bullet lists, and tables
  when comparing options or behaviors.
- **Keep headings and anchors stable.** Avoid renaming existing headings unless necessary; if a heading or file moves,
  update all cross-document links and anchors pointing to it.
- **Keep design docs modular.** Place detailed subsystem design in topic files under `docs/design/` and link to them
  from [design.md](design.md).

## Coding rules
- Practice test-driven development (always Red → Green)
  - A change of the compiler is a C program in `Programs` first: the conformance tests run each
    natively and through Rilica, for WebAssembly with pointers of 64 and of 32 bits and for Linux on
    AArch64, and compare. A program there writes `long long` for 64 bits and depends on no pointer's
    size. What the programs emit that not every host's C can build (`NAME.expected`) is recorded: the
    hosts other than Linux compare with the record, which a test on Linux compares with the native
    program. A change of such a program needs a new record, for which that test shows the values
  - After a change of the linker or the compiler, build a kernel and boot it where one is at hand
    ([kernel.md](kernel.md)): it is the largest test there is
- Code says How, tests say What, commit logs say Why, and code comments say Why not
- Always confirm that the build and the tests pass after a change
  - This may be skipped for docs-only changes
- Write code comments in English
- Keep code readable by using blank lines and comments appropriately.
- Log and trace what a run does (Microsoft.Extensions.Logging, `Activity`), so that
  a slow or failing build of a large program can be looked into

## Building and testing
```
dotnet build
dotnet test
```
The tests compile C with the host's clang (`clang` on PATH, or `RILICA_CLANG`), for the
targets `wasm64-unknown-unknown`, `wasm32-unknown-unknown` and `aarch64-unknown-linux-musl`. On Linux the libLLVM of NuGet needs `libz3.so.4`
(`apt-get install libz3-4`).

On macOS that libLLVM does not load, and Apple's clang has no target for WebAssembly. Homebrew's LLVM is both
(`brew install llvm@22`, the major version that `Directory.Packages.props` pins); it is not on PATH, so its clang is to
be named: `RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang`. Xcode or its command line tools are needed as well, for
the headers of the programs that the tests compile for the host.

The tests of whole C programs (`Rilica.Wasi.Tests`) link wasi-libc as wasi-sdk ships it for LTO, which is no part
of the repository: `eng/wasi/fetch-sysroot.sh` fetches the sysroot to `artifacts/wasi-sysroot` (or
`RILICA_WASI_SYSROOT` names one). Without it those tests are skipped, so fetch it before a change that could
matter to a C library.

Those of programs for Linux on AArch64 (`Rilica.LinuxSyscalls.Tests`) link musl, which `eng/musl/build.sh` builds as
bitcode in `artifacts/musl-sysroot` (or `RILICA_MUSL_SYSROOT` names a sysroot it built). It takes half a minute,
fetches musl's sources unless `RILICA_MUSL_SOURCE` names them, and is skipped like the other: build it as well
before such a change, and again after a change of `eng/musl`. Those of C++ (`CxxLibraryTests`) link LLVM's libc++, which
`eng/libcxx/build.sh` adds to that sysroot, and has to add again each time that `eng/musl/build.sh` has made it anew. It
takes the version of the clang that is used, 18 to 22, and fetches all of LLVM's sources for it once (130 to 170 MB, of
which 60 MB stay), unless `RILICA_LLVM_SOURCE` names them; the build itself takes 10 seconds.

The Rust tests (`RustTests`) also need a rustc whose LLVM is not newer than Rilica's, with the sources of its standard
library: run `rustup toolchain install 1.98.0 --component rust-src`, and set `RUSTUP_TOOLCHAIN=1.98.0` if it is not the
default toolchain. The first run compiles the standard library to `artifacts/rust-tests` (30 seconds). Nothing is
downloaded.

`src/Rilica.AArch64/A64Encodings.g.cs` is written by `eng/aarch64/encodings.sh`: run it after a change of
`eng/aarch64/encodings` and commit what it writes, never a change made by hand. It fetches Arm's description of the
instructions (118 MB, to `artifacts/aarchmrs`) unless `RILICA_AARCHMRS` names its `Instructions.json`.

What a processor does for the instructions of machine code is recorded in
`test/Rilica.AArch64.Tests/Instructions/*.expected`, which the hosts compare with that cannot run code for AArch64.
After a change of the pieces (`IntegerInstructions.cs`, `VectorInstructions.cs` and the others there) write the record
again: run `InstructionTests` with `RILICA_RECORD` set to that directory, on Linux with `aarch64-linux-gnu-gcc` and
`qemu-aarch64-static` (`apt-get install gcc-aarch64-linux-gnu qemu-user-static`) or on a host with such a processor, which
needs the sums of products of bytes (I8MM: an Apple M2 has them, an M1 has not). A test that runs where it can compares
the record with it.

The tests that publish a program (`ExecutableTests.Publish.cs`) have the .NET SDK fetch what it needs for a single file and
for Native AOT from NuGet the first time, and fail without a network until it has done so (NU1301).

On Windows the tests need a clang that finds Visual Studio's C library, as LLVM's own does, and the scripts of `eng`
and `samples` are run in Git Bash. What a test checks that only Linux has (faults of pages) is skipped there. A
checkout has LF at the ends of its lines, whatever `core.autocrlf` says (`.gitattributes`): the C and the IR in the
tests are compared with what the compiler prints.

### Tests on GitHub's machines
`.github/workflows/windows-tests.yml` runs all tests on Windows for every pull request, and for `main` after a merge,
unless nothing but documentation has changed: in Debug and in Release on .NET 11, and in Release on .NET 10. A newer
commit of a pull request ends the run of the one before it. What is run is the pull request merged into `main`, not its
newest commit alone, so one that conflicts with `main` is not run. Of several merges in a short time, the commits between are
not run: only the newest waits for the run that has begun.

Documentation is what is in `docs`, and every `.md` elsewhere. Commits that change nothing else, added to a pull request
that changes code too, are not tested either if the commit before them passed: the job "Changes" names the run that did,
which was with the `main` of its time, and the others are skipped. Pushed while that run is still going, they end it, and
all tests start again.

- The job "Results" tells how many tests ran, failed and were skipped in each of the three, which failed, and why how many
  were skipped. It fails if any test did, if a job did not come to its end, if a project ran no test, and if tests were
  skipped because a C library was missing. Of a job that was run again it counts the last results, and names what failed
  before. Without a browser:
  `gh api repos/mayuki/Rilica/actions/jobs/ID/logs`. The files of the results (`.trx`, `.md`, `.log`) are the run's
  artifacts for 14 days.
- A test that takes longer than a minute is named in the log of its job once a minute, so that one which never ends can be
  found when the job is stopped after 20 minutes.
- The clang is the one that comes with GitHub's image of Windows (20.1.8 in December 2026), and musl and libc++ are built
  once, on Linux, by the same version.
- The machines are shared ones of four processors, of more than one kind: not all have the same vectors, and none is one
  to measure speed on.
