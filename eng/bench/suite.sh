#!/usr/bin/env bash
# Runs Rulidot's own benchmark suite (its eng/bench: start-up, integer and SIMD kernels, system calls, the shell,
# Redis, Node.js, PostgreSQL, ...) on Rulidot's own kernel and on Rilica's in turns, for one CPU engine and one kind
# of executable at a time: what tells whether a machine is slower with this kernel than with the one compiled from
# WebAssembly.
#
#   eng/bench/suite.sh --rulidot DIR --kernels DIR --work DIR [options] [-- arguments of Rulidot's runner]
#
#   --rulidot DIR      a checkout of Rulidot; its HEAD is what is measured, and its kernel/ the kernel compared with
#   --kernels DIR      unkernel.cil.dll and unkernel.smp.cil.dll of eng/kernel/rulidot/build.sh (its OUT/kernel),
#                      made for that commit of Rulidot
#   --work DIR         where the two copies of the checkout, their builds and the results are kept. Not under a
#                      checkout of Rulidot: a machine takes the first kernel/unkernel.wasm above where it runs
#   --engine NAME      the CPU for guest code: jit (default), il or interpreter
#   --executable KIND  apphost (default: CoreCLR, the kernel precompiled by crossgen2, as Rulidot's containers have
#                      it and its command-line tool with --precompile) or aot (Native AOT, the kernels linked in;
#                      not with the il engine)
#   --no-precompile    with apphost: the kernel's assembly compiled by the JIT, as the command-line tool has it
#                      without --precompile
#   --cpus N           guest CPUs; more than one is the SMP kernel (default: what each workload asks for, mostly one)
#   --profile HOW      the profile that a Native AOT executable is compiled with (static PGO, Rulidot's eng/aot-pgo):
#                      each (default: made again for each kernel, by this commit's code), shipped (the checkout's
#                      eng/aot-pgo.mibc for both, which was counted on Rulidot's own kernel) or none
#
#   eng/bench/suite.sh ... -- --tier check --rounds 5
#   eng/bench/suite.sh ... --engine interpreter --executable aot -- --workloads osb,kb,shell --rounds 3
#
# What follows -- goes to the runner (RULIDOT/eng/bench/README.md: --tier, --workloads, --rounds, --timeout-scale,
# -v). The results of a run are in WORK/results/ENGINE-EXECUTABLE[-jitted][-Ncpu]-TIME: report.md has every value's
# median for both kernels and the ratio of this kernel's to Rulidot's own (the first column is Rulidot's own).
#
# The two copies are worktrees of the checkout's HEAD, WORK/own and WORK/rilica, alike but for kernel/: the second
# has the two assemblies and no kernel file, so its machines run on the assemblies alone. Both get the patches of
# eng/bench/rulidot (what Rulidot needs changed to run its containers without a kernel file), and each is built by
# the runner. The runner is the second copy's, which needs no kernel file for the working tree it is in.
#
# It needs what Rulidot's runner needs (the .NET SDK, git; gcc-aarch64-linux-gnu and libc6-dev-arm64-cross for the
# guest's tools, or they are built in a guest), and the network for the images.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
rulidot= kernels= work= engine=jit executable=apphost precompile=1 cpus= profile=each
while [[ $# -gt 0 ]]; do
  case "$1" in
    --rulidot) rulidot="$2"; shift 2 ;;
    --kernels) kernels="$2"; shift 2 ;;
    --work) work="$2"; shift 2 ;;
    --engine) engine="$2"; shift 2 ;;
    --executable) executable="$2"; shift 2 ;;
    --no-precompile) precompile=; shift ;;
    --cpus) cpus="$2"; shift 2 ;;
    --profile) profile="$2"; shift 2 ;;
    --) shift; break ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
[[ -n "$rulidot" && -n "$kernels" && -n "$work" ]] || { sed -n '2,38p' "${BASH_SOURCE[0]}" >&2; exit 2; }
case "$engine" in jit|il|interpreter) ;; *) echo "--engine jit|il|interpreter" >&2; exit 2 ;; esac
case "$executable" in apphost|aot) ;; *) echo "--executable apphost|aot" >&2; exit 2 ;; esac
case "$profile" in each|shipped|none) ;; *) echo "--profile each|shipped|none" >&2; exit 2 ;; esac
[[ "$executable" != aot || "$engine" != il ]] || { echo "a Native AOT executable cannot run the il engine" >&2; exit 2; }
[[ "$executable" != aot || -n "$precompile" ]] || { echo "--no-precompile is for apphost: a Native AOT executable has its kernels compiled ahead" >&2; exit 2; }
rulidot="$(realpath "$rulidot")"; kernels="$(realpath "$kernels")"; work="$(realpath -m "$work")"
for name in unkernel.cil.dll unkernel.smp.cil.dll; do
  [[ -f "$kernels/$name" ]] || { echo "no $kernels/$name" >&2; exit 1; }
