## Repository layout
The projects are in `src` and `test` under the repository root.

- repository root
	- .gitignore
	- .github/workflows: the tests that run for every pull request (see
   [Tests on GitHub's machines](#tests-on-githubs-machines))
	- Rilica.slnx
	- Directory.Build.props, Directory.Packages.props
	- THIRD-PARTY-NOTICES.md: notices for third-party code and data in Rilica
	- eng
		- aarch64: the script that generates the AArch64 instruction table from Arm's machine-readable specification
    (`encodings.sh`), the generator program, and the list of omitted instructions (`encodings/omitted.txt`)
		- bench: benchmark scripts: a micro-benchmark of a kernel's own work inside the guest, with a script that runs it on
    Rulidot's host and a counter for the host's instructions (`kbench.sh`); Rulidot's own benchmark suite run
    alternately on Rulidot's kernel and on Rilica's (`suite.sh`); and the timing of programs other than kernels
    (`programs.sh`)
			- rulidot: the patches that Rulidot needs for this
			- programs: the drivers of the libraries that are timed as programs (zlib, Zstandard, LZ4, bzip2, SQLite, libwebp, Lua, QuickJS, Opus),
     their shared code, and the hosts that run them
		- executable: the project that turns the output of `rilica compile --executable` into an executable file with the .NET
    SDK. It is not in Rilica.slnx, because it only builds when given such a program
		- kbuild: the tools that a kernel's build runs for Rilica
		- libcxx: the script that builds LLVM's libc++ as bitcode into the musl sysroot
		- musl: the musl source archive, the script that builds it as bitcode for AArch64 Linux, the files that replace
    its assembly, and the list of unsupported functions that its headers warn about
		- package: the scripts that make the NuGet packages of the `rilica` tool, `Rilica.Runtime`, and `Rilica.LinuxSyscalls`
    (`pack.sh`), try them (`check.sh`), publish them (`push.sh`), and collect the license texts in musl (`notices.sh`),
    and the READMEs of their pages on nuget.org
		- toolchain: the script that builds real C projects with `rilica make` and `rilica env` (`check.sh`)
		- wasi: the script that fetches wasi-sdk's sysroot
		- kernel: the script that builds a kernel
			- rulidot: the build of the kernels that Rulidot's host starts, and the C code added to them for it
	- docs
	- samples
		- KernelBoot: a host that boots a compiled kernel
		- ZlibFromCSharp: a C# program that calls zlib, an AArch64 Linux C library, like any other library. It is not in
    Rilica.slnx, because it only builds after its `build.sh` has created the zlib assembly
	- src
		- Rilica.IR: the LLVM IR model that everything else works on
		- Rilica.Llvm: reads bitcode into that model (libLLVM)
		- Rilica.Wasm: reads WebAssembly objects (assembly files and non-bitcode library members)
		- Rilica.AArch64: reads AArch64 ELF objects as modules, decodes their instructions, and translates them to IR
    (`Lifting`) when the program is linked
		- Rilica.Linker: symbols, linker scripts, layout, the data image
		- Rilica.Compiler: IR to CIL
		- Rilica.Runtime: what the generated code calls and runs in
		- Rilica.LinuxSyscalls: the Linux system calls of AArch64 Linux programs (musl's)
		- Rilica.Wasi: the WASI host (files, clocks, and arguments for wasi-libc)
		- Rilica.Cli: the `rilica` command
			- Toolchain: the commands that build C and Rust programs and libraries with a sysroot (`rilica cc`, `rilica c++`,
    `rilica env`, `rilica make`, `rilica cargo`, `rilica strip`, `rilica ld.lld`, `rilica library`, `rilica sysroot`),
    and the reader of C headers (`rilica types`)
	- test
		- Rilica.*.Tests
		- Rilica.TestSupport: code shared by the tests (clang, a compiled program, a program started as Rulidot's host starts
    one, a compiled C# library)
		- Rulidot.Runtime.Double: a stand-in for the types of Rulidot.Runtime that an assembly for Rulidot's host references
		- Rulidot.Kernel.Modules.Double: a stand-in for the assembly that C# libraries for a kernel are written against
		- Rilica.Compiler.Tests/Programs: the C programs of the conformance tests

## Project rules
- Keep the tree in a state where it always builds, runs and can be checked
- Keep the docs up to date so the developer can follow the progress
- .NET CLI tools must not be installed globally
- Commit messages follow the conventional commit format
- Dependencies must be licensed under MIT, Apache 2.0, BSD, ISC, MPL, Boost
  (`BSL-1.0`) or Unicode (`Unicode-DFS-2016`), or be in the public domain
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
- Each document has one purpose. Put a fact in the document that it belongs to and link to it from the others:

  | Document | Content |
  |---|---|
  | [README.md](../README.md) | What Rilica is and what it can do, with a short example of each use. It repeats parts of `usage.md` on purpose: a reader should see at a glance what is possible, so do not reduce its "Usage" section to links |
  | [usage.md](usage.md) | How to use the CLI and the hosting APIs (`--executable`, `--hosted`, `ProgramOptions`, `Mounts`, `ProgramNetwork`, and C# library calls) |
  | [support-status.md](support-status.md) | What is supported and what is not. A change that adds or removes a feature updates its row there |
  | [design.md](design.md) and `docs/design/` | How the toolkit is built and why |
  | [kernel.md](kernel.md) | How to build a kernel, and what was measured |
  | [programs-benchmark.md](programs-benchmark.md) | How to run the benchmark of programs other than kernels, and its results |
  | [native-aot-comparison.md](native-aot-comparison.md) | Native AOT compared with clang on one x86-64 host |
  | [kernel-direct-cil.md](kernel-direct-cil.md) | The study that Rilica started from |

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
  - Start a compiler change with a C program in `Programs`. The conformance tests run each program natively and through
    Rilica (WebAssembly with 64-bit and 32-bit pointers, and AArch64 Linux) and compare the output. Such a program uses
    `long long` for 64 bits and does not depend on the size of a pointer
  - If not every host's C compiler can build a program, its output is recorded (`NAME.expected`). Hosts other than Linux
    compare with the record, and a test on Linux compares the record with the native program. Changing such a program
    requires a new record; that test prints the values
  - After changing the linker or the compiler, build and boot a kernel if one is available ([kernel.md](kernel.md)): it
    is the largest test there is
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
- **.NET:** building requires the .NET 10 SDK or later. Run the tests on .NET 10.0.16 or later, or on 11.0.1 or later.
  On 10.0.0 to 10.0.15 and on 11.0.0 they can fail intermittently with "was called on another thread", because of a
  [runtime bug](design/compiler-memory-and-calls.md#addresses-of-the-host).
- **clang:** the tests compile C with the host's clang (`clang` on `PATH`, or `RILICA_CLANG`) for the targets
  `wasm64-unknown-unknown`, `wasm32-unknown-unknown`, and `aarch64-unknown-linux-musl`.
- **Linux:** NuGet's libLLVM needs other libraries (`apt-get install libz3-4 libedit2 libffi8`). On x64, it also needs
  `libxml2.so.16`, which most systems lack. The build compiles a
  [stand-in](design/ir-and-linker.md#a-model-of-the-ir-of-its-own-rilicair-rilicallvm) for it with the machine's C
  compiler. If the system's LLVM 23 is installed, it is used instead.
- **macOS:** NuGet's libLLVM does not load, and Apple's clang has no WebAssembly target. Homebrew's LLVM provides both
  (`brew install llvm@23`, the major version that `Directory.Packages.props` pins). It is not on `PATH`, so set
  `RILICA_CLANG=/opt/homebrew/opt/llvm@23/bin/clang`. Xcode or its command line tools are also required, for the headers
  of the programs that the tests compile for the host.
- **Windows:** the tests need a clang that finds Visual Studio's C library, as LLVM's own does. Run the scripts of `eng`
  and `samples` in Git Bash. Tests of Linux-only behavior (page faults) are skipped. Files are checked out with LF line
  endings regardless of `core.autocrlf` (`.gitattributes`), because the C and the IR in the tests are compared with what
  the compiler prints.

### Sysroots and toolchains

Whole-program tests skip when required libraries or toolchains are missing. Prepare the relevant ones before a
change that could affect a C library.

| Tests | Needs | Script | Environment variable for another location |
|---|---|---|---|
| WASI programs (`Rilica.Wasi.Tests`) | wasi-libc as wasi-sdk ships it for LTO | `eng/wasi/fetch-sysroot.sh` downloads it to `artifacts/wasi-sysroot` | `RILICA_WASI_SYSROOT` |
| AArch64 Linux programs (`Rilica.LinuxSyscalls.Tests`) | musl as bitcode | `eng/musl/build.sh` builds the bundled sources in 30 seconds and writes the sysroot to `artifacts/musl-sysroot`. Run it again after changing `eng/musl` | `RILICA_MUSL_SYSROOT` (a sysroot built by the script), `RILICA_MUSL_SOURCE` (an unpacked source tree of the same version) |
| C++ programs (`CxxLibraryTests`) | LLVM's libc++ as bitcode | `eng/libcxx/build.sh` adds it to the musl sysroot. Run it again each time `eng/musl/build.sh` has rebuilt the sysroot | `RILICA_LLVM_SOURCE` (LLVM's sources) |
| Rust programs (`RustTests`) | Rust with LLVM 23 or older, with the sources of its standard library | `rustup toolchain install 1.101.0 --component rust-src` | `RUSTUP_TOOLCHAIN=1.101.0`, if it is not the default toolchain |

- **Outdated musl sysroot:** `eng/musl/build.sh` records a hash of `eng/musl` in `sysroot.json`. Tests fail instead of
  running with a sysroot whose hash is missing or does not match the current files, because the failures would look like
  regressions. A sysroot built with `RILICA_MUSL_SOURCE` is not checked.
- **`eng/musl/INTERFACE`** is the version of the interface between the musl sysroot and Rilica: `Rilica.LinuxSyscalls`,
  and the names that the compiler gives a meaning to (`rilica.string.length`). Increase it when a change makes older
  sysroots incompatible with the current `rilica`, or the other way around. Commands that use a sysroot reject one with
  another version.
- **Requiring clang and musl:** with `RILICA_TESTS_REQUIRE_TOOLCHAIN=1`, tests fail instead of skipping when clang or the
  musl sysroot is missing.
- **libc++** is built from the version of the clang in use (18 to 23). The script downloads all of LLVM's sources for
  that version once (130 to 180 MB, of which 60 MB are kept); the build itself takes 10 seconds. `eng/package/pack.sh`
  builds one of its own, version 20.
- **Rust:** the first test run compiles the standard library to `artifacts/rust-tests` (2 minutes). Nothing is
  downloaded.
- **Publishing tests** (`ExecutableTests.Publish.cs`): the .NET SDK downloads what it needs for single-file and Native
  AOT publishing from NuGet the first time. Until then they fail without a network (NU1301).

### Generated files

- **Instruction table:** `eng/aarch64/encodings.sh` writes `src/Rilica.AArch64/A64Encodings.g.cs`. Run it after changing
  `eng/aarch64/encodings` and commit the result; never edit the file by hand. The script downloads Arm's specification
  (118 MB, to `artifacts/aarchmrs`) unless `RILICA_AARCHMRS` names its `Instructions.json`.
- **Recorded instruction results:** `test/Rilica.AArch64.Tests/Instructions/*.expected` records what a processor
  computes for each machine-code instruction, for hosts that cannot run AArch64 code. Where the tests can run such code,
  they compare the record with it. Update the record after changing the test pieces (`IntegerInstructions.cs`,
  `VectorInstructions.cs`, and the others there): run `InstructionTests` with `RILICA_RECORD` set to that directory,
  either on Linux with `aarch64-linux-gnu-gcc` and `qemu-aarch64-static`
  (`apt-get install gcc-aarch64-linux-gnu qemu-user-static`), or on an AArch64 host with I8MM (an Apple M2 has it, an M1
  does not).

### Tests on GitHub's machines

`.github/workflows/windows-tests.yml` runs all tests on Windows, in three configurations: Debug and Release on .NET 11,
and Release on .NET 10. `.github/workflows/linux-toolchain.yml` runs the tests of `src/Rilica.Cli/Toolchain`
(`test/Rilica.Cli.Tests/Toolchain`) on Linux, and those that read C headers with each version of clang from 18 to 23;
the other tests do not run on Linux there. `.github/workflows/macos-toolchain.yml` runs the same tests of
`src/Rilica.Cli/Toolchain` on macOS 26 with Homebrew's LLVM 23. `.github/workflows/rust-tests.yml` runs `RustTests` on
Linux and macOS with Rust 1.98.0 (LLVM 22, and the layout of Cargo's output before 1.100) and 1.101.0 (the version that
the documentation names). No other workflow runs them: on Windows they are skipped.

`linux-toolchain.yml` also calls `package.yml`, which makes the NuGet packages, installs the tool, compiles a library
and programs with it, runs one of these in an application that refers to the package `Rilica.LinuxSyscalls`, and keeps
the packages as an artifact of the run. The Linux package is also tried with each version of clang.

- **When:** for every pull request and for `main` after a merge, unless only documentation changed.
- **What:** the pull request merged into `main`, not its newest commit alone. A pull request that conflicts with `main`
  is not run.
- **Newer commits:** a new commit in a pull request cancels the previous run. On `main` a run that has started finishes
  first, and of several merges in the meantime only the newest is run.
- **Documentation** means `docs` and every `.md` file elsewhere. If the new commits of a pull request change only
  documentation and the commit before them passed, the tests are skipped: the job "Changes" (`changes.yml`, shared by
  these workflows) names the run that passed, which used the `main` of its time. If that run is still going, the push
  cancels it and all tests start again.
- **Results** of the Windows tests: the job "Results" reports for each configuration how many tests ran, failed, and
  were skipped, which failed, and the reasons for skipping. It fails if a test failed, a job did not finish, a project
  ran no tests, or tests were skipped because a C library was missing. For a job that was run again it counts the last
  results and names the earlier failures. To read the results without a browser, run
  `gh api repos/mayuki/Rilica/actions/jobs/ID/logs`. The Linux and macOS tests write theirs to the summary of the run.
  The result files (`.trx`, `.md`, `.log`) are kept as artifacts of the run for 14 days.
- **Slow tests:** the log names any test that takes longer than a minute, once a minute, so that a hanging test can be
  found when the time limit (10 to 20 minutes) stops the job.
- **Toolchain:** clang is the one in GitHub's Windows image (20.1.8 in December 2026). For the Windows tests, musl and
  libc++ are built once, on Linux, by the same version. The Linux tests also use clang 20 and build their own musl.
  The Linux package is made and tried on Ubuntu 24.04 with clang 18, also by building Lua and zlib
  (`eng/toolchain/check.sh`). The macOS package is made and tried on macOS 15 in the same way, with Homebrew's LLVM 23,
  and the Windows package on Windows Server 2025 with the clang installed there. Both take the sysroot of the Linux
  package.
- **Rust:** the versions for pull requests and `main` are fixed, so a new release does not stop a pull request. Every
  Monday morning in Japan, `rust-tests.yml` also runs on `main` with the newest stable version, because a new Cargo can
  change where it puts its output. "Run workflow" on GitHub starts the same run at any time, also on another branch.
  Skipped tests fail the job, so the weekly run also fails when Rust has a newer LLVM than Rilica.
- **Speed:** the machines are shared, have four processors of varying models, and do not all support the same vector
  instructions. Do not use them for benchmarks.

### Publishing the tool

`.github/workflows/publish.yml` publishes the NuGet packages to nuget.org. You start it by hand and enter the version.
It makes and tries the packages with the same `package.yml` as a pull request, publishes them after an approval, and
then tags the commit (`v0.1.0`). All packages have the same version:

- The tool: `Rilica`, which one installs, and `Rilica.linux-x64`, `Rilica.osx-arm64`, and `Rilica.win-x64`, which it
  refers to
- Libraries for applications that run compiled programs: `Rilica.LinuxSyscalls`, and `Rilica.Runtime`, which it needs

**Setup, needed once, in this order.** The workflow has no stored API key: nuget.org gives it one for an hour
([Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing)). It gives one to each run that
names the environment `nuget` in a file `publish.yml`, on any branch. Thus the rules of the environment decide who can
publish, and GitHub creates an environment without rules when a run names one that does not exist.

| Where | Setting |
|---|---|
| 1. GitHub, "Settings", "Environments" | An environment `nuget` with required reviewers, and with "Selected branches and tags" set to the branch `main` and no tag. Its variable `NUGET_USER` is the user name on nuget.org, not the email address |
| 2. nuget.org, "Trusted Publishing" in the menu of the user name | A policy, owned by the account that will own the packages. Repository owner: `mayuki`. Repository: `Rilica`. Workflow file: `publish.yml`. Environment: `nuget`. If it asks for scopes, allow new packages as well as new versions, for `Rilica*` only |

**For each version:**

1. Wait until the tests of the newest commit of `main` have passed. The workflow does not look at them, and publishes
   that commit.
2. On GitHub, open "Actions", "Publish", "Run workflow". Keep the branch `main` and enter the version: `0.1.0` for a
   release, or `0.1.0-preview.1` for a prerelease. `VersionPrefix` in `Directory.Build.props` does not matter here:
   it is the version of other builds.
3. Check the version in the title of the run, and approve the job "nuget.org". The packages it will publish are an
   artifact of the run. They are made from the commit that `main` had when you started the run. To publish a newer
   commit as this version instead, cancel the run first: the new one waits for it to end.

- **A new musl or libc++ can bring other licenses.** Nothing checks that. Compare `NOTICES.musl` in the packed sysroot
  and the license files with `PackageLicenseExpression` in `src/Rilica.Cli/Rilica.Cli.csproj` and with
  `THIRD-PARTY-NOTICES.md`.
- **A published version is final.** nuget.org can hide it, but not delete or replace it. That includes the pages, which
  are `eng/package/README.md` and `eng/package/libraries/README.md`. Before you publish, check the install commands in
  them, in `README.md`, and in `docs/usage.md`: `--prerelease` is needed while there are only prereleases, and has to go
  before the first release, because it also installs prereleases that are newer.
- **If a job of "Package" fails,** nothing is published. After a fix in `main`, start the workflow with the same
  version.
- **If the job "nuget.org" fails,** run it alone again, within the 14 days that the run keeps its packages.
  `eng/package/push.sh` skips packages that are already published, and stops if they were made from another commit, as
  those of a new run can be: use a new version then. It publishes `Rilica` last, when the packages it refers to can be
  downloaded, because it cannot be installed before that.
- **If the job "Tag" fails,** the packages are published and only the tag is missing. Run `git fetch` in a clone, and
  then the command in the log. Running the job again does not help if GitHub refused the tag, which it can do when
  workflow files have changed in `main` since the run started.
- **Rehearsal:** start the workflow without a version. It makes and tries the packages and publishes nothing.
