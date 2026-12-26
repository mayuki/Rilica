#!/bin/sh
# Makes an assembly of zlib, a library of C as its release has it, for the C# program beside this script: clang
# compiles its files for Linux on AArch64 to bitcode, and rilica links them with musl and compiles them to ZLib.dll
# in artifacts/samples/zlib, where ZlibFromCSharp.csproj refers to it.
#
#   eng/musl/build.sh                       # once: the C library
#   samples/ZlibFromCSharp/build.sh
#   dotnet run --project samples/ZlibFromCSharp [-- FILE]
#
# RILICA_CLANG names the clang to use, and RILICA_MUSL_SYSROOT another sysroot that eng/musl/build.sh built.
#
# zlib's own configure and Makefile are not run: they build machine code, and of what configure finds out these files
# need the three -D below.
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
    echo "$sha256  $output/fetched/archive" | sha256sum -c - > /dev/null || {
        echo "The archive is not the one this script was written for (SHA-256 $sha256)" >&2
        exit 1
    }
    tar -xzf "$output/fetched/archive" -C "$output/fetched/source"
    mv "$output/fetched/source" "$source"
    rm -rf "$output/fetched"
fi

echo "Building rilica"
for project in Rilica.Cli Rilica.LinuxSyscalls; do
    dotnet build "$root/src/$project" -c Release -o "$output/tools/$project" --nologo -v quiet > "$output/build.log" 2>&1 || {
        cat "$output/build.log" >&2
        exit 1
    }
done

# +crc: zlib's crc32 by the instructions that AArch64 has for it, and not by tables. The assembly runs anywhere: on x64
# they are what the runtime has in their place, which is faster than the tables as well
echo "Compiling zlib $version"
bitcode="$output/bitcode"
rm -rf "$bitcode"
mkdir -p "$bitcode"
resources="$("$clang" -print-resource-dir)"
for file in "$source/zlib-$version"/*.c; do
    name="$(basename "$file" .c)"
    "$clang" --target=aarch64-unknown-linux-musl -nostdinc \
        -isystem "$sysroot/include" -isystem "$resources/include" -O2 -fno-pic -march=armv8-a+crc \
        -D_LARGEFILE64_SOURCE=1 -DHAVE_UNISTD_H -DHAVE_STDARG_H \
        -c -emit-llvm "$file" -o "$bitcode/$name.bc"
done

# crt1-reactor.o is the start of a library, which has no main. With pointers that are addresses of the process the
# caller passes its own, and --start has the assembly start the library when its first function is called. The malloc of
# such a library is the process's (.NET's NativeMemory). With "$sysroot/lib/malloc-musl.o" beside crt1-reactor.o it is
# musl's, in memory that is the library's alone. --static-link puts what the assembly uses of Rilica.Runtime and
# Rilica.LinuxSyscalls into it: ZLib.dll is all that a program needs, and shows zlib's functions only.
dotnet "$output/tools/Rilica.Cli/rilica.dll" compile "$bitcode"/*.bc "$sysroot/lib/crt1-reactor.o" "$sysroot/lib/libc.a" \
    --address-model host --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls \
    --export compress2 --export uncompress --export compressBound --export crc32 --export zlibVersion \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
    --reference "$output/tools/Rilica.LinuxSyscalls/Rilica.LinuxSyscalls.dll" --static-link -o "$output/ZLib.dll"

echo "The assembly is $output/ZLib.dll. Run the program that uses it:"
echo "  dotnet run --project $here"