done
dir="$work"
while :; do
  for file in "$dir/kernel/unkernel.wasm" "$dir/artifacts/unkernel.wasm"; do
    [[ ! -f "$file" ]] || { echo "$work is under $dir, whose $(basename "$(dirname "$file")")/unkernel.wasm its machines would take" >&2; exit 1; }
  done
  [[ "$dir" != / ]] || break
  dir="$(dirname "$dir")"
done
own="$work/own" rilica="$work/rilica"
mkdir -p "$work"

# The two copies: worktrees of the checkout's HEAD, with the patches, and this kernel in the second
commit="$(git -C "$rulidot" rev-parse HEAD)"
for copy in "$own" "$rilica"; do
  [[ -e "$copy/.git" ]] || git -C "$rulidot" worktree add --detach "$copy" "$commit" > /dev/null
  [[ "$(git -C "$copy" rev-parse HEAD)" == "$commit" ]] || { echo "$copy is not at $commit, the checkout's HEAD: remove it (git worktree remove) or name another --work" >&2; exit 1; }
  for patch in "$here"/rulidot/*.patch; do
    # (applied already where it applies in reverse; a patch that Rulidot has by now applies neither way and is left)
    if git -C "$copy" apply --check "$patch" 2> /dev/null; then git -C "$copy" apply "$patch"
    elif ! git -C "$copy" apply --reverse --check "$patch" 2> /dev/null; then echo "suite.sh: $(basename "$patch") does not apply to $copy, left out" >&2
    fi
  done
done
rm -f "$rilica/kernel/unkernel.wasm"
for name in unkernel.cil.dll unkernel.smp.cil.dll; do
  cmp -s "$kernels/$name" "$rilica/kernel/$name" || cp "$kernels/$name" "$rilica/kernel/$name"
done

# The kernel that each copy's machines run, by its own word: the linker's name is in the banner
banner() {
  dotnet build "$1/src/Rulidot.Cli" -c Release -v quiet --nologo > "$work/build.log" 2>&1 || { tail -30 "$work/build.log" >&2; exit 1; }
  (cd "$1" && "$(ls -d src/Rulidot.Cli/bin/Release/net*/ | tail -1)Rulidot.Cli" --distro none --no-net --exec 'cat /proc/version' 2> /dev/null)
}
banner "$own" > "$work/own.banner"
banner "$rilica" > "$work/rilica.banner"
echo "suite.sh: Rulidot $commit"
echo "suite.sh: own     $(cat "$work/own.banner")"
echo "suite.sh: rilica  $(cat "$work/rilica.banner")"
grep -q Rilica "$work/rilica.banner" || { echo "$rilica does not run a kernel of Rilica's (were the assemblies made for this commit of Rulidot?)" >&2; exit 1; }
! grep -q Rilica "$work/own.banner" || { echo "$own runs a kernel of Rilica's" >&2; exit 1; }

# The profile of a Native AOT executable is of the kernel it was counted on: each copy's is made again by the
# copy's own code and kernels (Rulidot's eng/aot-pgo.cs, as its eng/update-kernel runs it), once
if [[ "$executable" == aot && "$profile" == each ]]; then
  for copy in "$own" "$rilica"; do
    stamp="$(cat "$copy"/kernel/unkernel.cil.dll "$copy"/kernel/unkernel.smp.cil.dll | sha256sum | cut -c1-16)"
    if [[ "$(cat "$copy/artifacts/aot-pgo/made" 2> /dev/null)" != "$stamp" ]]; then
      echo "suite.sh: the profile of $copy (eng/aot-pgo.cs)"
      (cd "$copy" && dotnet run --file eng/aot-pgo.cs -c Release) > "$work/$(basename "$copy").profile.log" 2>&1 \
        || { tail -30 "$work/$(basename "$copy").profile.log" >&2; exit 1; }
      echo "$stamp" > "$copy/artifacts/aot-pgo/made"
    fi
  done
fi
[[ "$executable" != aot || "$profile" != none ]] || export RulidotAotPgo=false

# The two subjects of the run; the first is what the report's ratios are to
name="$engine-$executable" options=
[[ -n "$precompile" ]] || { name="$name-jitted"; options=', "precompile": false'; }
name="$name${cpus:+-${cpus}cpu}"
mkdir -p "$work/subjects" "$work/results"
cat > "$work/subjects/$name.json" <<JSON
{
  "subjects": [
    { "id": "own.$name", "label": "Rulidot's own kernel", "build": "dir:$own", "engine": "$engine", "executable": "$executable"$options },
    { "id": "rilica.$name", "label": "Rilica's kernel", "build": "worktree", "engine": "$engine", "executable": "$executable"$options }
  ]
}
JSON
out="$work/results/$name-$(date -u +%Y%m%d-%H%M%S)"
cd "$rilica"
exec dotnet run --project eng/bench -c Release -- run --subjects "$work/subjects/$name.json" ${cpus:+--cpus "$cpus"} --out "$out" "$@"
