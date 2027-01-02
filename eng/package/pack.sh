#!/bin/sh
# Makes the NuGet packages of the tool, in artifacts/packages: Rilica, which is what one installs, and the one that it names
# for this system (Rilica.linux-x64, Rilica.osx-arm64 or, in Git Bash, Rilica.win-x64). That has the CLI compiled by Native AOT, libLLVM,
# Rilica's assemblies that go into what the CLI writes, and the sysroot: musl and libc++. Two more are libraries for
# applications that run what the CLI has compiled: Rilica.Runtime and Rilica.LinuxSyscalls. Nothing is published.
#
#   eng/package/pack.sh [--version VERSION] [--sysroot DIRECTORY] [option of dotnet pack...]        --version 0.1.0-preview.1
#
# Without --version, the packages have the one of Directory.Build.props.
#
# --sysroot names the sysroot to pack, as this script leaves one in artifacts/package/sysroot/aarch64: it is the same for all
# systems, and need not be built on each. Otherwise RILICA_CLANG names the clang that compiles it, which must not be newer than
# Rilica's libLLVM, and RILICA_LLVM_SOURCE the sources of LLVM 20, which are fetched if it is not set.
#
# Native AOT writes a program that runs on Linux as old as the one it was made on, or newer. libLLVM needs glibc 2.38,
# so a system with a glibc no later than about that is the one to run this on (Ubuntu 24.04).
#
# On macOS, libLLVM is Homebrew's (brew install llvm@23), which is of the version of the system too: what is made on macOS 15
# runs there and on later ones.
set -eu

root="$(cd "$(dirname "$0")/../.." && pwd)"
packages="$root/artifacts/packages"
project="$root/src/Rilica.Cli/Rilica.Cli.csproj"

# What MSBuild says of the project: property NAME
property() {
    value="$(dotnet msbuild "$project" -getProperty:"$1")" || exit 1
    echo "$value" | tr -d '\r'
}

# Prints the notices in the sources of a library, parts of which are under other licenses than its own: notices ARCHIVE DIRECTORY...
notices() {
    archive="$1"
    shift
    sources="$(mktemp -d)"
    tar -xzf "$archive" -C "$sources" --strip-components 1
    (cd "$sources" && find "$@" -type f -name '*.[chsS]' | LC_ALL=C sort | xargs "$root/eng/package/notices.sh")
    rm -rf "$sources"
}

sysroot=
version=
while [ $# -gt 0 ]; do
    case "$1" in
        --version)
            version="${2:?--version needs a version}"
            # (grep looks at each line, and git has no tag that ends in .lock)
            case "$version" in
                *[!0-9A-Za-z.-]* | *.lock) valid= ;;
                *) valid="$(echo "$version" | grep -Ex '(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?')" || true ;;
            esac
            if [ -z "$valid" ]; then
                echo "'$version' is not a version such as 0.1.0 or 0.1.0-preview.1" >&2
                exit 1
            fi
            shift 2
            ;;
        --sysroot)
            sysroot="$(cd "${2:?--sysroot needs a directory}" && pwd)"
            shift 2
            ;;
        *) break ;;
    esac
done
[ -z "$version" ] || set -- "-p:Version=$version" "$@"

mkdir -p "$packages"
rm -f "$packages"/Rilica.*.nupkg
cd "$root"

system="$(property NETCoreSdkRuntimeIdentifier)"
if [ "$system" = osx-arm64 ]; then
    # (Apple's clang is not of the version that it says)
    major="$(sed -n 's/.*Include="libLLVM" Version="\([0-9]*\)\..*/\1/p' Directory.Packages.props)"
    llvm="$(brew --prefix "llvm@$major")"
    RILICA_CLANG="${RILICA_CLANG:-$llvm/bin/clang}"
    export RILICA_CLANG
fi
if [ -z "$sysroot" ]; then
    # The sysroot has an index of libc.a in it, which the CLI writes. It is not the one of the tests, whose libc++ is of the
    # version of the clang that is there. This one is for all of clang 18 to 23, which take the headers of libc++ 20
    dotnet build "$project" -c Release
    rilica="$(ls -d "$root"/src/Rilica.Cli/bin/Release/net*/"$system")/rilica"
    [ "$system" != win-x64 ] || rilica="$rilica.exe"
    RILICA_MUSL_OUTPUT="$root/artifacts/package/sysroot"
    export RILICA_MUSL_OUTPUT
    RILICA="$rilica" eng/musl/build.sh --index
    RILICA_LIBCXX_VERSION=20 eng/libcxx/build.sh
    sysroot="$root/artifacts/package/sysroot/aarch64"

    notices eng/musl/musl-*.tar.gz src crt > "$sysroot/NOTICES.musl"
fi

# (MSBuild does not know the paths of Git Bash)
! command -v cygpath > /dev/null || sysroot="$(cygpath --mixed "$sysroot")"

# The libLLVM of NuGet for macOS needs z3 and zstd of Homebrew, and z3 in a version that Homebrew does not keep. Homebrew's own goes
# with the two that are there, and they with it: whoever installs the tool need have neither. (A changed file needs a new signature)
if [ "$system" = osx-arm64 ]; then
    libraries="$root/artifacts/package/macos"
    rm -rf "$libraries"
    mkdir -p "$libraries/licenses/z3" "$libraries/licenses/zstd"
    brew list --versions "llvm@$major" z3 zstd
    cp "$(brew --prefix z3)/LICENSE.txt" "$libraries/licenses/z3/"
    cp "$(brew --prefix zstd)/LICENSE" "$libraries/licenses/zstd/"
    brew fetch --quiet --build-from-source zstd
    notices "$(brew --cache --build-from-source zstd)" lib > "$libraries/licenses/zstd/NOTICES"

    # (the first two lines are the name of the file and its own)
    libraries_of_brew() {
        listing="$(otool -L "$1")" || exit 1
        echo "$listing" | awk -v prefix="$(brew --prefix)/" 'NR > 2 && index($1, prefix) == 1 { print $1 }'
    }
    needed_by_llvm="$(libraries_of_brew "$llvm/lib/libLLVM.dylib")"
    for library in "$llvm/lib/libLLVM.dylib" $needed_by_llvm; do
        name="$(basename "$library")"
        cp "$library" "$libraries/$name"
        chmod u+w "$libraries/$name"
        needed_by_library="$(libraries_of_brew "$library")"
        for needed in $needed_by_library; do
            install_name_tool -change "$needed" "@loader_path/$(basename "$needed")" "$libraries/$name"
        done
        install_name_tool -id "@rpath/$name" "$libraries/$name"
        codesign --force --sign - "$libraries/$name"
    done
fi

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
