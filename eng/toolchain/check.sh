#!/bin/sh
# Builds C projects with their own Makefiles, as somebody would who has them lying there, and runs what comes out:
#
# - Lua by `rilica make`: its Makefile names gcc as its compiler, makes an archive with the host's ar, and links two programs
#   with it.
# - zlib by `rilica env ./configure`, which tries whether there can be shared libraries: its shared library with its version
#   script, called from C#, and its static one with the programs that test it. Then the shared library again with a rilica.json,
#   which has its functions take the types of zlib.h, and once more with the header named in LDFLAGS.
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
        # (Linux has sha256sum, and macOS shasum)
        if command -v sha256sum > /dev/null; then digest=sha256sum; else digest="shasum -a 256"; fi
        echo "$2  $work/fetched" | $digest -c - > /dev/null || fail "$3 is not the archive that this script was written for (SHA-256 $2)"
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
      "exports": ["compress2", "compressBound", "crc32", "deflate", "deflateEnd", "deflateInit_", "uncompress", "zlibVersion"],
      "headers": ["zlib.h"],
      "copyTo": "dist/ZLib.dll"
    }
  }
}
END
rm libz.so.1.3.1
"$rilica" env make libz.so.1.3.1 > settings.log 2>&1 || fail "zlib with a rilica.json gave: $(cat settings.log)"
cmp ZLib.dll dist/ZLib.dll || fail "ZLib.dll and dist/ZLib.dll are not the same"
cmp ZLib.types.json dist/ZLib.types.json || fail "ZLib.types.json and dist/ZLib.types.json are not the same"
expect 0 "compress2 compressBound crc32 deflate deflateEnd deflateInit_ uncompress zlibVersion" \
    dotnet run --project caller --no-build -- "$PWD/dist/ZLib.dll"

mkdir typed
sed 's|\.\./libz\.dll|../dist/ZLib.dll|' caller/caller.csproj > typed/typed.csproj
cat > typed/Program.cs << 'END'
using ZLib;
using static ZLib.Constants;
using static ZLib.Exports;

unsafe
{
    byte[] text = [.. Enumerable.Range(0, 100_000).Select(static i => (byte)(i * i >> 8))], packed = new byte[200_000], unpacked = new byte[text.Length];
    fixed (byte* a = text, b = packed, c = unpacked)
    {
        z_stream stream = new() { next_in = a, avail_in = (uint)text.Length, next_out = b, avail_out = (uint)packed.Length };
        int first = deflateInit_(&stream, Z_BEST_COMPRESSION, zlibVersion(), sizeof(z_stream)), last = deflate(&stream, flush: Z_FINISH), end = deflateEnd(&stream);
        ulong unpackedLength = (ulong)unpacked.Length;
        int back = uncompress(c, &unpackedLength, b, stream.total_out);
        Console.WriteLine($"{first == Z_OK} {last == Z_STREAM_END} {end} {back} {stream.total_in} {stream.adler == adler(text)} {text.AsSpan().SequenceEqual(unpacked)} {ZLIB_VERSION}");
    }
}

static ulong adler(byte[] text)
{
    var (low, high) = (1u, 0u);
    foreach (byte value in text)
    {
        low = (low + value) % 65521;
        high = (high + low) % 65521;
    }

    return high << 16 | low;
}
END
expect 0 "True True 0 0 100000 True True 1.3.1" dotnet run --project typed
echo "zlib 1.3.1 with a rilica.json has the 8 functions that it names, with the types of zlib.h"

# (the programs of the build are linked with the LDFLAGS too, and have no types for others)
rm rilica.json libz.so.1.3.1 example
"$rilica" env make libz.so.1.3.1 example LDFLAGS=-Wl,--rilica-header=zlib.h > flags.log 2>&1 || fail "zlib with a header in LDFLAGS gave: $(cat flags.log)"
grep -q '"inflateInit2_"' libz.types.json || fail "libz.types.json has no inflateInit2_"
./example > example.log || fail "zlib's example gave $?: $(cat example.log)"
echo "zlib 1.3.1 with a header in LDFLAGS has its types"
