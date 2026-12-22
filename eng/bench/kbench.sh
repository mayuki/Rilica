#!/usr/bin/env bash
# Measures a kernel's own work on Rulidot's host: kbench.c, a program for the guest that times system calls, page
# faults, pipes, processes and files, is run in the base shell of each subject, several times in turns.
#
#   eng/bench/kbench.sh [--runs N] [--clang CLANG] LABEL=COMMAND [LABEL=COMMAND ...]
#
#   eng/bench/kbench.sh own="rulidot --kernel A/unkernel.wasm" rilica="rulidot --kernel B/unkernel.wasm"
#   eng/bench/kbench.sh --runs 9 up=./Rulidot.Cli smp="./Rulidot.Cli --cpus 2"
#
# A COMMAND is Rulidot's CLI with what chooses the kernel (--kernel, --cpus; or a Native AOT executable, which has
# its kernel linked in). For each value it prints every subject's least and median nanoseconds per operation, and
# the ratio of its least to the first subject's; the last lines are the geometric means of those ratios, and of the
# ratios of the medians.
#
# One run differs from the next by several percent (a process is fast or slow as a whole, by where its memory
# happens to lie), and one build of an executable from another by as much: the least and the median can disagree,
# and differences of a few percent are not told by this. kbench.c is compiled for the guest by
# clang (the AArch64 target) and linked by lld, with no C library.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
runs=5 clang="${CLANG:-clang}"
subjects=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --runs) runs="$2"; shift 2 ;;
    --clang) clang="$2"; shift 2 ;;
    *=*) subjects+=("$1"); shift ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
[[ ${#subjects[@]} -gt 0 ]] || { sed -n '2,16p' "${BASH_SOURCE[0]}" >&2; exit 2; }

work="$(mktemp -d)"
trap 'rm -rf "${work:?}"' EXIT
mkdir "$work/guest"
"$clang" --target=aarch64-linux-gnu -O2 -ffreestanding -fno-builtin -nostdlib -static -fuse-ld=lld \
  -o "$work/guest/kbench" "$here/kbench.c"

for ((run = 0; run < runs; run++)); do
  # Each round begins with another subject: whatever the machine does to the first or the last, it does to each
  for ((k = 0; k < ${#subjects[@]}; k++)); do
    subject="${subjects[$(((run + k) % ${#subjects[@]}))]}"
    label="${subject%%=*}"
    # shellcheck disable=SC2086 # (the command is words)
    (cd "$work" && ${subject#*=} --distro none --no-net --timeout 600 --mount "$work/guest:/mnt/kb:ro" --exec /mnt/kb/kbench 2>/dev/null) |
      awk -v label="$label" '/^# measured/ { measured = 1; next } measured && NF == 2 && $2 ~ /^[0-9]+$/ { print label, $1, $2 }' >> "$work/values"
  done
done

labels="$(printf '%s\n' "${subjects[@]%%=*}" | paste -sd' ')"
sort -k1,1 -k2,2 -k3,3n "$work/values" > "$work/sorted"
awk -v labels="$labels" -v runs="$runs" '
  # (the values as the program printed them, for their order; then by subject and name, least first)
  NR == FNR { if (!($2 in seen)) { seen[$2] = 1; order[++names] = $2 } next }
  { key = $1 SUBSEP $2; n[key]++; value[key, n[key]] = $3 }
  END {
    count = split(labels, label, " ")
    printf "%-10s", ""
    for (s = 1; s <= count; s++) printf "%28s", label[s]
    printf "\n%-10s", ""
    for (s = 1; s <= count; s++) printf "%28s", "least  median  ratio"
    printf "   (ns for an operation, of %d runs)\n", runs
    for (i = 1; i <= names; i++) {
      printf "%-10s", order[i]
      base = value[label[1], order[i], 1]
      first = label[1] SUBSEP order[i]
      middle = (first in n) ? value[first, int((n[first] + 1) / 2)] : 0
      for (s = 1; s <= count; s++) {
        key = label[s] SUBSEP order[i]
        if (!(key in n)) { printf "%28s", "-"; continue }
        least = value[key, 1]; median = value[key, int((n[key] + 1) / 2)]
        ratio = base > 0 ? least / base : 0
        if (ratio > 0) { logs[s] += log(ratio); ratios[s]++ }
        if (middle > 0) medians[s] += log(median / middle)
        printf "%13d %7d %5.2fx", least, median, ratio
      }
      printf "\n"
    }
    printf "%-10s", "geomean"
    for (s = 1; s <= count; s++) printf "%27.2fx", ratios[s] ? exp(logs[s] / ratios[s]) : 0
    printf "\n%-10s", "of medians"
    for (s = 1; s <= count; s++) printf "%27.2fx", ratios[s] ? exp(medians[s] / ratios[s]) : 0
    printf "\n"
  }' "$work/values" "$work/sorted"
