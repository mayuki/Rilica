#!/usr/bin/env bash
# Measures a kernel's own work on Rulidot's host: kbench.c, a program for the guest that times system calls, page
# faults, pipes, processes and files, is run in the base shell of each subject, several times in turns.
#
#   eng/bench/kbench.sh [--runs N] [--count] [--values FILE] [--clang CLANG] LABEL=COMMAND [LABEL=COMMAND ...]
#
#   eng/bench/kbench.sh own="rulidot --kernel A/unkernel.wasm" rilica="rulidot --kernel B/unkernel.wasm"
#   eng/bench/kbench.sh --runs 9 up=./Rulidot.Cli smp="./Rulidot.Cli --cpus 2"
#   eng/bench/kbench.sh --count before="rulidot --kernel A/unkernel.wasm" after="rulidot --kernel B/unkernel.wasm"
#
# A COMMAND is Rulidot's CLI with what chooses the kernel (--kernel, --cpus; or a Native AOT executable, which has
# its kernel linked in). For each value it prints every subject's least and median nanoseconds per operation, and
# the ratio of its least to the first subject's; the last lines are the geometric means of those ratios, and of the
# ratios of the medians.
#
# One run differs from the next by several percent (a process is fast or slow as a whole, by where its memory
# happens to lie), and one build of an executable from another by as much: the least and the median can disagree,
# and differences of a few percent are not told by the times.
#
# --count is for those. Each subject is run through count.c, which reads the processor's counters (Linux, on a
# machine that lets a user read them: perf_event_open), and after the times come the instructions of an operation,
# its cycles, its branches and the branches mispredicted, all in user mode and of every thread of the host: each
# subject's median, how far its runs are apart (the most less the least, as a part of the median), and the ratio
# of its median to the first subject's. The last table is the whole run, the start of the machine and the warm-up
# with it. For most paths the instructions and the branches of two runs are a hundredth of a percent apart, so a
# change of a tenth of a percent shows in them (docs/kernel.md, Speed, has which paths are further apart); the
# cycles are apart as the times are. Instructions are not time: read the branches mispredicted and the cycles
# beside them, over more runs. Three things are otherwise when it counts:
#
# - The times are longer, and are not for comparing with those of a run that is not counted: the counters are
#   saved and restored at every switch of the host's threads, which a virtual machine makes slow (a switch between
#   two processes of the guest took 52,000 ns for 8,000 ns under WSL2).
# - The JIT's tiers are off (DOTNET_TieredCompilation=0, unless the environment has the variable). With them the
#   JIT compiles a method again in the background when it has run for a while, and a path's instructions are tens
#   of percent apart by when that happens. A Native AOT executable has no JIT, and nothing changes for it.
# - The program rests for 20 ms after each line (KBENCH_REST, in milliseconds; kbench.c), so that the line has
#   arrived where it is counted before the next path begins.
#
# --values FILE keeps the values of every run: a line with the subject, the path, the nanoseconds of an operation,
# the operations, and with --count the four counts of the path ("(run)" is the whole run).
#
# kbench.c is compiled for the guest by clang (the AArch64 target) and linked by lld, with no C library; count.c
# by the host's C compiler (HOSTCC, default cc).
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
runs=5 count= values= rest="${KBENCH_REST:-20}" clang="${CLANG:-clang}"
subjects=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --runs) runs="$2"; shift 2 ;;
    --count) count=1; shift ;;
    --values) values="$(realpath -m "$2")"; shift 2 ;;
    --clang) clang="$2"; shift 2 ;;
    *=*) subjects+=("$1"); shift ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
