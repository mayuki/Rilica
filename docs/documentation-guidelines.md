# Documentation Guidelines

Style, structure, and maintenance rules for Rilica's Markdown documentation, including a checklist for periodic
cleanups. See [Guidelines.md](Guidelines.md) for general repository, build, test, CI, and release rules.

## Document map

Every document has a single clear purpose and primary audience. Place each fact where it belongs rather than duplicating
it everywhere, with one intentional exception: `README.md` keeps concise, self-contained Usage examples so both human
readers and AI coding agents see what Rilica can do at a glance.

| Document | Primary audience | Purpose |
|---|---|---|
| [README.md](../README.md) | Users & AI coding agents (entry point) | Overview, concise highlights, quickstart, and practical examples of the main workflows. Keep uncluttered for human readers; do not reduce Usage to links |
| [usage.md](usage.md) | Users | Complete CLI reference, build integrations, hosting APIs (`--executable`, `--hosted`, `ProgramOptions`, `Mounts`, `ProgramNetwork`), C# library interop, and WASI usage |
| [support-status.md](support-status.md) | Users & contributors | Supported and unsupported features, target/OS matrices, silent differences, and scope decisions. Update whenever a feature is added or removed |
| [design.md](design.md) and `docs/design/` | Contributors | Internal architecture, implementation mechanisms, and design rationale |
| [kernel.md](kernel.md) | Contributors / kernel users | Building and running Rulidot's Linux kernel, plus kernel measurements |
| [programs-benchmark.md](programs-benchmark.md) | Users & contributors | Benchmark methodology and measurements for non-kernel programs |
| [native-aot-comparison.md](native-aot-comparison.md) | Contributors | Side-by-side Native AOT vs. clang comparison on an x86-64 host |
| [kernel-direct-cil.md](kernel-direct-cil.md) | Contributors (historical) | Original study that motivated Rilica |
| `eng/package/**/README.md` | NuGet package users | Concise installation and getting-started pages displayed on nuget.org |

### Guidelines for `README.md`

- **Prioritize common user workflows.** Assume users install the NuGet `.NET tool` (which bundles the musl and
  `libc++` sysroot) and want to build existing C, C++, or Rust libraries and programs. Keep repository-only setup
  (such as `eng/musl/build.sh`) under `Building` and link to `docs/usage.md`.
- **Keep `Highlights` punchy.** Retain concrete numbers and real-world project results (benchmarks, binary size,
  startup time, tested projects), and leave exhaustive syscall/feature lists to `docs/support-status.md`.
- **Preserve practical Usage examples.** `README.md` intentionally overlaps with `docs/usage.md` so readers and coding
  agents can get started immediately without opening multiple files.
- **Separate Documentation index links.** Group user guides separately from internals and contributor docs.

## Separating user-facing docs from internal design

Keep user-facing documentation and internal design strictly separated:

- **User-facing docs** (`README.md`, `docs/usage.md`, `docs/support-status.md`, `eng/package/**/README.md`) cover how
  to use Rilica: CLI options, public APIs, observed behavior, platform differences, and practical limitations.
  - Do not explain compiler/runtime internals in user-facing docs.
  - Do not link from `README.md`, `docs/usage.md`, or `docs/support-status.md` into `docs/design/` for further usage
    details. (Top-level navigation indexes such as `README.md`'s Documentation table may list `docs/design.md`.)
- **Promote user contracts instead of linking to design docs.** When a user needs an API signature, behavior rule, or
  caveat that currently lives only under `docs/design/`, summarize that contract directly in `docs/usage.md` or
  `docs/support-status.md` rather than sending users to internal design files.
- **Design docs** (`docs/design.md` and `docs/design/*.md`) explain how subsystems are built and why. Place detailed
  subsystem docs under `docs/design/` and link them from `docs/design.md`. Design docs may link to `docs/usage.md` or
  `docs/support-status.md` to avoid duplicating CLI flags or support tables.

## Writing style

- **Use clear, concise, standard technical English.** Avoid roundabout, archaic, or overly literary phrasing:

  | Prefer | Avoid |
  |---|---|
  | an Arm64 Linux program | a program of Linux on AArch64 |
  | a host-addressed program / a linear-memory program | a program with addresses of the host / a program with a memory of its own |
  | a precompiled library | a library that is compiled already |
  | a 128-bit value | a number of 128 bits |
  | direct subject-verb statements | filler lead-ins ("what is left is ...", "is what it was", unnecessary "of its own", chained relative clauses) |

- **Tighten wording without losing information.** Never drop technical facts while editing: keep every CLI option,
  symbol/type/method name, error code, numeric measurement, edge case, caveat, and design rationale (*why* and
  *why not*).
- **Prefer direct sentences and scannable structure.** Use active voice, short paragraphs, bullet lists, and tables
  when comparing options or behaviors.
- **Avoid overusing em dashes (`—`).** Prefer commas, parentheses, colons, semicolons, or separate sentences in prose.
  Reserve em dashes for table placeholders (`—` for not applicable) or short list separators where appropriate.

## Terminology and consistency

- **Distinguish compilation targets from host OSes.** Never write ambiguous labels like `Yes (Linux)` that readers can
  misread as "runs only on Linux":
  - **Compilation target:** `Arm64 Linux target` (`aarch64-unknown-linux-musl`) vs. `WebAssembly target`
    (`wasm32-wasip1` / `wasm64`). Use separate columns in summary tables when both targets are compared.
  - **Build host OS:** Where build-wrapper commands (`rilica cc`, `make`, `env`, `cargo`) execute (Linux and macOS;
    WSL on Windows).
  - **Runtime host OS:** Where compiled .NET assemblies execute (Linux, Windows, and macOS).
- **Keep headings and anchors stable.** Avoid renaming headings unless needed. Whenever a heading or file changes,
  update every cross-document link and `#anchor` pointing to it.
- **Keep version references synchronized.** When toolchain or runtime versions change (LLVM, clang, Rust, .NET, musl),
  update `README.md`, `docs/usage.md`, `docs/support-status.md`, `docs/Guidelines.md`, and `eng/package/**/README.md`
  together.
- **Use LF line endings.** All Markdown files must stay LF (matching `.gitattributes`).

## Periodic cleanup checklist

Use this checklist when reviewing and cleaning up `README.md` and `docs/`:

1. **Sync with `main` and implementation:** Check for stale tool versions (clang, LLVM, Rust, .NET), removed or new
   CLI options, and drifted API names or signatures against `src/`.
2. **Verify audience boundaries:** Search `README.md`, `docs/usage.md`, and `docs/support-status.md` for `design/`
   links. Remove any usage-detail links into `docs/design/` and fold required user contracts into `usage.md` or
   `support-status.md`.
3. **Review readability and redundancy:** Tighten wordy paragraphs, remove repeated caveats, and eliminate excessive em
   dashes in prose. Confirm that `README.md` remains scannable for humans while keeping actionable Usage examples for
   both humans and AI agents.
4. **Confirm no information loss:** Check that CLI flags, environment variables, error codes, edge cases, benchmarks,
   and caveats were preserved or intentionally moved to the right document.
5. **Check target vs. OS clarity:** Verify status tables and prose clearly distinguish compilation targets, build hosts,
   and runtime OSes.
6. **Validate links, anchors, and line endings:** Verify all relative file links and `#heading` anchors across
   `README.md` and `docs/**/*.md` resolve with zero broken links, and confirm all edited files use LF line endings.
7. **Self-check guidelines:** Confirm that `docs/documentation-guidelines.md` and `docs/Guidelines.md` follow these
   same rules.
