#!/usr/bin/env bash
# Builds the two kernel assemblies that Rulidot's host starts, unkernel.cil.dll and unkernel.smp.cil.dll, with Rilica
# in place of WebAssembly: Kbuild compiles the kernel to LLVM bitcode, Rilica links it and compiles it to CIL in the
# shape that Rulidot's host loads, and ILRepack puts the parts of the kernel's side that are C# (its CPU for guest
# code, its input, Ethernet and vsock drivers, and the libraries given with --module) and Rilica's runtime helpers
# into the same assembly.
#
#   eng/kernel/rulidot/build.sh --rulidot DIR --unkernel DIR --linux DIR --out DIR [options]
#
#   --rulidot DIR     a checkout of Rulidot: its runtime (the assemblies are made for that build of it), its module
#                     linker (eng/kernel-modules), the kernel's CPU and drivers (kernel/cpu, kernel/modules)
#   --unkernel DIR    unkernel at the commit Rulidot pins, with Rulidot's kernel/patches applied
#   --linux DIR       the Linux tree with unkernel's series applied (and kw_emu.h copied over arch/wasm's)
#   --out DIR         the build's output: DIR/kernel/unkernel.cil.dll and DIR/kernel/unkernel.smp.cil.dll
#   --sections FILE   a kernel file (unkernel.wasm) whose initramfs, command line and data disk the new kernels
#                     carry (its custom sections unkernel.initrd, unkernel.cmdline, unkernel.datadisk)
#   --initrd FILE, --cmdline FILE, --datadisk FILE
#                     those three as files, each in place of the kernel file's
#   --module FILE     a library of C# that is linked into the kernels (repeatable), as Rulidot's
#                     `eng/kernel-modules --module FILE` links one: its hooks of the kernel's initialization
#                     ([KernelInit]) and files of procfs ([ProcFile]), its input driver ([KernelInput])
#   --llvm-bin DIR    where clang and the LLVM tools are (default: where the clang on PATH is)
#   --jobs N          parallel jobs (default: the number of processors)
#   --debug           the lines of the C source, for stack traces (the kernel's own dump of its stack, an
#                     exception that the host reports): the kernel is compiled with clang's -g, and the lines are
#                     inside the assemblies' files, which are about a megabyte larger for them
#   --max-memory N    the most memory, in bytes, that a machine of these kernels has (default: what the kernel's
#                     link says, 1 TiB). With 4294967296 (4 GiB) or less the kernels take the low 32 bits of a
#                     pointer for the address and have no mask to apply, which is a few percent fewer
#                     instructions (docs/kernel.md, Speed); Rulidot gives such a kernel no more (`--mem`)
#   --lto             link-time optimization (`rilica compile --lto`): LLVM links the kernel's modules into one and
#                     optimizes them as one, which is 2.6% fewer instructions, 40% more code and over a minute
#                     more for each kernel (docs/kernel.md, Speed)
#
# Kernel stamps (KBUILD_BUILD_USER, _HOST, _VERSION, _TIMESTAMP, LOCALVERSION) are taken from the environment. With
# --module the build number (KBUILD_BUILD_VERSION) is made of the environment's and of the libraries, so that a
# kernel with libraries is told from one without by its banner, which is what a snapshot is matched by.
#
# A machine runs the result with no kernel file: Rulidot finds kernel/unkernel.cil.dll where it looks for
# kernel/unkernel.wasm, or is told `--kernel DIR/kernel/unkernel.wasm` (a file that need not be there).
#
# It needs what eng/kernel/build.sh needs, and the .NET SDK that builds Rulidot. The assemblies are made for the
# runtime of the checkout as it is: after a change of Rulidot.Runtime's source they are made again (the last two
# steps, seconds), as Rulidot's own are by its eng/update-kernel.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
rulidot= unkernel= linux= out= sections= initrd= cmdline= datadisk= llvm= debug= most= lto= jobs="$(nproc)"
libraries=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --rulidot) rulidot="$2"; shift 2 ;;
    --unkernel) unkernel="$2"; shift 2 ;;
    --linux) linux="$2"; shift 2 ;;
    --out) out="$2"; shift 2 ;;
    --sections) sections="$2"; shift 2 ;;
    --initrd) initrd="$2"; shift 2 ;;
    --cmdline) cmdline="$2"; shift 2 ;;
    --datadisk) datadisk="$2"; shift 2 ;;
    --module) libraries+=("$(realpath "$2")"); shift 2 ;;
    --llvm-bin) llvm="$2"; shift 2 ;;
    --jobs) jobs="$2"; shift 2 ;;
    --debug) debug=1; shift ;;
    --max-memory) most="$2"; shift 2 ;;
    --lto) lto=1; shift ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
