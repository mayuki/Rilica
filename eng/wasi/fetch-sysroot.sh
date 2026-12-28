#!/bin/sh
# Fetches the C library that the tests of whole programs are linked with: the sysroot of wasi-sdk, which has
# wasi-libc as archives of bitcode (lib/wasm32-wasip1/llvm-lto). It goes to artifacts/wasi-sysroot, where the tests
# look for it; RILICA_WASI_SYSROOT names another.
set -eu

version=25
sha256=d09c62c18efcddffe4b2fdd8c5830109cc8e36130cdbc9acdc0bd1b204c942bb
release="https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-$version/wasi-sysroot-$version.0.tar.gz"
target="$(cd "$(dirname "$0")/../.." && pwd)/artifacts/wasi-sysroot"

if [ -d "$target/wasi-sysroot-$version.0/lib/wasm32-wasip1/llvm-lto" ]; then
    echo "$target/wasi-sysroot-$version.0 is there already"
    exit 0
fi

mkdir -p "$target"
echo "Fetching $release"
curl --fail --location --retry 3 --output "$target/sysroot.tar.gz" "$release"

# (macOS has shasum, Linux and Git Bash have sha256sum)
if command -v sha256sum > /dev/null; then
    actual="$(sha256sum < "$target/sysroot.tar.gz")"
else
    actual="$(shasum -a 256 < "$target/sysroot.tar.gz")"
fi

if [ "${actual%% *}" != "$sha256" ]; then
    echo "The archive is not the one this script was written for (SHA-256 $sha256)" >&2
    exit 1
fi

tar -xzf "$target/sysroot.tar.gz" -C "$target"
rm "$target/sysroot.tar.gz"
echo "The sysroot is in $target/wasi-sysroot-$version.0"
