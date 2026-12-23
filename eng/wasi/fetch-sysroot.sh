#!/bin/sh
# Fetches the C library that the tests of whole programs are linked with: the sysroot of wasi-sdk, which has
# wasi-libc as archives of bitcode (lib/wasm32-wasip1/llvm-lto). It goes to artifacts/wasi-sysroot, where the tests
# look for it; RILICA_WASI_SYSROOT names another.
set -eu

version=25
release="https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-$version/wasi-sysroot-$version.0.tar.gz"
target="$(cd "$(dirname "$0")/../.." && pwd)/artifacts/wasi-sysroot"

if [ -d "$target/wasi-sysroot-$version.0/lib/wasm32-wasip1/llvm-lto" ]; then
    echo "$target/wasi-sysroot-$version.0 is there already"
    exit 0
fi

mkdir -p "$target"
echo "Fetching $release"
curl --fail --location --retry 3 --output "$target/sysroot.tar.gz" "$release"
tar -xzf "$target/sysroot.tar.gz" -C "$target"
rm "$target/sysroot.tar.gz"
echo "The sysroot is in $target/wasi-sysroot-$version.0"
