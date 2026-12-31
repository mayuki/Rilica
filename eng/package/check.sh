#!/bin/sh
# Installs the tool from the packages that eng/package/pack.sh made, and uses it as somebody would who has no repository:
# a library of C called from C#, and a program of C, linked by hand and by `rilica cc`. That the packages can be made does
# not say that the tool finds libLLVM, the sysroot and Rilica's assemblies where it is installed.
#
#   eng/package/check.sh [DIRECTORY]
#
# DIRECTORY gets the tool, as `bin/rilica`, and keeps it. It has to be a new or empty one; unless named, it is a temporary
# one. RILICA_CLANG names the clang.
set -eu

root="$(cd "$(dirname "$0")/../.." && pwd)"
packages="$root/artifacts/packages"
clang="${RILICA_CLANG:-clang}"
package="$(ls "$packages"/Rilica.linux-x64.*.nupkg)"
version="$(basename "$package" .nupkg)"
version="${version#Rilica.linux-x64.}"

fail() {
    echo "eng/package/check.sh: $*" >&2
    exit 1
}

command -v objdump > /dev/null || fail "objdump is needed (binutils)"

if [ $# -gt 0 ]; then
    mkdir -p "$1"
    directory="$(cd "$1" && pwd)"
    [ -z "$(ls -A "$directory")" ] || fail "$directory is not empty"
else
    directory="$(mktemp -d)"
    trap 'rm -rf "$directory"' EXIT
fi

dotnet tool install Rilica --version "$version" --source "$packages" --tool-path "$directory/bin"
rilica="$directory/bin/rilica"

# libLLVM needs glibc 2.38, and the tool must not need a later one: it does if it is made on too new a system
needed="$(objdump -T "$(readlink -f "$rilica")" | grep -o 'GLIBC_[0-9.]*' | sed 's/GLIBC_//' | sort -uV | tail -1)"
[ -n "$needed" ] || fail "objdump does not say which glibc rilica needs"
[ "$(printf '%s\n' "$needed" 2.38 | sort -V | tail -1)" = 2.38 ] || fail "rilica needs glibc $needed"

unset RILICA_MUSL_SYSROOT
sysroot="$("$rilica" sysroot)"
case "$sysroot" in
    "$(dirname "$(readlink -f "$rilica")")"/*) ;;
    *) fail "the sysroot is $sysroot, and not the one of the package" ;;
esac

installed="$(dirname "$sysroot")/.."
for file in LICENSE THIRD-PARTY-NOTICES.md sysroot/aarch64-linux-musl/COPYRIGHT licenses/dotnet/THIRD-PARTY-NOTICES.TXT \
    licenses/libLLVM/LICENSE.TXT licenses/libLLVMSharp/LICENSE.md licenses/libLLVMSharp/NOTICE.md; do
    [ -f "$installed/$file" ] || fail "the package has no $file"
done

work="$directory/work"
mkdir "$work"
cd "$work"

cat > library.c << 'END'
#include <stdlib.h>
#include <string.h>
char *twice(const char *text)
{
    size_t length = strlen(text);
    char *result = malloc(2 * length + 1);
    memcpy(result, text, length);
    strcpy(result + length, text);
    return result;
}
END
cat > program.c << 'END'
#include <stdio.h>
int main(int count, char **arguments)
{
    printf("%s has %d arguments\n", arguments[1], count);
    return 7;
}
END
"$clang" --target=aarch64-unknown-linux-musl --sysroot="$sysroot" --gcc-toolchain="$sysroot" -flto=full -O2 -c library.c program.c

"$rilica" library library.o --export twice -o Library.dll
mkdir caller
cat > caller/caller.csproj << 'END'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <RollForward>LatestMajor</RollForward>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="../Library.dll" />
  </ItemGroup>
</Project>
END
cat > caller/Program.cs << 'END'
using System.Runtime.InteropServices;
unsafe
{
    fixed (byte* text = "ab"u8)
    {
        void* result = Library.Exports.twice(text);
        System.Console.WriteLine(Marshal.PtrToStringUTF8((nint)result));
        NativeMemory.Free(result);
    }
}
END
output="$(dotnet run --project caller)"
[ "$output" = abab ] || fail "the library gave: $output"

"$rilica" compile program.o "$sysroot/lib/crt1.o" "$sysroot/lib/libc.a" --executable -o compiled.dll
code=0
output="$(dotnet compiled.dll it)" || code=$?
[ "$output" = "it has 2 arguments" ] && [ "$code" = 7 ] || fail "the program gave $code: $output"

# As a build has it: the tool becomes clang, which starts the tool again as its linker
RILICA_CLANG="$clang" RILICA_HOME="$work/home" "$rilica" cc -O2 program.c -o program
code=0
output="$(./program it)" || code=$?
[ "$output" = "it has 2 arguments" ] && [ "$code" = 7 ] || fail "the program that rilica cc made gave $code: $output"

echo "Rilica $version works: $(($(wc -c < "$package") / 1000000)) MB, for glibc $needed"
