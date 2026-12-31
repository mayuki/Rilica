#!/bin/sh
# Builds a C project with its own Makefile by `rilica make`, as somebody would who has it lying there, and runs what comes
# out: Lua, whose Makefile names gcc as its compiler, makes an archive with the host's ar, and links two programs with it.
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