[[ -n "$rulidot" && -n "$unkernel" && -n "$linux" && -n "$out" ]] || { sed -n '2,44p' "${BASH_SOURCE[0]}" >&2; exit 2; }
rulidot="$(realpath "$rulidot")"; unkernel="$(realpath "$unkernel")"; linux="$(realpath "$linux")"; out="$(realpath -m "$out")"
llvm="$(realpath "${llvm:-$(dirname "$(readlink -f "$(command -v clang)")")}")"
mkdir -p "$out/kernel" "$out/cpu/up" "$out/cpu/smp" "$out/parts"

# Rulidot's side: its runtime, the module linker, and the assemblies of the kernel's CPU and drivers
dotnet build "$rulidot/eng/kernel-modules" -c Release -v quiet --nologo
modules="$rulidot/eng/kernel-modules/bin/Release/net10.0"
providers=("$modules/Rulidot.Kernel.Cpu.dll" "$modules/Rulidot.Kernel.Modules.dll")
for file in "$modules/KernelModules.dll" "$modules/Rulidot.Runtime.dll" "${providers[@]}"; do
  [[ -f "$file" ]] || { echo "$file was not built" >&2; exit 1; }
done

# Rilica's side: the tool, and the helpers its code calls
dotnet build "$root/src/Rilica.Cli" -c Release -v quiet --nologo
dotnet build "$root/src/Rilica.Runtime" -c Release -v quiet --nologo
rid="$(dotnet --info | sed -n 's/^ *RID: *//p' | head -1)"
rilica=(dotnet "$root/src/Rilica.Cli/bin/Release/net10.0/$rid/rilica.dll")
helpers="$root/src/Rilica.Runtime/bin/Release/net10.0/Rilica.Runtime.dll"

