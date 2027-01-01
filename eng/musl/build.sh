#!/bin/sh
# Builds the C library that programs for AArch64 Linux are linked with: musl, as an archive of bitcode. It goes to
# artifacts/musl-sysroot/aarch64, where the tests look for it; RILICA_MUSL_SYSROOT names another for them.
#
#   eng/musl/build.sh [--index]
#
# --index also runs the Rilica CLI (RILICA can name the executable) to index libc.a.
#
# RILICA_MUSL_SOURCE can point to an unpacked source tree in place of the bundled release.
# RILICA_CLANG names the clang to use, and LLVM_AR the archiver.
# RILICA_MUSL_OUTPUT names a directory to write to in place of artifacts/musl-sysroot.
#
# sysroot.json says what the sysroot was built from. The number in INTERFACE is the version of what the library and
# Rilica agree on (Rilica.LinuxSyscalls, and the names that the compiler gives a meaning to): raise it with a change here
# that a rilica built before does not work with, or the other way around.
#
# musl's own configure and Makefile are not run: they build machine code, and what they do for the C files is little.
# The files under arch/ and src/ here take the place of musl's of the same name, so that nothing is left of assembly.
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
clang="${RILICA_CLANG:-clang}"

if [ "${1:-}" = --compile ]; then
    # One file, as xargs calls this script below: the object's name, the source, and the directory of the build
    # (musl's include order; what this directory has comes before musl's own arch/aarch64)
    exec "$clang" --target=aarch64-unknown-linux-musl -std=c99 -nostdinc -ffreestanding \
        -fno-pic -fno-strict-aliasing -fno-stack-protector -D_XOPEN_SOURCE=700 -O2 -w \
        -I"$here/arch/aarch64" -I"$RILICA_MUSL_TREE/arch/aarch64" -I"$RILICA_MUSL_TREE/arch/generic" \
        -I"$4/internal" -I"$RILICA_MUSL_TREE/src/include" -I"$RILICA_MUSL_TREE/src/internal" \
        -I"$4/include" -I"$RILICA_MUSL_TREE/include" -c -emit-llvm -o "$4/$2" "$3"
fi

if [ "${1:-}" = --index ]; then
    command -v "${RILICA:-rilica}" >/dev/null || {
        echo "Set RILICA to the path of the rilica executable to build an index." >&2
        exit 1
    }
fi

version=1.2.6
sha256=d585fd3b613c66151fc3249e8ed44f77020cb5e6c1e635a616d3f9f82460512a
root="${RILICA_MUSL_OUTPUT:-$here/../../artifacts/musl-sysroot}"
mkdir -p "$root"
root="$(cd "$root" && pwd)"
sysroot="$root/aarch64"

# (RILICA_MUSL_OUTPUT may name a directory with other things in it)
if [ -e "$sysroot" ] && [ ! -f "$sysroot/sysroot.json" ] && [ ! -f "$sysroot/.unfinished" ]; then
    echo "$sysroot is there and is no sysroot that this script has made: remove it, or name another directory" >&2
    exit 1
fi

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

# macOS has shasum, Linux and Git Bash have sha256sum.
if command -v sha256sum > /dev/null; then
    digest=sha256sum
else
    digest="shasum -a 256"
fi

# What the library is built from, as one number: the tests compute the same (Rilica.TestSupport's MuslSysroot), to tell
# a sysroot that is older than the files here. (Git Bash marks a file that was read as binary by an asterisk)
sources="$(cd "$here" && find . -type f ! -name '.*' | LC_ALL=C sort | xargs $digest | sed 's/ \*/  /' | $digest)"
sources="${sources%% *}"

work="$(mktemp -d "$root/build-XXXXXX")"
trap 'rm -rf "$work"' EXIT
trap 'exit 1' HUP INT TERM
mkdir -p "$work/include/bits" "$work/internal" "$work/lib"

library="musl $version"
if [ -n "${RILICA_MUSL_SOURCE:-}" ]; then
    musl="$(cd "$RILICA_MUSL_SOURCE" && pwd)"
    library="$library (RILICA_MUSL_SOURCE)"
else
    archive="$here/musl-$version.tar.gz"
    actual="$($digest < "$archive")"
    if [ "${actual%% *}" != "$sha256" ]; then
        echo "Expected SHA-256 $sha256 for $archive" >&2
        exit 1
    fi

    tar -xzf "$archive" -C "$work"
    musl="$work/musl-$version"
fi

if [ "$(cat "$musl/VERSION")" != "$version" ]; then
    echo "$musl is not musl $version" >&2
    exit 1
fi

# The headers that musl's Makefile makes. (sed's --sandbox, where it has one: the script is a file of the archive)
sandbox=
sed --sandbox p /dev/null 2> /dev/null && sandbox=--sandbox
sed $sandbox -f "$musl/tools/mkalltypes.sed" "$musl/arch/aarch64/bits/alltypes.h.in" "$musl/include/alltypes.h.in" > "$work/include/bits/alltypes.h"
cp "$musl/arch/aarch64/bits/syscall.h.in" "$work/include/bits/syscall.h"
sed -n -e s/__NR_/SYS_/p < "$musl/arch/aarch64/bits/syscall.h.in" >> "$work/include/bits/syscall.h"
echo "#define VERSION \"$version\"" > "$work/internal/version.h"

# Every C file of the library, each once: this directory's in place of musl's. An object is named after its
# directory and its file, since two directories may have a file of one name. (Those of src/host are for programs with
# addresses of the host alone, beside musl's own of the same names: rilica's linker takes the ones or the others.)
list="$work/files"
: > "$list"
add()
{
    echo "lib/$1_$(basename "$2" .c).o" >> "$list"
    echo "$2" >> "$list"
    echo "$work" >> "$list"
}

