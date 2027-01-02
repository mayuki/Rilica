#!/bin/sh
# Installs the tool from the packages that eng/package/pack.sh made, and uses it as somebody would who has no repository:
# a library of C called from C#, and programs of C and C++, linked by hand and, but for Windows, by `rilica cc` and `rilica c++`.
# An application runs one of them with the packages of the libraries. That the packages can be made does not say that the tool
# finds libLLVM, the sysroot and Rilica's assemblies where it is installed.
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
    Darwin) system=osx-arm64 ;;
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

# (on macOS on Arm64, the SDK takes a tool that names no framework, as one for a runtime does not, for one from before .NET 6, and
# looks for a host for x64, of which it makes no use. nuget.org, where users install from, has it)
source=--source
[ "$system" != osx-arm64 ] || source=--add-source
dotnet tool install Rilica --version "$version" $source "$packages" --tool-path "$directory/bin"
if [ "$system" != win-x64 ]; then
    rilica="$directory/bin/rilica"
    tool="$(dirname "$(readlink -f "$rilica")")"
fi
if [ "$system" = linux-x64 ]; then
    # libLLVM needs glibc 2.38, and the tool must not need a later one: it does if it is made on too new a system
    command -v objdump > /dev/null || fail "objdump is needed (binutils)"
    needed="$(objdump -T "$tool/rilica" | grep -o 'GLIBC_[0-9.]*' | sed 's/GLIBC_//' | sort -uV | tail -1)"
    [ -n "$needed" ] || fail "objdump does not say which glibc rilica needs"
    [ "$(printf '%s\n' "$needed" 2.38 | sort -V | tail -1)" = 2.38 ] || fail "rilica needs glibc $needed"
    needs="glibc $needed"

    # (this system may have a real one, which goes before)
    [ -f "$tool/libxml2.so.16" ] || fail "the package has no libxml2.so.16"
elif [ "$system" = osx-arm64 ]; then
    # Nothing that Homebrew installs is needed, and no later macOS than 15
    for file in "$tool/rilica" "$tool"/*.dylib; do
        for library in $(otool -L "$file" | awk 'NR > 1 { print $1 }'); do
            case "$library" in
                /usr/lib/* | /System/Library/*) ;;
                @rpath/* | @loader_path/*) [ -f "$tool/${library#*/}" ] || fail "the package has no $library, which $file needs" ;;
                *) fail "$file needs $library" ;;
            esac
        done
    done
    needed="$(for file in "$tool/rilica" "$tool"/*.dylib; do otool -l "$file"; done | awk '$1 == "minos" { print $2 }' | sort -uV | tail -1)"
    [ -n "$needed" ] || fail "otool does not say which macOS the tool needs"
    [ "$(printf '%s\n' "$needed" 15.0 | sort -V | tail -1)" = 15.0 ] || fail "the tool needs macOS $needed"
    needs="macOS $needed"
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
    sysroot/aarch64-linux-musl/NOTICES.musl licenses/dotnet/THIRD-PARTY-NOTICES.TXT licenses/libLLVM/LICENSE.TXT \
    licenses/libLLVMSharp/LICENSE.md licenses/libLLVMSharp/NOTICE.md $([ "$system" != osx-arm64 ] || echo licenses/z3/LICENSE.txt licenses/zstd/LICENSE licenses/zstd/NOTICES); do
    [ -s "$tool/$file" ] || fail "the package has no $file"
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
#include <future>
#include <iostream>
#include <map>
#include <sstream>
#include <stdexcept>
#include <string>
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
    "$clang" --target=aarch64-unknown-linux-musl --sysroot="$sysroot" --gcc-toolchain="$sysroot" -flto=full -O2 -Wall -Wextra -Werror "$@"
}
compile -c library.c program.c
compile_cxx() {
    compile -xc++ -nostdinc++ -isystem "$sysroot/include/c++/v1" "$@"
}
compile_cxx -c words.cc -o words.o

# The headers of libc++ are of one version for all of clang (those with a dot or _ in front are its own)
for header in "$sysroot"/include/c++/v1/[a-z]*; do
    case "$(basename "$header")" in
        *.*) ;;
        *) [ ! -f "$header" ] || echo "#include <$(basename "$header")>" ;;
    esac
done > headers.cc
[ "$(wc -l < headers.cc)" -gt 90 ] || fail "libc++ has too few headers: $(cat headers.cc)"
for standard in 03 11 14 17 20 23 2c; do
    compile_cxx -std=c++$standard -fsyntax-only headers.cc
done
compile_cxx -std=c++20 -fno-exceptions -fno-rtti -fsyntax-only headers.cc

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
dotnet build caller -o called
expect 0 abab dotnet called/caller.dll

"$rilica" compile program.o "$sysroot/lib/crt1.o" "$sysroot/lib/libc.a" --executable -o compiled.dll
expect 7 "it has 2 arguments" dotnet compiled.dll it
"$rilica" compile words.o "$sysroot/lib/crt1.o" "$sysroot/lib/libc++.a" "$sysroot/lib/libc++abi.a" "$sysroot/lib/libc.a" --executable -o words.dll
expect 7 "2 of 2
no c" dotnet words.dll "a b a"

# An application has the assembly of a program from elsewhere, and what runs it from the packages. (Not in the user's cache of
# packages, which would keep those of this version when they are made again)
source="$packages"
! command -v cygpath > /dev/null || source="$(cygpath --mixed "$packages")"
mkdir host
cat > host/host.csproj << END
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <RollForward>LatestMajor</RollForward>
    <RestoreAdditionalProjectSources>$source</RestoreAdditionalProjectSources>
    <RestorePackagesPath>packages</RestorePackagesPath>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Rilica.LinuxSyscalls" Version="[$version]" />
    <Reference Include="../compiled.dll" />
  </ItemGroup>
</Project>
END
cat > host/Program.cs << 'END'
using var output = new System.IO.MemoryStream();
int code = await Compiled.RunAsync(new Rilica.LinuxSyscalls.ProgramOptions { Arguments = ["it"], StandardOutput = output });
System.Console.Write(System.Text.Encoding.UTF8.GetString(output.ToArray()));
return code;
END
dotnet build host -o hosted
expect 7 "it has 2 arguments" dotnet hosted/host.dll

# (where the tool cannot load its own libLLVM on macOS, it takes Homebrew's)
if [ "$system" = osx-arm64 ]; then
    DYLD_PRINT_LIBRARIES=1 "$rilica" library library.o --export twice -o Loaded.dll 2> loaded
    grep -qF "$tool/libLLVM.dylib" loaded || fail "the tool has another libLLVM than its own: $(grep LLVM loaded)"
fi

# As a build has it: the tool becomes clang, which starts the tool again as its linker
if [ "$system" != win-x64 ]; then
    export RILICA_CLANG="$clang" RILICA_HOME="$work/home"
    "$rilica" cc -O2 program.c -o program
    expect 7 "it has 2 arguments" ./program it
    "$rilica" c++ -O2 words.cc -o words
    expect 7 "2 of 2
no c" ./words "a b a"
else
    expect 1 "rilica cc: error: this command needs Linux or macOS" "$rilica" cc program.c -o program
fi

echo "Rilica $version works with $clang: $(($(wc -c < "$package") / 1000000)) MB, for $needs"
