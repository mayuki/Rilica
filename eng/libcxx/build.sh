#!/bin/sh
# Builds the library of C++ that programs for AArch64 Linux are linked with: LLVM's libc++ and libc++abi, as archives of
# bitcode. They go to the sysroot that eng/musl/build.sh has made (artifacts/musl-sysroot/aarch64), which this needs first.
# That script makes the sysroot anew, so this one is to be run again after it.
#
#   eng/libcxx/build.sh
#
# RILICA_LIBCXX_VERSION names the major version of libc++, which is that of the clang otherwise. All of clang 18 to 23 take
# the headers of libc++ 20, which the NuGet tool has for that reason. RILICA_MUSL_OUTPUT is what it was for eng/musl/build.sh.
#
# RILICA_LLVM_SOURCE names a tree of llvm-project's sources that is there already; without it they are fetched. RILICA_CLANG
# names the clang to use, and LLVM_AR the archiver.
#
# LLVM's CMake files are not used: what they do for these two libraries is to write one header and to compile each file.
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
clang="${RILICA_CLANG:-clang}"

if [ "${1:-}" = --compile ]; then
    # One file, as xargs calls this script below: the object's name, the source, and the directory of the build
    case "$2" in
        abi/*) standard=c++23 defines=-D_LIBCXXABI_BUILDING_LIBRARY ;;
        *) standard="$RILICA_LIBCXX_STANDARD" defines="-D_LIBCPP_REMOVE_TRANSITIVE_INCLUDES -D_LIBCPP_LINK_PTHREAD_LIB -DLIBC_NAMESPACE=__llvm_libc_common_utils" ;;
    esac

    # shellcheck disable=SC2086
    exec "$clang" -x c++ --target=aarch64-unknown-linux-musl "-std=$standard" -nostdinc -nostdinc++ \
        -fno-pic -fno-stack-protector -fvisibility=hidden -fvisibility-inlines-hidden -fexceptions -frtti -O2 -w \
        -D_GNU_SOURCE -D_LIBCPP_BUILDING_LIBRARY -DLIBCXX_BUILDING_LIBCXXABI $defines \
        -I"$RILICA_LLVM_TREE/libcxx/src" -I"$RILICA_LLVM_TREE/libcxxabi/include" -I"$RILICA_LLVM_TREE/libc" \
        -isystem "$4/include/c++/v1" -isystem "$RILICA_MUSL_SYSROOT_BUILT/include" -isystem "$here/include" \
        -isystem "$("$clang" -print-resource-dir)/include" -c -emit-llvm -o "$4/$2" "$3"
fi

root="${RILICA_MUSL_OUTPUT:-$here/../../artifacts/musl-sysroot}"
if [ ! -f "$root/aarch64/lib/libc.a" ]; then
    echo "There is no C library in $root/aarch64: eng/musl/build.sh builds it" >&2
    exit 1
fi
root="$(cd "$root" && pwd)"
sysroot="$root/aarch64"

# libc++ is written for the clang of its own version and for few before it, so it is the clang that says which one it is, unless
# one is named. Of each version it is the last release
major="${RILICA_LIBCXX_VERSION:-$(echo __clang_major__ | "$clang" -E -P -x c -)}"
case "$major" in
    18) version=18.1.8 sha256=0b58557a6d32ceee97c8d533a59b9212d87e0fc4d2833924eb6c611247db2f2a ;;
    19) version=19.1.7 sha256=82401fea7b79d0078043f7598b835284d6650a75b93e64b6f761ea7b63097501 ;;
    20) version=20.1.8 sha256=6898f963c8e938981e6c4a302e83ec5beb4630147c7311183cf61069af16333d ;;
    21) version=21.1.8 sha256=4633a23617fa31a3ea51242586ea7fb1da7140e426bd62fc164261fe036aa142 ;;
    22) version=22.1.8 sha256=922f1817a0df7b1489272d18134ee0087a8b068828f87ac63b9861b1a9965888 ;;
    23) version=23.1.8 sha256=3c29e3e3f31b01df916fabbbf3590bb1901e6e88f96daa1891f9722a33916433 ;;
    *)
        echo "This script knows the libc++ of the versions 18 to 23, and not of $major (the version of $clang, or RILICA_LIBCXX_VERSION)" >&2
        exit 1
        ;;
esac

if [ -n "${LLVM_AR:-}" ]; then
    # (it is started from other directories below)
    case "$LLVM_AR" in
        */*) archiver="$(cd "$(dirname "$LLVM_AR")" && pwd)/$(basename "$LLVM_AR")" ;;
        *) archiver="$LLVM_AR" ;;
    esac