for file in "$musl"/src/*/*.c; do
    directory="$(basename "$(dirname "$file")")"
    own="$here/src/$directory/$(basename "$file")"
    [ -f "$own" ] || add "$directory" "$file"
done

for file in "$musl"/src/malloc/mallocng/*.c; do
    add mallocng "$file"
done

for file in "$here"/src/*/*.c; do
    directory="$(basename "$(dirname "$file")")"
    [ "$directory" = crt ] || add "$directory" "$file"
done

RILICA_MUSL_TREE="$musl"
export RILICA_MUSL_TREE
echo "Compiling $(($(wc -l < "$list") / 3)) files of musl $version"
jobs="$(getconf _NPROCESSORS_ONLN 2> /dev/null || echo 2)"
tr '\n' '\0' < "$list" | xargs -0 -n 3 -P "$jobs" sh "$here/build.sh" --compile
objects="crt1 crt1-reactor malloc-musl"
for object in $objects; do
    sh "$here/build.sh" --compile "$object.o" "$here/src/crt/$object.c" "$work"
done

# The sysroot: the public headers (AArch64's of bits/ over the generic ones), the starts of a program and of a library
# without main, musl's malloc for a program that would have the host's, and libc.a
# (if this ends before the last file is there, the next run may replace what there is)
rm -rf "$sysroot"
mkdir -p "$sysroot/include" "$sysroot/lib"
: > "$sysroot/.unfinished"
cp -R "$musl/include/." "$sysroot/include/"
rm "$sysroot/include/alltypes.h.in"
mkdir -p "$sysroot/include/bits"
cp "$musl"/arch/generic/bits/*.h "$sysroot/include/bits/"
cp "$musl"/arch/aarch64/bits/*.h "$sysroot/include/bits/"
cp "$work"/include/bits/*.h "$sysroot/include/bits/"

# CMSG_NXTHDR compares a size with a difference of pointers, of which clang's -Wsign-compare warns in the program that uses it:
# nginx, for one, is compiled with -Wextra -Werror. (The difference is to the end of the buffer, and not negative)
socket="$sysroot/include/sys/socket.h"
sed 's/>= __MHDR_END(mhdr) - (unsigned char \*)(cmsg)/>= (size_t)(__MHDR_END(mhdr) - (unsigned char *)(cmsg))/' "$socket" > "$work/socket.h"
! cmp -s "$work/socket.h" "$socket" || { echo "CMSG_NXTHDR of sys/socket.h is not as expected" >&2; exit 1; }
cp "$work/socket.h" "$socket"

# What does not work here is marked where its header declares it, so that it is declared and marked under the same
# conditions. The library was compiled without the marks: its own calls are not told.
#
# The mark is what clang makes of its attributes warning and error in the IR, as the name of a section, which rilica reads as
# the same (ModuleLoader.MarkOfSection). The attributes themselves are an error on any declaration of a function but the first,
# and a program may declare one by itself before it includes the header.
unsupported="$here/unsupported.txt"
headers="$(awk '/^[ \t]/ { print $1 }' "$unsupported" | sort -u)"
for header in $headers; do
    awk -v header="$header" '
        FNR == NR {
            if (match($0, /^(warning|error): /)) {
                kind = /^warning/ ? "dontcall-warn" : "dontcall-error"
                mark = "__attribute__((__section__(\"" kind " " substr($0, RLENGTH + 1) "\"))) "
            } else if (/^[ \t]/ && $1 == header) {
                for (i = 2; i <= NF; i++) marks[$i] = mark
            }
            next
        }
        /^[A-Za-z_]/ && match($0, /[A-Za-z_][A-Za-z0-9_]*[ \t]*\(/) {
            name = substr($0, RSTART, RLENGTH)
            sub(/[ \t]*\($/, "", name)
            if (name in marks) {
                $0 = marks[name] $0
                found[name] = 1
            }
        }
        { print }
        END {
            for (name in marks) {
                if (!(name in found)) {
                    print header " does not declare " name > "/dev/stderr"
                    failed = 1
                }
            }
            exit failed
        }' "$unsupported" "$sysroot/include/$header" > "$work/marked.h"
    cp "$work/marked.h" "$sysroot/include/$header"
done

# (what clang does not take is told here, and not in a program)
for header in $headers; do
    echo "#include <$header>"
done | "$clang" --target=aarch64-unknown-linux-musl -D_GNU_SOURCE -nostdinc \
    -isystem "$sysroot/include" -isystem "$("$clang" -print-resource-dir)/include" -fsyntax-only -x c -

cp "$musl/COPYRIGHT" "$sysroot/COPYRIGHT"
for object in $objects; do
    cp "$work/$object.o" "$sysroot/lib/"
done
(cd "$work/lib" && "$archiver" rcS "$sysroot/lib/libc.a" *.o)

# The libraries that are part of libc.a, as archives without members, which musl's Makefile makes too: a build that
# links -lm or looks for libm.a finds it
for name in m rt pthread crypt util xnet resolv dl; do
    printf '!<arch>\n' > "$sysroot/lib/lib$name.a"
done

if [ "${1:-}" = --index ]; then
    "${RILICA:-rilica}" index "$sysroot/lib/libc.a"
fi

# (last, so that a sysroot that has it is complete)
cat > "$sysroot/sysroot.json" << END
{
  "format": 1,
  "target": "aarch64-unknown-linux-musl",
  "interface": $(cat "$here/INTERFACE"),
  "libc": "$library",
  "clang": "$("$clang" -dumpversion | tr -d '\r')",
  "sources": "$sources"
}
END
rm "$sysroot/.unfinished"
echo "The sysroot is in $sysroot"