[[ ${#subjects[@]} -gt 0 ]] || { sed -n '2,44p' "${BASH_SOURCE[0]}" >&2; exit 2; }

work="$(mktemp -d)"
trap 'rm -rf "${work:?}"' EXIT
mkdir "$work/guest"
"$clang" --target=aarch64-linux-gnu -O2 -ffreestanding -fno-builtin -nostdlib -static -fuse-ld=lld \
  -o "$work/guest/kbench" "$here/kbench.c"
if [[ -n "$count" ]]; then
  "${HOSTCC:-cc}" -O2 -Wall -Werror -o "$work/count" "$here/count.c"
  # (Before the runs, whose own errors are not shown: this says so where the counters cannot be read)
  "$work/count" true > /dev/null
  # With its tiers, the JIT compiles a method again in the background when it has run for a while, and a path's
  # instructions are tens of percent apart by when that happens: counted, every method is compiled once, in full
  export DOTNET_TieredCompilation="${DOTNET_TieredCompilation:-0}"
fi

for ((run = 0; run < runs; run++)); do
  # Each round begins with another subject: whatever the machine does to the first or the last, it does to each
  for ((k = 0; k < ${#subjects[@]}; k++)); do
    subject="${subjects[$(((run + k) % ${#subjects[@]}))]}"
    label="${subject%%=*}"
    # The subject's own errors are dropped; those of what counts it are not. Counted, the program rests after each
    # line (kbench.c), for the milliseconds that the line may take to arrive
    # shellcheck disable=SC2206 # (the command is words)
    words=(sh -c 'exec "$@" 2>/dev/null' sh ${subject#*=} --distro none --no-net --timeout 600
      --mount "$work/guest:/mnt/kb:ro" --exec "/mnt/kb/kbench${count:+ $rest}")
    [[ -z "$count" ]] || words=("$work/count" "${words[@]}")
    (cd "$work" && "${words[@]}") |
      awk -v label="$label" '
        # A path: its name, the nanoseconds of an operation, the operations; and with --count the four counts
        /^# measured/ { measured = 1; next }
        /^# counted/ { print label, "(run)", 0, 1, $3, $4, $5, $6; next }
        measured && NF >= 3 && $2 ~ /^[0-9]+$/ { print label, $1, $2, $3, $4, $5, $6, $7 }' >> "$work/values"
  done
done

[[ -z "$values" ]] || cp "$work/values" "$values"
labels="$(printf '%s\n' "${subjects[@]%%=*}" | paste -sd' ')"
awk -v labels="$labels" -v runs="$runs" -v count="$count" '
  # The values of a column for a subject and a path, least first, into sorted; a count is of one operation
  function load(column, subject, name,    key, i, j, t) {
    key = subject SUBSEP name
    for (i = 1; i <= n[key]; i++) {
      t = value[column, key, i]
      if (column > 4) t /= value[4, key, i]
      for (j = i - 1; j >= 1 && sorted[j] > t; j--) sorted[j + 1] = sorted[j]
      sorted[j + 1] = t
    }
    return n[key] + 0
  }

  function median(size) { return sorted[int((size + 1) / 2)] }

  function heading(width, columns, what,    s) {
    printf "\n%-12s", ""
    for (s = 1; s <= subjects; s++) printf "%" width "s", label[s]
    printf "\n%-12s", ""
    for (s = 1; s <= subjects; s++) printf "%" width "s", columns
    printf "   (%s, of %d runs)\n", what, runs
  }

  # A row of counts: every subject its median, how far its runs are apart, and the ratio to the first subject
  function counts(column, name, title, unit,    s, size, base, middle, ratio, spread) {
    size = load(column, label[1], name)
    base = size ? median(size) : 0
    printf "%-12s", title
    for (s = 1; s <= subjects; s++) {
      size = load(column, label[s], name)
      if (!size) { printf "%31s", "-"; continue }
      middle = median(size)
      ratio = base > 0 ? middle / base : 0
      if (ratio > 0) { logs[s] += log(ratio); ratios[s]++ }
      spread = middle > 0 ? (sorted[size] - sorted[1]) / middle * 100 : 0
      printf "%15.1f %6.2f%% %6.3fx", middle / unit, spread, ratio
    }
    printf "\n"
  }

  function geomean(width, digits, sums,    s) {
    for (s = 1; s <= subjects; s++) printf "%" (width - 1) "." digits "fx", ratios[s] ? exp(sums[s] / ratios[s]) : 0
    printf "\n"
  }

  {
    if ($2 == "(run)") whole = 1
    else if (!($2 in seen)) { seen[$2] = 1; order[++names] = $2 }
    key = $1 SUBSEP $2
    n[key]++
    for (column = 3; column <= NF; column++) value[column, key, n[key]] = $column + 0
  }

  END {
    subjects = split(labels, label, " ")

    heading(28, "least  median  ratio", count ? "ns for an operation while it is counted" : "ns for an operation")
    for (i = 1; i <= names; i++) {
      size = load(3, label[1], order[i])
      base = size ? sorted[1] : 0
      middle = size ? median(size) : 0
      printf "%-12s", order[i]
      for (s = 1; s <= subjects; s++) {
        size = load(3, label[s], order[i])
        if (!size) { printf "%28s", "-"; continue }
        ratio = base > 0 ? sorted[1] / base : 0
        if (ratio > 0) { logs[s] += log(ratio); ratios[s]++ }
        if (middle > 0) medians[s] += log(median(size) / middle)
        printf "%13d %7d %5.2fx", sorted[1], median(size), ratio
      }
      printf "\n"
    }
    printf "%-12s", "geomean"; geomean(28, 2, logs)
    printf "%-12s", "of medians"; geomean(28, 2, medians)
    if (!count) exit

    titles[5] = "instructions"; titles[6] = "cycles"; titles[7] = "branches"; titles[8] = "mispredicted"
    for (column = 5; column <= 8; column++) {
      split("", logs); split("", ratios)
      heading(31, "median  spread   ratio", titles[column] " for an operation, in user mode")
      for (i = 1; i <= names; i++) counts(column, order[i], order[i], 1)
      printf "%-12s", "geomean"; geomean(31, 3, logs)
    }
    if (whole) {
      heading(31, "median  spread   ratio", "millions in the whole run, in user mode")
      for (column = 5; column <= 8; column++) counts(column, "(run)", titles[column], 1000000)
    }
  }' "$work/values"