else
    # (The archiver of the clang that is used, then whichever there is. Any will do that keeps members as they are.)
    archiver="$("$clang" -print-prog-name=llvm-ar)"
    command -v "$archiver" > /dev/null 2>&1 || archiver="$(command -v llvm-ar || command -v ar)"
fi

if [ -n "${RILICA_LLVM_SOURCE:-}" ]; then
    llvm="$(cd "$RILICA_LLVM_SOURCE" && pwd)"
else
    llvm="$root/llvm-source/llvm-project-$version.src"
    if [ ! -d "$llvm" ]; then
        release="https://github.com/llvm/llvm-project/releases/download/llvmorg-$version/llvm-project-$version.src.tar.xz"
        echo "Fetching $release"
        rm -rf "$root/llvm-source"
        mkdir -p "$root/llvm-source/unpacked"
        curl --fail --location --retry 3 --output "$root/llvm.tar.xz" "$release"

        # (macOS has shasum, Linux and Git Bash have sha256sum)
        if command -v sha256sum > /dev/null; then
            actual="$(sha256sum < "$root/llvm.tar.xz")"
        else
            actual="$(shasum -a 256 < "$root/llvm.tar.xz")"
        fi

        if [ "${actual%% *}" != "$sha256" ]; then
            echo "The archive is not the one this script was written for (SHA-256 $sha256)" >&2
            exit 1
        fi

        # (all of LLVM is in it. Of its C library it is a few headers, by which libc++ reads floating-point numbers)
        for directory in libcxx/include libcxx/src libcxx/vendor libcxx/LICENSE.TXT libcxxabi/include libcxxabi/src libc; do
            echo "llvm-project-$version.src/$directory"
        done > "$root/llvm-source/wanted"
        tar -xJf "$root/llvm.tar.xz" -C "$root/llvm-source/unpacked" -T "$root/llvm-source/wanted"
        mv "$root/llvm-source/unpacked/llvm-project-$version.src" "$llvm"
        rm "$root/llvm.tar.xz"
    fi
fi

if ! grep -q "define _LIBCPP_VERSION ${major}0" "$llvm/libcxx/include/__config"; then
    echo "$llvm is not of the version $major" >&2
    exit 1
fi

work="$root/build-libcxx"
rm -rf "$work"
mkdir -p "$work/include/c++/v1" "$work/abi" "$work/cxx"

