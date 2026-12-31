#!/bin/sh
# Installs the tool from the packages that eng/package/pack.sh made, and uses it as somebody would who has no repository:
# a library of C called from C#, and programs of C and C++, linked by hand and, on Linux, by `rilica cc` and `rilica c++`.
# That the packages can be made does not say that the tool finds libLLVM, the sysroot and Rilica's assemblies where it is
# installed.
#
#   eng/package/check.sh [DIRECTORY]
#
# DIRECTORY gets the tool, as `bin/rilica`, and keeps it. It has to be a new or empty one; unless named, it is a temporary
# one. RILICA_CLANG names the clang. On Windows this runs in Git Bash.
set -eu

root="$(cd "$(dirname "$0")/../.." && pwd)"
packages="$root/artifacts/packages"
clang="${RILICA_CLANG:-clang}"
case "$(uname -s)" in
    Linux) system=linux-x64 ;;
    *) system=win-x64 ;;
esac
package="$(ls "$packages/Rilica.$system".*.nupkg)"
version="$(basename "$package" .nupkg)"
version="${version#"Rilica.$system."}"

fail() {
    echo "eng/package/check.sh: $*" >&2
    exit 1
}

# (what programs write on Windows has its line ends)
text() {
    tr -d '\r'
}

# Runs a program: expect CODE OUTPUT COMMAND...
expect() {
    code="$1" expected="$2"
    shift 2
    actual=0
    "$@" > output 2>&1 || actual=$?
    [ "$actual" = "$code" ] && [ "$(text < output)" = "$expected" ] || fail "$* gave $actual: $(cat output)"
}

if [ $# -gt 0 ]; then
    mkdir -p "$1"
    directory="$(cd "$1" && pwd)"
    [ -z "$(ls -A "$directory")" ] || fail "$directory is not empty"
else
    directory="$(mktemp -d)"
    trap 'rm -rf "$directory"' EXIT
fi

dotnet tool install Rilica --version "$version" --source "$packages" --tool-path "$directory/bin"
if [ "$system" = linux-x64 ]; then
    rilica="$directory/bin/rilica"
    tool="$(dirname "$(readlink -f "$rilica")")"

    # libLLVM needs glibc 2.38, and the tool must not need a later one: it does if it is made on too new a system
    command -v objdump > /dev/null || fail "objdump is needed (binutils)"
    needed="$(objdump -T "$tool/rilica" | grep -o 'GLIBC_[0-9.]*' | sed 's/GLIBC_//' | sort -uV | tail -1)"
    [ -n "$needed" ] || fail "objdump does not say which glibc rilica needs"
    [ "$(printf '%s\n' "$needed" 2.38 | sort -V | tail -1)" = 2.38 ] || fail "rilica needs glibc $needed"
    needs="glibc $needed"
else
    # What a shell of Windows starts is a script, which Git Bash does not find by the name without its extension
    tool="$(dirname "$directory"/bin/.store/rilica/*/rilica.win-x64/*/tools/any/win-x64/rilica.exe)"
    rilica="$tool/rilica.exe"
    [ "$(cmd.exe //c "$(cygpath --windows "$directory/bin")\\rilica" sysroot | text)" = "$("$rilica" sysroot | text)" ] || fail "cmd does not start rilica"
    needs=Windows
fi

unset RILICA_MUSL_SYSROOT
sysroot="$("$rilica" sysroot | text)"
[ "$sysroot" -ef "$tool/sysroot/aarch64-linux-musl" ] || fail "the sysroot is $sysroot, and not the one of the package"

for file in LICENSE THIRD-PARTY-NOTICES.md sysroot/aarch64-linux-musl/COPYRIGHT sysroot/aarch64-linux-musl/LICENSE.libcxx \
    licenses/dotnet/THIRD-PARTY-NOTICES.TXT licenses/libLLVM/LICENSE.TXT licenses/libLLVMSharp/LICENSE.md \
    licenses/libLLVMSharp/NOTICE.md; do
    [ -f "$tool/$file" ] || fail "the package has no $file"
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
cat > library.h << 'END'
char *twice(const char *text);
END
cat > program.c << 'END'
#include <stdio.h>
int main(int count, char **arguments)
{
    printf("%s has %d arguments\n", arguments[1], count);
    return 7;
}
END
cat > words.cc << 'END'
#include <algorithm>
#include <any>
#include <atomic>
#include <chrono>
#include <filesystem>
#include <functional>
#include <future>
#include <iostream>
#include <map>
#include <memory>
#include <numeric>
#include <optional>
#include <random>
#include <regex>
#include <sstream>
#include <string>
#include <thread>
#include <unordered_map>
#include <variant>
#include <vector>
#if __cplusplus >= 202002L
#include <barrier>
#include <bit>
#include <concepts>
#include <coroutine>
#include <format>
#include <latch>
#include <numbers>
#include <ranges>
#include <semaphore>
#include <span>
#include <stop_token>
#endif
#if __cplusplus >= 202302L
#include <expected>
#include <flat_map>
#include <mdspan>
#include <print>
#endif
int main(int count, char **arguments)
{
    std::map<std::string, int> words;
    std::istringstream text(arguments[1]);
    for (std::string word; text >> word;) words[word]++;
    int total = std::async(std::launch::async, [&] { return static_cast<int>(words.size()); }).get();
    try {
        std::cout << words.at("a") << " of " << total << std::endl;
        return words.at("c") + count;
    } catch (const std::out_of_range &) {
        std::cout << "no c" << std::endl;
        return 7;
    }
}
END

compile() {
    "$clang" --target=aarch64-unknown-linux-musl --sysroot="$sysroot" --gcc-toolchain="$sysroot" -flto=full -O2 -Wall -Wextra -Werror -c "$@"
}
compile library.c program.c
for standard in 17 20 23; do
    compile -xc++ -std=c++$standard -nostdinc++ -isystem "$sysroot/include/c++/v1" words.cc -o words-$standard.o
done

# (for the types of the header the tool starts clang)
RILICA_CLANG="$clang" "$rilica" library library.o --header library.h -o Library.dll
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
        byte* result = Library.Exports.twice(text);
        System.Console.WriteLine(Marshal.PtrToStringUTF8((nint)result));
        NativeMemory.Free(result);
    }
}
END
output="$(dotnet run --project caller | text)"
[ "$output" = abab ] || fail "the library gave: $output"

"$rilica" compile program.o "$sysroot/lib/crt1.o" "$sysroot/lib/libc.a" --executable -o compiled.dll
expect 7 "it has 2 arguments" dotnet compiled.dll it
for standard in 17 20 23; do
    "$rilica" compile words-$standard.o "$sysroot/lib/crt1.o" "$sysroot/lib/libc++.a" "$sysroot/lib/libc++abi.a" "$sysroot/lib/libc.a" \
        --executable -o words-$standard.dll
    expect 7 "2 of 2
no c" dotnet words-$standard.dll "a b a"
done

# As a build has it: the tool becomes clang, which starts the tool again as its linker
if [ "$system" = linux-x64 ]; then
    export RILICA_CLANG="$clang" RILICA_HOME="$work/home"
    "$rilica" cc -O2 program.c -o program
    expect 7 "it has 2 arguments" ./program it
    "$rilica" c++ -O2 words.cc -o words
    expect 7 "2 of 2
no c" ./words "a b a"
else
    expect 1 "rilica cc: error: this command needs Linux" "$rilica" cc program.c -o program
fi

echo "Rilica $version works with $clang: $(($(wc -c < "$package") / 1000000)) MB, for $needs"
