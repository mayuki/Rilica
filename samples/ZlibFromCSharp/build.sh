#!/bin/sh
# Makes an assembly of zlib, a library of C as its release has it, for the C# program beside this script: clang
# compiles its files for Linux on AArch64 to bitcode, and `rilica library` makes ZLib.dll of them and of musl in
# artifacts/samples/zlib, where ZlibFromCSharp.csproj refers to it. Its functions, types, and constants are those that
# zlib.h declares.
#
#   eng/musl/build.sh                       # once: the C library
#   samples/ZlibFromCSharp/build.sh
#   dotnet run --project samples/ZlibFromCSharp [-- FILE]
#
# RILICA_CLANG names the clang to use, and RILICA_MUSL_SYSROOT another sysroot that eng/musl/build.sh built.
#
# zlib's own configure and Makefile are not run, so that this works on any system. On Linux, `rilica env` has them build
# the library (docs/usage.md, "Types from C headers"). Of what configure finds out these files need the three -D below.
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
clang="${RILICA_CLANG:-clang}"
sysroot="${RILICA_MUSL_SYSROOT:-$root/artifacts/musl-sysroot/aarch64}"
output="$root/artifacts/samples/zlib"

version=1.3.1
sha256=9a93b2b7dfdac77ceba5a558a580e74667dd6fede4585b91eefb60f03b72df23
release="https://github.com/madler/zlib/releases/download/v$version/zlib-$version.tar.gz"

if [ ! -f "$sysroot/lib/crt1-reactor.o" ] || [ ! -f "$sysroot/lib/libc.a" ]; then
    echo "There is no musl in $sysroot: run eng/musl/build.sh first" >&2
    exit 1
fi

# The sources are named after the sum they were checked by, and get that name when they are whole
source="$output/source-$sha256"
if [ ! -d "$source" ]; then
    echo "Fetching $release"
    rm -rf "$output/fetched"
    mkdir -p "$output/fetched/source"
    curl --fail --location --silent --show-error --retry 3 --output "$output/fetched/archive" "$release"
    # (macOS has shasum, Linux and Git Bash have sha256sum)
    if command -v sha256sum > /dev/null; then digest=sha256sum; else digest="shasum -a 256"; fi
    echo "$sha256  $output/fetched/archive" | $digest -c - > /dev/null || {
        echo "The archive is not the one this script was written for (SHA-256 $sha256)" >&2
        exit 1
    }
    tar -xzf "$output/fetched/archive" -C "$output/fetched/source"
    mv "$output/fetched/source" "$source"
    rm -rf "$output/fetched"
fi

echo "Building rilica"
dotnet build "$root/src/Rilica.Cli" -c Release -o "$output/tools" --nologo -v quiet > "$output/build.log" 2>&1 || {
    cat "$output/build.log" >&2
    exit 1
}

# +crc: zlib's crc32 by the instructions that AArch64 has for it, and not by tables. The assembly runs anywhere: on x64
# they are what the runtime has in their place, which is faster than the tables as well.
# -g: rilica compares the structures of zlib.h with those that the C files were compiled with. ZLib.dll is the same
echo "Compiling zlib $version"
defines="-D_LARGEFILE64_SOURCE=1 -DHAVE_UNISTD_H -DHAVE_STDARG_H"
bitcode="$output/bitcode"
rm -rf "$bitcode"
mkdir -p "$bitcode"
resources="$("$clang" -print-resource-dir)"
for file in "$source/zlib-$version"/*.c; do
    name="$(basename "$file" .c)"
    "$clang" --target=aarch64-unknown-linux-musl -nostdinc \
        -isystem "$sysroot/include" -isystem "$resources/include" -O2 -g -fno-pic -march=armv8-a+crc $defines \
        -c -emit-llvm "$file" -o "$bitcode/$name.bc"
done

# The header is read with the -D of the files, which decide what it declares. Without --export, every function that it
# declares and zlib defines is public. ZLib.dll is all that a program needs: it has in itself what it uses of
# Rilica.Runtime and Rilica.LinuxSyscalls. The pointers that it takes are addresses of the process, its first function
# that is called starts it, and its malloc is .NET's NativeMemory. With -v, `rilica library` prints the `rilica compile`
# that does the same.
set --
for define in $defines; do
    set -- "$@" "--header-flag=$define"
done
dotnet "$output/tools/rilica.dll" library "$bitcode"/*.bc --header "$source/zlib-$version/zlib.h" "$@" \
    --clang "$clang" --sysroot "$sysroot" -o "$output/ZLib.dll"

echo "The assembly is $output/ZLib.dll. Run the program that uses it:"
echo "  dotnet run --project \"$here\""
