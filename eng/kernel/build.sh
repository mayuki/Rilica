#!/usr/bin/env bash
# Builds a kernel of the unkernel port (arch/wasm) with Rilica in place of WebAssembly: Kbuild compiles the C files
# to LLVM bitcode, `rilica ld` links by the kernel's linker script, and `rilica compile` makes the assembly.
#
#   eng/kernel/build.sh --linux DIR --fake-llvm DIR --out DIR [options]
#
#   --linux DIR      the Linux tree with unkernel's series (and Rulidot's patches to it) applied
#   --fake-llvm DIR  unkernel's kernel/tools/fake-llvm, the wrapper Kbuild runs its tools through
#   --out DIR        the build's output; the assembly is DIR/unkernel.cil.dll (unkernel.smp.cil.dll with --smp)
#   --smp            the kernel for several CPUs (kw_defconfig with kw_smp.config; atomic operations as such, and the
#                    state as an object, so that each CPU is an instance of the kernel's code on one memory)
#   --kwemu FILE     the archive that answers the contract with the kernel's CPU, as bitcode (default: none,
#                    the kernel's own stub)
#   --llvm-bin DIR   where clang and the LLVM tools are (default: where the clang on PATH is)
#   --jobs N         parallel jobs (default: the number of processors)
#   --import M=T,A   passed to `rilica compile`: bind an import module to a type of the host (repeatable)
#   --assembly FILE  the assembly to write (default: DIR/unkernel.cil.dll, or DIR/unkernel.smp.cil.dll)
#   --debug KIND     the lines of the C source, for stack traces: the kernel is compiled with clang's -g, and
#                    `rilica compile --debug KIND` writes the lines (portable: a .pdb beside the assembly;
#                    embedded: inside the assembly's file). The kernel's code is the same with it and without
#   -- ARGS          everything after it is passed to `rilica compile` (--host rulidot ..., eng/kernel/rulidot/build.sh)
#
# Kernel stamps (KBUILD_BUILD_USER, _HOST, _VERSION, _TIMESTAMP, LOCALVERSION) are taken from the environment.
#
# It needs what a kernel build needs (make, gcc for the host tools, flex, bison, bc, perl, python3 for unkernel's
# wrapper), clang with the WebAssembly target, and the .NET SDK.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
linux= fake= out= smp= kwemu= llvm= assembly= debug= jobs="$(nproc)"
imports=() compile=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --linux) linux="$2"; shift 2 ;;
    --fake-llvm) fake="$2"; shift 2 ;;
    --out) out="$2"; shift 2 ;;
    --smp) smp=1; shift ;;
    --kwemu) kwemu="$2"; shift 2 ;;
    --llvm-bin) llvm="$2"; shift 2 ;;
    --jobs) jobs="$2"; shift 2 ;;
    --import) imports+=(--import "$2"); shift 2 ;;
    --assembly) assembly="$2"; shift 2 ;;
    --debug) debug="$2"; shift 2 ;;
    --) shift; compile=("$@"); break ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
[[ -n "$linux" && -n "$fake" && -n "$out" ]] || { sed -n '2,29p' "${BASH_SOURCE[0]}" >&2; exit 2; }
linux="$(realpath "$linux")"; fake="$(realpath "$fake")"; out="$(realpath -m "$out")"
[[ -z "$kwemu" ]] || kwemu="$(realpath "$kwemu")"
# Kbuild links the host's own tools with -fuse-ld=lld when LLVM is set, and gcc looks for ld.lld on PATH: where
# --llvm-bin names the tools, that is where it is
[[ -z "$llvm" ]] || export PATH="$(realpath "$llvm"):$PATH"

case "$debug" in
  "") ;;
  portable|embedded)
    # In the environment, where the architecture's Makefile adds its own flags to it: on make's command line it
    # would be in their place. And not CONFIG_DEBUG_INFO, which is for DWARF in an ELF file and what reads that
    export KCFLAGS="${KCFLAGS:+$KCFLAGS }-g" ;;
  *) echo "--debug takes portable or embedded" >&2; exit 2 ;;
esac

mkdir -p "$out"
toolchain="$("$root/eng/kbuild/setup-toolchain.sh" "$out/.rilica-toolchain" ${llvm:+"$llvm"})"
rilica="$(sed -n 's/^exec \(.*\) ld "\$@"$/\1/p' "$toolchain/wasm-ld")"

make=(make -C "$linux" O="$out" ARCH=wasm LLVM="$fake/" REAL_LLVM="$toolchain/"
  CROSS_COMPILE=wasm64-unknown-unknown- HOSTCC=gcc KWEMU="$kwemu")
configs=(kw_defconfig)
[[ -z "$smp" ]] || configs+=(kw_smp.config)
if [[ ! -f "$out/.config" ]]; then
  "${make[@]}" "${configs[@]}"
fi

"${make[@]}" -j"$jobs" vmlinux

[[ -n "$assembly" ]] || assembly="$out/unkernel${smp:+.smp}.cil.dll"
assembly="$(realpath -m "$assembly")"
$rilica compile "$out/vmlinux" -o "$assembly" --assembly-name "unkernel${smp:+.smp}.cil" --namespace Kernel \
  ${smp:+--state instance} ${debug:+--debug "$debug"} "${imports[@]}" "${compile[@]}" --verbose
echo "built $assembly"
