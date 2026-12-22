#!/usr/bin/env bash
# Makes the directory of tools that a kernel's build runs for Rilica. Kbuild runs every tool through unkernel's
# wrapper (kernel/tools/fake-llvm), which finds the real ones in the directory that REAL_LLVM names. This is that
# directory:
#
#   clang         the real clang, with -emit-llvm for a compilation of C for WebAssembly: the object is LLVM bitcode
#   wasm-ld       `rilica ld`: the linker
#   llvm-objcopy  the real one, but a copy where its input is the linker's output (a bundle of bitcode)
#   llvm-nm       the real one, but `rilica nm` for the linker's output
#   the rest      the real tools
#
#   eng/kbuild/setup-toolchain.sh DIR [LLVM_BIN]
#
# LLVM_BIN is where the real tools are (default: where the clang on PATH is). RILICA is the command that runs the
# rilica tool (default: this repository's, built for Release, by `dotnet`).
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
dir="$(realpath -m "${1:?usage: setup-toolchain.sh DIR [LLVM_BIN]}")"
llvm="${2:-$(dirname "$(readlink -f "$(command -v clang)")")}"
llvm="$(realpath "$llvm")"
[[ -x "$llvm/clang" ]] || { echo "no clang in $llvm" >&2; exit 1; }

if [[ -z "${RILICA:-}" ]]; then
  rid="$(dotnet --info | sed -n 's/^ *RID: *//p' | head -1)"
  dll="$root/src/Rilica.Cli/bin/Release/net10.0/$rid/rilica.dll"
  # (always: a build that is up to date takes a moment, and a stale tool would link the kernel)
  dotnet build "$root/src/Rilica.Cli" -c Release -v quiet --nologo >&2
  RILICA="dotnet $dll"
fi

mkdir -p "$dir"
for tool in llvm-ar llvm-objdump llvm-ranlib llvm-readelf llvm-strip ld.lld; do
  [[ -e "$llvm/$tool" ]] && ln -sfn "$llvm/$tool" "$dir/$tool"
done

cat > "$dir/clang" <<SCRIPT
#!/bin/sh
# Made by Rilica's eng/kbuild/setup-toolchain.sh.
# A compilation of a C file to an object for WebAssembly stops at LLVM IR: the object is bitcode. Assembly
# (-S, which Kbuild reads constants from), preprocessing, linking, files of assembly, the objects that Kbuild
# reads the target's format from (scripts/mod) and compilations for another target (a vDSO) are as they were.
wasm= object= source= other=
for argument in "\$@"; do
  case "\$argument" in
    --target=wasm*) wasm=1 ;;
    -c) object=1 ;;
    -S|-E) other=1 ;;
    *scripts/mod/*) other=1 ;;
    *.c) source=1 ;;
  esac
done
if [ -n "\$wasm" ] && [ -n "\$object" ] && [ -n "\$source" ] && [ -z "\$other" ]; then
  exec "$llvm/clang" "\$@" -emit-llvm
fi
exec "$llvm/clang" "\$@"
SCRIPT

cat > "$dir/wasm-ld" <<SCRIPT
#!/bin/sh
# Made by Rilica's eng/kbuild/setup-toolchain.sh.
exec $RILICA ld "\$@"
SCRIPT

cat > "$dir/llvm-objcopy" <<SCRIPT
#!/bin/sh
# Made by Rilica's eng/kbuild/setup-toolchain.sh.
# The linker's output is a bundle of bitcode, which has none of the sections that a build strips of an object:
# "objcopy BUNDLE OUTPUT" is a copy, and anything else is the real tool's.
input= output=
for argument in "\$@"; do
  input="\$output"
  output="\$argument"
done
if [ -n "\$input" ] && [ -f "\$input" ] && head -c 24 "\$input" | grep -q '^rilica\.link/' 2>/dev/null; then
  [ "\$input" -ef "\$output" ] || cp -f "\$input" "\$output"
  exit 0
fi
exec "$llvm/llvm-objcopy" "\$@"
SCRIPT

cat > "$dir/llvm-nm" <<SCRIPT
#!/bin/sh
# Made by Rilica's eng/kbuild/setup-toolchain.sh.
# The symbols of the linker's output with the addresses the link gave them; of anything else, the real tool's.
for argument in "\$@"; do
  file="\$argument"
done
if [ -f "\$file" ] && head -c 24 "\$file" | grep -q '^rilica\.link/' 2>/dev/null; then
  exec $RILICA nm "\$file"
fi
exec "$llvm/llvm-nm" "\$@"
SCRIPT

chmod +x "$dir/clang" "$dir/wasm-ld" "$dir/llvm-objcopy" "$dir/llvm-nm"
echo "$dir"