# The headers: libc++'s, with those of libc++abi and with the two that CMake makes
headers="$work/include/c++/v1"
cp -R "$llvm/libcxx/include/." "$headers/"
rm -f "$headers/CMakeLists.txt" "$headers"/*.in

# (half of the files of libc++ 20 and later: a second copy for C++03, used only with _LIBCPP_USE_FROZEN_CXX03_HEADERS)
rm -rf "$headers/__cxx03"
cp "$llvm/libcxxabi/include/cxxabi.h" "$llvm/libcxxabi/include/__cxxabi_config.h" "$headers/"
cp "$llvm/libcxx/vendor/llvm/default_assertion_handler.in" "$headers/__assertion_handler"

# What of the library there is. What a version does not know is not in its file, and a feature that is missing is one of two
# names, by the version: the database of time zones, which is in no library that is built here
awk '
    BEGIN {
        value["_LIBCPP_ABI_VERSION"] = 1
        value["_LIBCPP_ABI_NAMESPACE"] = "__1"
        value["_LIBCPP_HARDENING_MODE_DEFAULT"] = 2
        value["_LIBCPP_ASSERTION_SEMANTIC_DEFAULT"] = 2
        count = split("THREADS MONOTONIC_CLOCK TERMINAL MUSL_LIBC THREAD_API_PTHREAD FILESYSTEM RANDOM_DEVICE LOCALIZATION " \
            "UNICODE WIDE_CHARACTERS NO_TIME_ZONE_DATABASE NO_STD_MODULES NO_VENDOR_AVAILABILITY_ANNOTATIONS", has)
        for (i = 1; i <= count; i++) value["_LIBCPP_HAS_" has[i]] = 1
        value["_LIBCPP_PSTL_CPU_BACKEND_THREAD"] = value["_LIBCPP_PSTL_BACKEND_STD_THREAD"] = 1
    }
    $1 == "#cmakedefine01" { print "#define " $2 " " ($2 in value ? 1 : 0); next }
    $1 == "#cmakedefine" { if ($2 in value) print "#define " $2 (NF > 2 ? " " value[$2] : ""); next }
    /^@.*@$/ { next }
    { print }' "$llvm/libcxx/include/__config_site.in" > "$headers/__config_site"

# Every file of the two libraries but those for other systems, an object named after its directory and its file. new.cpp is
# libc++abi's too, which has it. cxa_noexception.cpp is for a library without exceptions
list="$work/files"
: > "$list"
add()
{
    echo "$1/$(echo "$2" | tr / _).o" >> "$list"
    echo "$3/$2.cpp" >> "$list"
    echo "$work" >> "$list"
}

for file in "$llvm"/libcxxabi/src/*.cpp; do
    name="$(basename "$file" .cpp)"
    [ "$name" = cxa_noexception ] || add abi "$name" "$llvm/libcxxabi/src"
done

for file in "$llvm"/libcxx/src/*.cpp "$llvm"/libcxx/src/filesystem/*.cpp "$llvm"/libcxx/src/ryu/*.cpp; do
    name="${file#"$llvm/libcxx/src/"}"
    case "$name" in
        new.cpp | tz.cpp | tzdb_list.cpp | filesystem/int128_builtins.cpp) ;;
        *) add cxx "${name%.cpp}" "$llvm/libcxx/src" ;;
    esac
done

RILICA_LLVM_TREE="$llvm"
RILICA_MUSL_SYSROOT_BUILT="$sysroot"
RILICA_LIBCXX_STANDARD=c++23
[ "$major" -lt 23 ] || RILICA_LIBCXX_STANDARD=c++26
export RILICA_LLVM_TREE RILICA_MUSL_SYSROOT_BUILT RILICA_LIBCXX_STANDARD
echo "Compiling $(($(wc -l < "$list") / 3)) files of libc++ and libc++abi $version"
jobs="$(getconf _NPROCESSORS_ONLN 2> /dev/null || echo 2)"
tr '\n' '\0' < "$list" | xargs -0 -n 3 -P "$jobs" sh "$here/build.sh" --compile

(cd "$work/abi" && "$archiver" rcS "$work/libc++abi.a" *.o)
(cd "$work/cxx" && "$archiver" rcS "$work/libc++.a" *.o)

# (what was there before stays until all of the new is made)
rm -rf "$sysroot/include/c++"
cp -R "$work/include/c++" "$sysroot/include/"
cp "$work/libc++.a" "$work/libc++abi.a" "$sysroot/lib/"
cp "$llvm/libcxx/LICENSE.TXT" "$sysroot/LICENSE.libcxx"
rm -rf "$work"
echo "libc++ $version is in $sysroot"
