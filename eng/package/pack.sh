#!/bin/sh
# Makes the NuGet packages of the tool, in artifacts/packages: Rilica, which is what one installs, and Rilica.linux-x64,
# which that one names for this system. The second has the CLI compiled by Native AOT, libLLVM, Rilica's assemblies that
# go into what the CLI writes, and musl's sysroot. Nothing is published.
#
#   eng/package/pack.sh [option of dotnet pack...]        --version-suffix ci.7
#
# RILICA_CLANG names the clang that compiles musl, which must not be newer than Rilica's libLLVM.
#
# Native AOT writes a program that runs on Linux as old as the one it was made on, or newer. libLLVM needs glibc 2.38,
# so a system with a glibc no later than about that is the one to run this on (Ubuntu 24.04).
set -eu

root="$(cd "$(dirname "$0")/../.." && pwd)"
packages="$root/artifacts/packages"
mkdir -p "$packages"
rm -f "$packages"/Rilica.*.nupkg
cd "$root"

# The sysroot has an index of libc.a in it, which the CLI writes. It is not the one of the tests, which may have the
# library of C++ too
dotnet build src/Rilica.Cli -c Release
RILICA_MUSL_OUTPUT="$root/artifacts/package/sysroot" RILICA="$(ls "$root"/src/Rilica.Cli/bin/Release/net*/linux-x64/rilica)" eng/musl/build.sh --index

# (in a directory of its own, so that ordinary builds and this one do not find each other's files)
pack() {
    dotnet pack src/Rilica.Cli -c Release -p:RilicaTool=true --artifacts-path artifacts/package -o "$packages" "$@"
}

# The SDK of .NET 11 makes the package of this system along with the one that names it. That of .NET 10 makes the
# latter alone.
pack "$@"
[ -n "$(find "$packages" -name 'Rilica.linux-x64.*.nupkg')" ] || pack -r linux-x64 "$@"
ls -l "$packages"
