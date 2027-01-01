#!/bin/sh
# Makes the NuGet packages of the tool, in artifacts/packages: Rilica, which is what one installs, and the one that it names
# for this system (Rilica.linux-x64 or, in Git Bash, Rilica.win-x64). That has the CLI compiled by Native AOT, libLLVM,
# Rilica's assemblies that go into what the CLI writes, and the sysroot: musl and libc++. Two more are libraries for
# applications that run what the CLI has compiled: Rilica.Runtime and Rilica.LinuxSyscalls. Nothing is published.
#
#   eng/package/pack.sh [--tag TAG] [--sysroot DIRECTORY] [option of dotnet pack...]        --version-suffix ci.7
#
# --tag makes the version that a tag of git names: v0.1.0, or v0.1.0-preview.1. Its number has to be the VersionPrefix of
# Directory.Build.props, so that a tag on another commit than the intended one is not published.
#
# --sysroot names the sysroot to pack, as this script leaves one in artifacts/package/sysroot/aarch64: it is the same for all
# systems, and need not be built on each. Otherwise RILICA_CLANG names the clang that compiles it, which must not be newer than
# Rilica's libLLVM, and RILICA_LLVM_SOURCE the sources of LLVM 20, which are fetched if it is not set.
#
# Native AOT writes a program that runs on Linux as old as the one it was made on, or newer. libLLVM needs glibc 2.38,
# so a system with a glibc no later than about that is the one to run this on (Ubuntu 24.04).
set -eu

root="$(cd "$(dirname "$0")/../.." && pwd)"
packages="$root/artifacts/packages"
project="$root/src/Rilica.Cli/Rilica.Cli.csproj"

# What MSBuild says of the project: property NAME
property() {
    value="$(dotnet msbuild "$project" -getProperty:"$1")" || exit 1
    echo "$value" | tr -d '\r'
}

sysroot=
version=
while [ $# -gt 0 ]; do
    case "$1" in
        --tag)
            number="$(property VersionPrefix)"
            case "${2:?--tag needs a tag}" in
                "v$number") ;;
                *[!0-9A-Za-z.-]* | "v$number-")
                    echo "The tag $2 has a suffix that no version can have: letters, digits, . and - are expected" >&2
                    exit 1
                    ;;
                "v$number-"*) version="${2#"v$number-"}" ;;
                *)
                    echo "The tag $2 is not of the version $number (VersionPrefix in Directory.Build.props): v$number or v$number-SUFFIX is expected" >&2
                    exit 1
                    ;;
            esac
            shift 2
            ;;
        --sysroot)
            sysroot="$(cd "${2:?--sysroot needs a directory}" && pwd)"
            shift 2
            ;;
        *) break ;;
    esac
done
[ -z "$version" ] || set -- --version-suffix "$version" "$@"

mkdir -p "$packages"
rm -f "$packages"/Rilica.*.nupkg
cd "$root"

system="$(property NETCoreSdkRuntimeIdentifier)"
if [ -z "$sysroot" ]; then
    # The sysroot has an index of libc.a in it, which the CLI writes. It is not the one of the tests, whose libc++ is of the
    # version of the clang that is there. This one is for all of clang 18 to 22, which take the headers of libc++ 20
    dotnet build "$project" -c Release
    rilica="$(ls -d "$root"/src/Rilica.Cli/bin/Release/net*/"$system")/rilica"
    [ "$system" != win-x64 ] || rilica="$rilica.exe"
    RILICA_MUSL_OUTPUT="$root/artifacts/package/sysroot"
    export RILICA_MUSL_OUTPUT
    RILICA="$rilica" eng/musl/build.sh --index
    RILICA_LIBCXX_VERSION=20 eng/libcxx/build.sh
    sysroot="$root/artifacts/package/sysroot/aarch64"

    # (parts of musl are under other licenses than its own, the texts of which are in the files)
    musl="$(mktemp -d)"
    tar -xzf eng/musl/musl-*.tar.gz -C "$musl" --strip-components 1
    (cd "$musl" && find src crt -type f -name '*.[chsS]' | LC_ALL=C sort | xargs "$root/eng/package/notices.sh") \
        > "$sysroot/NOTICES.musl"
    rm -rf "$musl"
fi

# (MSBuild does not know the paths of Git Bash)
! command -v cygpath > /dev/null || sysroot="$(cygpath --mixed "$sysroot")"

# (in a directory of its own, so that ordinary builds and this one do not find each other's files)
pack() {
    dotnet pack "$project" -c Release -p:RilicaTool=true -p:SysrootToPack="$sysroot/" --artifacts-path artifacts/package -o "$packages" "$@"
}

# The SDK of .NET 11 makes the package of this system along with the one that names it. That of .NET 10 makes the
# latter alone.
pack "$@"
[ -n "$(find "$packages" -name "Rilica.$system.*.nupkg")" ] || pack -r "$system" "$@"

for library in Rilica.Runtime Rilica.LinuxSyscalls; do
    dotnet pack "src/$library" -c Release --artifacts-path artifacts/package -o "$packages" "$@"
done
ls -l "$packages"
