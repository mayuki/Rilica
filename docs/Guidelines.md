## Repository layout

Projects live under `src` and `test` at the repository root.

- repository root
  - `.gitignore`, `.gitattributes`
  - `.github/workflows`: CI workflows run on pull requests and `main` (see
    [Tests on GitHub's machines](#tests-on-githubs-machines))
  - `Rilica.slnx`
  - `Directory.Build.props`, `Directory.Packages.props`
  - `THIRD-PARTY-NOTICES.md`: notices for third-party code and data in Rilica
  - `eng`
    - `aarch64`: script that generates the AArch64 instruction table from Arm's machine-readable specification
      (`encodings.sh`), the generator program, and omitted instructions (`encodings/omitted.txt`)
    - `bench`: benchmark scripts: guest kernel micro-benchmark with a Rulidot host runner and host instruction counter
      (`kbench.sh`); Rulidot's benchmark suite run alternately on Rulidot's kernel and Rilica's (`suite.sh`); and
      non-kernel program benchmarks (`programs.sh`)
      - `rulidot`: patches required by Rulidot for benchmarking
      - `programs`: benchmark drivers (zlib, Zstandard, LZ4, bzip2, SQLite, libwebp, Lua, QuickJS, Opus), shared code,
        and runners
    - `executable`: project that turns `rilica compile --executable` output into a native executable via the .NET SDK
      (excluded from `Rilica.slnx` because it only builds when given a compiled program)
    - `kbuild`: helper tools invoked by kernel builds for Rilica
    - `libcxx`: script that builds LLVM's `libc++` and `libc++abi` as bitcode into the musl sysroot
    - `musl`: musl source archive, AArch64 Linux bitcode build script, assembly replacements, and the list of unsupported
      functions warned about in headers
    - `package`: scripts to pack (`pack.sh`), test (`check.sh`), and publish (`push.sh`) the `rilica` tool,
      `Rilica.Runtime`, and `Rilica.LinuxSyscalls` NuGet packages, plus `notices.sh` (collects musl license texts) and
      nuget.org package READMEs
    - `toolchain`: script that builds real C projects with `rilica make` and `rilica env` (`check.sh`)
    - `wasi`: script that fetches the `wasi-sdk` sysroot
    - `kernel`: kernel build script
      - `rulidot`: build script and C shims for kernels started by Rulidot's host
  - `docs`
  - `samples`
    - `KernelBoot`: standalone host that boots a compiled kernel
    - `ZlibFromCSharp`: C# sample calling AArch64 Linux zlib as a regular library (excluded from `Rilica.slnx` because
      it requires running its `build.sh` first)
  - `src`
    - `Rilica.IR`: shared LLVM IR model
    - `Rilica.Llvm`: reads LLVM bitcode into `Rilica.IR` via `libLLVM`
    - `Rilica.Wasm`: reads WebAssembly objects (assembly files and non-bitcode archive members)
    - `Rilica.AArch64`: reads AArch64 ELF objects, decodes instructions, and lifts them to IR (`Lifting`) during linking
    - `Rilica.Linker`: symbol resolution, linker scripts, layout, and initial data image
    - `Rilica.Compiler`: compiles linked IR to CIL
    - `Rilica.Runtime`: runtime support called by generated code
    - `Rilica.LinuxSyscalls`: Linux syscall host for AArch64 Linux (musl) programs and libraries
    - `Rilica.Wasi`: WASI host (files, clocks, and arguments for `wasi-libc`)
    - `Rilica.Cli`: the `rilica` CLI
      - `Toolchain`: sysroot-based C/C++/Rust build commands (`rilica cc`, `rilica c++`, `rilica env`, `rilica make`,
        `rilica cargo`, `rilica strip`, `rilica ld.lld`, `rilica library`, `rilica sysroot`) and C header reader
        (`rilica types`)
  - `test`
    - `Rilica.*.Tests`
    - `Rilica.TestSupport`: shared test helpers (clang driver, compiled programs, Rulidot host runner, compiled C#
      libraries)
    - `Rulidot.Runtime.Double`: stand-in for `Rulidot.Runtime` types referenced by Rulidot-targeted assemblies
    - `Rulidot.Kernel.Modules.Double`: stand-in for the assembly that kernel C# libraries build against
    - `Rilica.Compiler.Tests/Programs`: conformance test C programs

## Project rules
- Keep the tree in a state where it always builds, runs, and passes tests
- Keep the docs up to date so contributors can follow changes accurately
- Do not install .NET CLI tools globally
- Commit messages follow the Conventional Commits format
- Dependencies must be licensed under MIT, Apache 2.0, BSD, ISC, MPL, Boost
  (`BSL-1.0`), or Unicode (`Unicode-DFS-2016`), or be in the public domain
  - Exceptions may be granted for proprietary licenses such as the Windows SDK,
    or for LGPL direct/transitive dependencies of a development tool; ask the
    user whenever one is needed
- NuGet packages are managed centrally (`Directory.Packages.props`)
- Warnings are errors, and nullable reference types are enabled

## Documentation
- Update the docs whenever the implementation and docs diverge.
- Before committing, check whether new behavior, options, or limitations need to be documented.
- **Separate user-facing docs from internal design docs.** Keep usage and internal architecture distinct:
  - User-facing docs (`README.md`, `docs/usage.md`, `docs/support-status.md`) describe how to use Rilica, its public
    APIs, CLI options, observed behavior, and practical limitations. Do not explain internal design in `README.md` or
    `docs/usage.md`, and do not link from them into `docs/design/` for further details. (A top-level documentation index
    such as `README.md`'s Documentation table may list `docs/design.md`.)
  - When a user needs to know an API signature, behavior, or caveat, document that user-facing contract in `usage.md`
    or `support-status.md` instead of sending the reader to `docs/design/`.
  - Design docs (`docs/design.md` and `docs/design/`) explain internal architecture, implementation mechanisms, and
    design rationale; they may link to `usage.md` or `support-status.md` to avoid duplicating CLI usage or support
    tables.
- **Each document has one clear purpose:**

  | Document | Audience | Content |
  |---|---|---|
  | [README.md](../README.md) | Users & AI agents (entry point) | What Rilica is and what it can do, with concise examples of each workflow. Keep it clean and readable. It intentionally overlaps with `usage.md` so readers see what is possible at a glance; do not reduce its Usage section to links |
  | [usage.md](usage.md) | Users | Complete CLI reference and hosting APIs (`--executable`, `--hosted`, `ProgramOptions`, `Mounts`, `ProgramNetwork`, C/C++/Rust builds, and C# library interop) |
  | [support-status.md](support-status.md) | Users & contributors | Supported and unsupported features, behavioral differences, and platform matrix. Update its rows whenever a feature is added or removed |
  | [design.md](design.md) and `docs/design/` | Contributors | Internal architecture, implementation details, and design rationale |
  | [kernel.md](kernel.md) | Contributors / kernel users | Building and running Rulidot's Linux kernel, plus kernel measurements |
  | [programs-benchmark.md](programs-benchmark.md) | Users & contributors | How to run non-kernel program benchmarks and their results |
  | [native-aot-comparison.md](native-aot-comparison.md) | Contributors | Side-by-side Native AOT vs. clang comparison on an x86-64 host |
  | [kernel-direct-cil.md](kernel-direct-cil.md) | Contributors (historical) | Original study that motivated Rilica |

### Writing style
- **Use clear, concise, standard technical English.** Avoid roundabout, archaic, or overly literary phrasing:
  - Prefer *"an AArch64 Linux program"* over *"a program of Linux on AArch64"*.
  - Prefer *"a host-addressed program"* / *"a linear-memory program"* over *"a program with addresses of the host"* / *"a program with a memory of its own"*.
  - Prefer *"a precompiled library"* over *"a library that is compiled already"*, and *"a 128-bit value"* over *"a number of 128 bits"*.
  - Avoid filler lead-ins (*"what is left is ..."*, *"is what it was"*, unnecessary *"of its own"*, or chained relative clauses).
- **Tighten wording without losing information.** Keep every technical fact, CLI option, symbol/type/method name,
  numeric measurement, edge case, caveat, and design rationale (*why* and *why not*).
- **Prefer direct sentences and scannable structure.** Use active voice, short paragraphs, bullet lists, and tables
  when comparing options or behaviors. Keep `README.md` uncluttered for human readers.
- **Avoid overusing em dashes (`—`).** Prefer commas, parentheses, colons, semicolons, or separate sentences in prose.
  Reserve em dashes for table placeholders or list separators where appropriate.
- **Keep headings and anchors stable.** Avoid renaming existing headings unless necessary; if a heading or file moves,
  update all cross-document links and anchors pointing to it.
- **Keep design docs modular.** Place detailed subsystem design in topic files under `docs/design/` and link to them
  from [design.md](design.md).

## Coding rules
- Practice test-driven development (always Red → Green)
  - Start a compiler change with a C program in `Programs`. Conformance tests run each program natively and through
    Rilica (WebAssembly with 64-bit and 32-bit pointers, and AArch64 Linux) and compare the outputs. Use `long long` for
    64-bit integers and avoid depending on pointer size.
  - If not every host's C compiler can build a test program, record its expected output in `NAME.expected`. Non-Linux
    hosts compare against the recorded file, while Linux verifies the recorded file against native execution. When
    changing such a program, update the recorded file using the values printed by that test.
  - After changing the linker or compiler, build and boot a kernel if one is available ([kernel.md](kernel.md)); it is
    the largest integration test.
- Code says How, tests say What, commit logs say Why, and code comments say Why not.
- Always confirm that the build and tests pass after a change (may be skipped for docs-only changes).
- Write code comments in English.
- Keep code readable with appropriate blank lines and comments.
- Log and trace build steps (`Microsoft.Extensions.Logging`, `Activity`) so slow or failing builds of large programs
  can be diagnosed.

## Building and testing
```sh
dotnet build
dotnet test
```
- **.NET:** Building requires the .NET 10 SDK or later. Run tests on .NET 10.0.16+ or 11.0.1+ (10.0.0–10.0.15 and 11.0.0
  can intermittently fail with `"was called on another thread"` due to a
  [runtime bug](design/compiler-memory-and-calls.md#addresses-of-the-host)).
- **clang:** Tests compile C with the host's `clang` (`PATH` or `RILICA_CLANG`) targeting `wasm64-unknown-unknown`,
  `wasm32-unknown-unknown`, and `aarch64-unknown-linux-musl`.
- **Linux:** NuGet `libLLVM` requires `apt-get install libz3-4 libedit2 libffi8`. On x64, it also needs `libxml2.so.16`,
  which most systems lack; the build compiles a
  [stand-in](design/ir-and-linker.md#a-model-of-the-ir-of-its-own-rilicair-rilicallvm) using the host C compiler. If the
  system's LLVM 23 is installed, Rilica uses it instead.
- **macOS:** NuGet `libLLVM` fails to load and Apple's clang lacks the WebAssembly target. Install Homebrew LLVM
  (`brew install llvm@23`, matching the major version pinned in `Directory.Packages.props`) and set
  `RILICA_CLANG=/opt/homebrew/opt/llvm@23/bin/clang`. Xcode or its Command Line Tools are also required for host
  headers used by native conformance tests.
- **Windows:** Tests require a `clang` that locates Visual Studio's C library (such as LLVM's official installer). Run
  `eng/` and `samples/` shell scripts in Git Bash. Linux-only tests (such as page-fault tests) are skipped.
  `.gitattributes` enforces LF line endings regardless of `core.autocrlf` because tests compare C and IR output
  directly.

### Sysroots and toolchains

Whole-program tests skip when required sysroots or toolchains are absent. Prepare the relevant ones before any change
that could affect a C library or toolchain.

| Tests | Requires | Script | Override env var |
|---|---|---|---|
| WASI programs (`Rilica.Wasi.Tests`) | `wasi-libc` LTO bitcode from `wasi-sdk` | `eng/wasi/fetch-sysroot.sh` (writes `artifacts/wasi-sysroot`) | `RILICA_WASI_SYSROOT` |
| AArch64 Linux programs (`Rilica.LinuxSyscalls.Tests`) | musl bitcode | `eng/musl/build.sh` (builds bundled sources in ~30 s to `artifacts/musl-sysroot`; re-run after changing `eng/musl`) | `RILICA_MUSL_SYSROOT` (built sysroot), `RILICA_MUSL_SOURCE` (unpacked source tree of the same version) |
| C++ programs (`CxxLibraryTests`) | LLVM `libc++` bitcode | `eng/libcxx/build.sh` (adds it to the musl sysroot; re-run whenever `eng/musl/build.sh` rebuilds the sysroot) | `RILICA_LLVM_SOURCE` (LLVM source tree) |
| Rust programs (`RustTests`) | Rust with LLVM 23 or older, plus `rust-src` | `rustup toolchain install 1.101.0 --component rust-src` | `RUSTUP_TOOLCHAIN=1.101.0` (if not default) |

- **Outdated musl sysroot:** `eng/musl/build.sh` records a hash of `eng/musl` in `sysroot.json`. Tests fail rather than
  run against a sysroot with a missing or mismatched hash, avoiding false regressions. Sysroots built with
  `RILICA_MUSL_SOURCE` skip this check.
- **`eng/musl/INTERFACE`:** Tracks the interface version between the musl sysroot and Rilica (`Rilica.LinuxSyscalls`
  and compiler-recognized names such as `rilica.string.length`). Bump it whenever a change breaks compatibility in
  either direction; sysroot-using commands reject mismatched versions.
- **Requiring clang and musl:** Set `RILICA_TESTS_REQUIRE_TOOLCHAIN=1` to fail instead of skipping when `clang` or the
  musl sysroot is missing.
- **`libc++`:** Built from the LLVM version matching the active `clang` (18–23). The script downloads LLVM sources once
  (130–180 MB, keeping 60 MB); compilation takes ~10 s. `eng/package/pack.sh` builds its own copy (version 20).
- **Rust:** The first test run compiles the Rust standard library to `artifacts/rust-tests` (~2 minutes) with no
  downloads.
- **Publishing tests (`ExecutableTests.Publish.cs`):** The .NET SDK downloads single-file and Native AOT packs from
  NuGet on the first run; until cached, these tests fail offline (`NU1301`).

### Generated files

- **Instruction table:** `eng/aarch64/encodings.sh` generates `src/Rilica.AArch64/A64Encodings.g.cs`. Re-run it after
  changing `eng/aarch64/encodings` and commit the output; never edit the generated file by hand. The script downloads
  Arm's specification (118 MB, to `artifacts/aarchmrs`) unless `RILICA_AARCHMRS` points to its `Instructions.json`.
- **Recorded instruction results:** `test/Rilica.AArch64.Tests/Instructions/*.expected` stores reference hardware outputs
  for hosts that cannot execute AArch64 instructions natively (AArch64 hosts compare directly against hardware). After
  changing test cases (`IntegerInstructions.cs`, `VectorInstructions.cs`, etc.), regenerate the expected files by
  running `InstructionTests` with `RILICA_RECORD` set to that directory, either on Linux with `aarch64-linux-gnu-gcc`
  and `qemu-aarch64-static` (`apt-get install gcc-aarch64-linux-gnu qemu-user-static`) or on an AArch64 host with I8MM
  (Apple M2 or later; M1 lacks I8MM).

### Tests on GitHub's machines

- `.github/workflows/windows-tests.yml` runs the full test suite on Windows in three configurations: Debug and Release
  on .NET 11, and Release on .NET 10.
- `.github/workflows/linux-toolchain.yml` runs `test/Rilica.Cli.Tests/Toolchain` on Linux (testing C header parsing
  against clang 18–23; other test projects do not run on Linux CI). It also invokes `package.yml` to build and test the
  NuGet packages (installing the tool, compiling a library and programs, running a hosted program against the
  `Rilica.LinuxSyscalls` package, testing the Linux package across clang versions, and uploading the packages as run
  artifacts).
- `.github/workflows/macos-toolchain.yml` runs `test/Rilica.Cli.Tests/Toolchain` on macOS 26 with Homebrew LLVM 23.

Workflow behavior:

- **Trigger:** Runs on every pull request and on `main` after merges, unless only documentation changed.
- **Ref tested:** Pull requests test the merge commit with `main`, not the PR head alone; PRs with merge conflicts do
  not run.
- **Concurrency:** Pushing to a PR cancels its previous run. On `main`, an in-progress run finishes first and only the
  newest queued merge runs afterward.
- **Documentation-only changes:** Covers `docs/` and any `.md` file. If new PR commits touch only documentation and the
  previous commit passed, tests are skipped: the `Changes` job (`changes.yml`) cites the passing run (against `main` at
  that time). If that run is still in progress, pushing cancels it and restarts all tests.
- **Results:** On Windows, the `Results` job summarizes passed, failed, and skipped counts per configuration, lists
  failures and skip reasons, and fails if any test failed, a job did not finish, a project ran zero tests, or tests
  skipped due to a missing C library. Retried jobs count the latest run while noting earlier failures. Fetch logs from
  the CLI with `gh api repos/mayuki/Rilica/actions/jobs/ID/logs`. Linux and macOS runs write summaries directly to the
  workflow summary. Artifacts (`.trx`, `.md`, `.log`) are retained for 14 days.
- **Slow tests:** Logs print any test running longer than 1 minute every minute so hangs can be identified if a job
  hits the 20-minute timeout.
- **CI toolchains:** Windows uses the runner's preinstalled clang (20.1.8 as of December 2026); musl and `libc++` for
  Windows are built once on Linux with the same clang version. Linux toolchain tests also use clang 20 and build their
  own musl. Package tests run on Ubuntu 24.04 (clang 18, including Lua and zlib via `eng/toolchain/check.sh`), macOS 15
  (Homebrew LLVM 23), and Windows Server 2025 (preinstalled clang), with macOS and Windows reusing the Linux package's
  sysroot.
- **Performance:** Runners are shared 4-core VMs with varying CPU models and vector instruction sets; do not use them
  for benchmarks.

### Publishing the tool

`.github/workflows/publish.yml` is triggered manually with a version number to publish NuGet packages to nuget.org. It
builds and validates packages via `package.yml`, waits for manual approval, publishes them, and tags the commit
(e.g., `v0.1.0`). All packages share the same version:

- Tool packages: `Rilica` (top-level package) and platform packages `Rilica.linux-x64`, `Rilica.osx-arm64`,
  `Rilica.win-x64`
- Runtime/hosting libraries: `Rilica.LinuxSyscalls` and `Rilica.Runtime`

**One-time setup (in this order):** The workflow uses
[Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) instead of a stored API key.
nuget.org issues a 1-hour token to any run targeting the `nuget` environment in `publish.yml` on any branch, so the
GitHub environment's protection rules control who can publish. Create the environment before running the workflow
(GitHub otherwise auto-creates an unprotected environment).

| Step | Configuration |
|---|---|
| 1. GitHub: Settings → Environments | Create environment `nuget` with required reviewers, deployment branches restricted to `main` (no tags), and variable `NUGET_USER` set to the nuget.org username (not email) |
| 2. nuget.org: Account menu → Trusted Publishing | Add a policy owned by the package owner account: repository owner `mayuki`, repository `Rilica`, workflow `publish.yml`, environment `nuget`. If prompted for scopes, allow new packages and new versions for `Rilica*` only |

**Release steps:**

1. Wait for CI to pass on the latest `main` commit (`publish.yml` does not verify CI status and publishes `main` as-is).
2. In GitHub Actions, run the **Publish** workflow on `main` and enter the version (`0.1.0` for stable,
   `0.1.0-preview.1` for prerelease). `VersionPrefix` in `Directory.Build.props` only affects local/non-publish builds.
3. Verify the version in the run title and approve the `nuget.org` job. Packages are built from `main` at the time the
   run started and uploaded as run artifacts. To publish a newer commit under the same version, cancel the pending run
   first (a new run queues behind it).

Release notes and recovery:

- **License check:** Updating musl or `libc++` may introduce new licenses (not checked automatically). Compare
  `NOTICES.musl` in the packed sysroot and license files against `PackageLicenseExpression` in
  `src/Rilica.Cli/Rilica.Cli.csproj` and `THIRD-PARTY-NOTICES.md`.
- **Immutability and READMEs:** Published versions on nuget.org are final (can be unlisted, not deleted or replaced),
  including package READMEs (`eng/package/README.md`, `eng/package/libraries/README.md`). Before the first stable
  release, remove `--prerelease` from install commands in those files, `README.md`, and `docs/usage.md` (keeping
  `--prerelease` would opt users into newer prereleases).
- **`Package` job failure:** Nothing is published. Fix `main` and re-run with the same version.
- **`nuget.org` job failure:** Re-run only that job within the 14-day artifact retention window. `eng/package/push.sh`
  skips already-published packages and aborts if an existing package came from a different commit (which requires a new
  version). It pushes `Rilica` last so platform packages are available before the top-level tool becomes installable.
- **`Tag` job failure:** Packages are already published and only the Git tag is missing. Run `git fetch` locally and
  execute the tag command printed in the job log. Re-running the job will not succeed if GitHub rejected the tag due to
  workflow-file changes on `main` since the run started.
- **Dry run:** Start the workflow with an empty version to build and validate packages without publishing.