# The libraries of C#: the providers that open their hooks and their input driver (the driver's follows the standard
# one's, and so takes its place), and the hooks as the C of the kernel's side has them
glue=("$root/eng/kernel/rulidot/modules.c")
beside=()
rm -rf "$out/modules"
if [[ ${#libraries[@]} -gt 0 ]]; then
  "${rilica[@]}" modules "${libraries[@]}" --api "$modules/Rulidot.Kernel.Modules.dll" --output "$out/modules"
  for file in Rulidot.Kernel.Hooks.dll Rulidot.Kernel.InputFactory.dll; do
    [[ ! -f "$out/modules/$file" ]] || providers+=("$out/modules/$file")
  done
  [[ ! -f "$out/modules/hooks.h" ]] || glue+=("$out/modules/hooks.h" "$root/eng/kernel/rulidot/hooks.c")
  for library in "${libraries[@]}"; do
    beside+=("/lib:$(dirname "$library")")
  done
  KBUILD_BUILD_VERSION="$({ printf '%s\n' "${KBUILD_BUILD_VERSION:-}"; cat "$out/modules/hooks.h" 2>/dev/null || true
    sha256sum "${libraries[@]}" | cut -d' ' -f1; } | sha256sum | cut -c1-12)"
  export KBUILD_BUILD_VERSION
fi
provide=()
for provider in "${providers[@]}"; do
  provide+=(--provider "$provider")
done

# The CPU contract's imports, which the module linker generates from the kernel's header, with the functions by
# which the host speaks with the parts of the kernel's side (modules.c) and what runs the libraries' hooks
# (hooks.c, after their list): one object, as bitcode, for each kernel
dotnet "$modules/KernelModules.dll" --emit-cpu "$unkernel/include/kw_emu.h" "$out/cpu/imports.c"
cat "$out/cpu/imports.c" "${glue[@]}" > "$out/cpu/cpu.c"
cc=("$llvm/clang" --target=wasm64-unknown-unknown -O2 -ffreestanding -fno-builtin -nostdlib -Wall -Werror
  -I "$unkernel/include" ${debug:+-g} -c -emit-llvm "$out/cpu/cpu.c")
"${cc[@]}" -o "$out/cpu/up/cpu.o"
"${cc[@]}" -matomics -mbulk-memory -o "$out/cpu/smp/cpu.o"
for variant in up smp; do
  rm -f "$out/cpu/$variant/libcpu.a"
  "$llvm/llvm-ar" rcsD "$out/cpu/$variant/libcpu.a" "$out/cpu/$variant/cpu.o"
done

# What the kernels carry for their host beside themselves
custom=()
for part in initrd cmdline datadisk; do
  file="${!part}"
  if [[ -z "$file" && -n "$sections" ]]; then
    file="$out/parts/$part"
    "${rilica[@]}" section "$sections" "unkernel.$part" -o "$file"
  fi
  [[ -z "$file" ]] || custom+=(--custom-section "unkernel.$part=$(realpath "$file")")
done

# ILRepack is Rulidot's own tool for this (its dotnet-tools.json), run from its checkout
runtime="$(dotnet --list-runtimes | sed -n 's/^Microsoft\.NETCore\.App \(10\.[^ ]*\) \[\(.*\)\]$/\2\/\1/p' | tail -1)"
[[ -d "$runtime" ]] || { echo "the .NET 10 runtime's directory was not found (dotnet --list-runtimes)" >&2; exit 1; }
(cd "$rulidot" && dotnet tool restore >/dev/null)

build() {
  local variant="$1" name="$2"; shift 2
  "$root/eng/kernel/build.sh" --linux "$linux" --fake-llvm "$unkernel/kernel/tools/fake-llvm" --out "$out/$variant" \
    --kwemu "$out/cpu/$variant/libcpu.a" --llvm-bin "$llvm" --jobs "$jobs" ${debug:+--debug embedded} "$@" --assembly "$out/$variant/$name.input.dll" -- \
    --host rulidot --rulidot-runtime "$modules/Rulidot.Runtime.dll" \
    "${provide[@]}" "${custom[@]}" ${most:+--max-memory "$most"} ${lto:+--lto}
  # ILRepack names the assembly after its output without the last extension. Rulidot's saved assemblies are named
  # as their files, the extension included (unkernel.cil.dll): an application that links a kernel in refers to it
  # by that name. So the output has one extension more, and is renamed
  (cd "$rulidot" && dotnet tool run ilrepack "/out:$out/kernel/$name.cil.dll.tmp" "/lib:$runtime" "/lib:$modules" \
    "${beside[@]}" "$out/$variant/$name.input.dll" "$helpers" "${providers[@]}" "${libraries[@]}" >/dev/null)
  mv "$out/kernel/$name.cil.dll.tmp" "$out/kernel/$name.cil.dll"

  # (What ILRepack writes of the lines of the C# parts when the kernel has none in its file. With --debug the
  # kernel's lines are inside its file, and ILRepack puts those of the parts there with them)
  rm -f "$out/kernel/$name.cil.dll.pdb" "$out/kernel/$name.cil.pdb"
  echo "built $out/kernel/$name.cil.dll"
}
build up unkernel
build smp unkernel.smp --smp
