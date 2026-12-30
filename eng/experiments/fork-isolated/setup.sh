set -euo pipefail
export R="$(cd ../../.. && pwd)"
export CLI="${CLI:-$R/src/Rilica.Cli/bin/Release/net10.0/linux-x64}"
export S="${S:-${RILICA_MUSL_SYSROOT:-$R/artifacts/musl-sysroot/aarch64}}"
if [[ ! -f "$CLI/Rilica.Compiler.dll" || ! -f "$S/lib/libc.a" ]]; then
    echo "Build the Release CLI and the musl sysroot first (see README.md)." >&2
    exit 1
fi
export LD_LIBRARY_PATH="$CLI:${LD_LIBRARY_PATH:-}"
ccargs=(--target=aarch64-unknown-linux-musl -nostdinc -isystem "$S/include" -isystem "$(clang -print-resource-dir)/include" -fno-discard-value-names -emit-llvm -c)
mkdir -p work
