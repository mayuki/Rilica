#!/bin/sh
# Temporary (see .github/workflows/trial.yml)
set -eu
root="$(cd "$(dirname "$0")/.." && pwd)"
rilica="$root/src/Rilica.Cli/bin/Release/net10.0/osx-arm64/rilica"
tests="$root/test/Rilica.Cli.Tests/bin/Release/net10.0/osx-arm64/Rilica.Cli.Tests.dll"
work="$(mktemp -d)"
cd "$work"
case "$1" in
tests)
    RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang RILICA_TESTS_REQUIRE_TOOLCHAIN=1 dotnet exec "$tests" -namespace Rilica.Cli.Tests.Toolchain -noColor -longRunning 60
    ;;
c)
    RILICA="$rilica" "$root/eng/toolchain/check.sh"
    # CMake, with no option that Linux does not need
    curl -fsSL https://github.com/facebook/zstd/releases/download/v1.5.7/zstd-1.5.7.tar.gz | tar xz
    cd zstd-1.5.7
    "$rilica" env cmake -S build/cmake -B out -DCMAKE_BUILD_TYPE=Release > cmake.log 2>&1 || { cat cmake.log; exit 1; }
    "$rilica" env cmake --build out -j3 --target zstd > build.log 2>&1 || { tail -50 build.log; exit 1; }
    cp README.md r.md; out/programs/zstd -q r.md; out/programs/zstd -dc r.md.zst | cmp - README.md; out/programs/zstd --version; ls out/programs | head -40
    # zstd's own Makefile, which asks uname for the system
    "$rilica" make -j3 -C programs zstd > make.log 2>&1 || { tail -50 make.log; exit 1; }
    programs/zstd -dc r.md.zst | cmp - README.md && echo "zstd by make runs"
    ;;
autoconf)
    curl -fsSL https://ftpmirror.gnu.org/hello/hello-2.12.1.tar.gz | tar xz
    (cd hello-2.12.1; time "$rilica" env ./configure > c.log 2>&1 || { tail -40 c.log; tail -80 config.log; exit 1; }; grep -iE "build system|host system|ar\.\.\.|ranlib|cross" c.log; "$rilica" env make -j3 > m.log 2>&1 || { tail -40 m.log; exit 1; }; ./hello)
    curl -fsSL https://github.com/libexpat/libexpat/releases/download/R_2_6_4/expat-2.6.4.tar.gz | tar xz
    (cd expat-2.6.4; "$rilica" env ./configure --without-docbook > c.log 2>&1 || { tail -40 c.log; tail -80 config.log; exit 1; }; grep -iE "build system|host system| ar\.\.\.|ranlib|cross|shared|nm|ld " c.log; "$rilica" env make -j3 > m.log 2>&1 || { tail -40 m.log; }; ls -l lib/.libs; echo '<a><b/></a>' | xmlwf/xmlwf && echo xmlwf runs)
    ;;
rust)
    export RUSTUP_TOOLCHAIN=1.98.0
    rustup toolchain install 1.98.0 --profile minimal --component rust-src
    curl -fsSL https://github.com/casey/just/archive/refs/tags/1.43.0.tar.gz | tar xz
    (cd just-1.43.0; time "$rilica" cargo build --release > b.log 2>&1 || { tail -60 b.log; exit 1; }; ls target/aarch64-unknown-linux-musl/release; target/aarch64-unknown-linux-musl/release/just --version)
    RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang dotnet exec "$tests" -class Rilica.Cli.Tests.RustTests -noColor -longRunning 60
    ;;
esac
