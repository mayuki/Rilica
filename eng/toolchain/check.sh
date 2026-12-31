#!/bin/sh
# Builds C projects with their own Makefiles, as somebody would who has them lying there, and runs what comes out:
#
# - Lua by `rilica make`: its Makefile names gcc as its compiler, makes an archive with the host's ar, and links two programs
#   with it.
# - zlib by `rilica env ./configure`, which tries whether there can be shared libraries: its shared library with its version
#   script, called from C#, and its static one with the programs that test it. Then the shared library again with a rilica.json.
#
#   eng/toolchain/check.sh
#
# RILICA names the rilica to use (default: the one on PATH; it is not built here), and RILICA_CLANG the clang. The sources
# are kept in artifacts/toolchain.
set -eu

root="$(cd "$(dirname "$0")/../.." && pwd)"
output="$root/artifacts/toolchain"
rilica="$(command -v "${RILICA:-rilica}")" || {
    echo "There is no rilica: name one with RILICA, or install the packages of eng/package/pack.sh" >&2
    exit 1
}
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
export RILICA_HOME="$work/home"

fail() {
    echo "eng/toolchain/check.sh: $*" >&2
    exit 1
}

# Makes a directory of a release in $work: fetch NAME SHA256 URL
fetch() {
    # (an archive is named after the sum that it was checked by, and gets that name when it is whole)
    archive="$output/$1-$2.tar.gz"
    if [ ! -f "$archive" ]; then
        echo "Fetching $3"
        mkdir -p "$output"
        curl --fail --location --silent --show-error --retry 3 --output "$work/fetched" "$3"
        echo "$2  $work/fetched" | sha256sum -c - > /dev/null || fail "$3 is not the archive that this script was written for (SHA-256 $2)"
        mv "$work/fetched" "$archive"
    fi
    tar -xzf "$archive" -C "$work"
}

# Runs a program of a build: expect CODE OUTPUT COMMAND...
expect() {
    code="$1" text="$2"
    shift 2
    actual=0
    result="$("$@" 2>&1)" || actual=$?
    [ "$actual" = "$code" ] && [ "$result" = "$text" ] || fail "$* gave $actual: $result"
}

fetch lua-5.4.8 4f18ddae154e793e46eeab727c59ef1c0c0c2b744e7b94219710d76f530629ae https://www.lua.org/ftp/lua-5.4.8.tar.gz
cd "$work/lua-5.4.8"
start="$(date +%s)"
"$rilica" make -j4 > "$work/lua.log" 2>&1 || {
    cat "$work/lua.log" >&2
    fail "Lua was not built"
}
seconds="$(($(date +%s) - start))"
[ -f src/lua.dll ] || fail "another compiler built Lua: there is no src/lua.dll"
expect 0 5050 src/lua -e 'local sum = 0; for i = 1, 100 do sum = sum + i end; print(sum)'
expect 37 "" src/lua -e 'os.exit(37)'
echo 'print(string.format("%s %d", ..., select("#", ...)))' > script.lua
expect 0 "" src/luac -o script.luac script.lua
expect 0 "a 1" src/lua script.luac a
echo "rilica make builds Lua 5.4.8, which runs: $seconds s"

fetch zlib-1.3.1 9a93b2b7dfdac77ceba5a558a580e74667dd6fede4585b91eefb60f03b72df23 https://github.com/madler/zlib/releases/download/v1.3.1/zlib-1.3.1.tar.gz
cd "$work/zlib-1.3.1"
start="$(date +%s)"
{ "$rilica" env ./configure && "$rilica" env make -j4 libz.so.1.3.1 static; } > "$work/zlib.log" 2>&1 || {
    cat "$work/zlib.log" >&2
    fail "zlib was not built"
}
seconds="$(($(date +%s) - start))"
cmp libz.so.1.3.1 libz.dll || fail "libz.so.1.3.1 and libz.dll are not the same"
./example > example.log || fail "zlib's example gave $?: $(cat example.log)"

# (the programs that are linked with the shared library cannot be made: the build has to say why)
if "$rilica" env make -j4 > all.log 2>&1 || ! grep -q 'libz.so.1.3.1 is a .NET assembly and cannot be linked into a C program' all.log; then
    fail "make of all of zlib gave: $(cat all.log)"
fi

mkdir caller
cat > caller/caller.csproj << 'END'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <RollForward>LatestMajor</RollForward>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="../libz.dll" />
  </ItemGroup>
</Project>
END
cat > caller/Program.cs << 'END'
using System.Reflection;
using static libz.Exports;

if (args is [var other])
{
    Console.WriteLine(FunctionsOf(Assembly.LoadFrom(other).GetType("ZLib.Exports")!));
    return;
}

unsafe
{
    byte[] text = [.. Enumerable.Range(0, 100_000).Select(static i => (byte)(i * i >> 8))], packed = new byte[200_000], unpacked = new byte[text.Length];
    long packedLength = packed.Length, unpackedLength = unpacked.Length;
    fixed (byte* a = text, b = packed, c = unpacked)
    {
        int first = compress2(b, &packedLength, a, text.Length, 9), second = uncompress(c, &unpackedLength, b, packedLength);
        Console.WriteLine($"{first} {second} {packedLength < text.Length} {text.AsSpan().SequenceEqual(unpacked)}");
    }

    Console.WriteLine(FunctionsOf(typeof(libz.Exports)).Split(' ').Length);
}

static string FunctionsOf(Type exports) =>
    string.Join(' ', exports.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(static method => method.Name).Order(StringComparer.Ordinal));
END
expect 0 "0 0 True True
88" dotnet run --project caller
echo "zlib 1.3.1 is configured and built, and C# calls its 88 functions: $seconds s"

cat > rilica.json << 'END'
{
  "targets": {
    "libz.so.1.3.1": {
      "assemblyName": "ZLib",
      "exports": ["compress2", "compressBound", "crc32", "uncompress", "zlibVersion"],
      "copyTo": "dist/ZLib.dll"
    }
  }
}
END
rm libz.so.1.3.1
"$rilica" env make libz.so.1.3.1 > settings.log 2>&1 || fail "zlib with a rilica.json gave: $(cat settings.log)"
cmp ZLib.dll dist/ZLib.dll || fail "ZLib.dll and dist/ZLib.dll are not the same"
expect 0 "compress2 compressBound crc32 uncompress zlibVersion" dotnet run --project caller --no-build -- "$PWD/dist/ZLib.dll"
echo "zlib 1.3.1 with a rilica.json has the 5 functions that it names"
