#!/usr/bin/env bash
# Measures programs other than a kernel: libraries of C (zlib, Zstandard, LZ4, bzip2, SQLite, libwebp, Lua, QuickJS, Opus),
# each with a driver that times paths of it, and loops that are a driver's own, over arrays (vector) and over the points of an
# image (image), compiled in several ways and run in turns (eng/bench/programs/*.c; bench.h says how).
#
#   eng/bench/programs.sh [--runs N] [--programs NAME,NAME...] [--warm-up MILLISECONDS] [--time MILLISECONDS]
#                         [--passes N] [--values FILE] [--work DIRECTORY] [--clang CLANG] [--clean] [SUBJECT ...]
#
#   eng/bench/programs.sh
#   eng/bench/programs.sh --programs zlib,zstd native rilica "lto=rilica --lto"
#   eng/bench/programs.sh --runs 9 before=../Rilica-before rilica
#   eng/bench/programs.sh rilica "nopgo=rilica DOTNET_TieredPGO=0"
#   eng/bench/programs.sh --programs sqlite aot "split=aot --whole-functions=false"
#   eng/bench/programs.sh native rilica r2r aot "aot-v3=aot -p:IlcInstructionSet=x86-64-v3"
#   eng/bench/programs.sh native rilica musl "musl-host=musl --address-model host"
#   eng/bench/programs.sh native musl "nosimd=musl -march=armv8-a+nosimd"
#   eng/bench/programs.sh native "musl --address-model host" "crc=musl -march=armv8-a+crc --address-model host"
#   eng/bench/programs.sh --programs webp,image native "musl --address-model host" musl-aot
#   eng/bench/programs.sh native "musl --address-model host" "musl-malloc=musl --address-model host malloc-musl.o"
#   eng/bench/programs.sh --programs vector native rilica "simd=rilica -msimd128" wasmtime "wasmtime-simd=wasmtime -msimd128"
#
# A SUBJECT is a way to compile the drivers and to run them:
#
#   native             for the host, by the same clang at -O2: what the C costs with nothing in between
#   rilica             for wasm32-wasip1 with wasi-libc, to an assembly by this checkout's rilica, which
#                      eng/bench/programs/wasi-run runs
#   r2r                the same assembly and its host published with their code compiled ahead beside their CIL
#                      (ReadyToRun, eng/bench/programs/r2r): the runtime starts with that code, and its JIT
#                      compiles again what runs often
#   aot                the program and its host as one Native AOT executable (eng/bench/programs/aot).
#                      Defaults to --whole-functions because the JIT's size limits do not apply, and to
#                      --widest-vector 128 because x64 has no more there unless the SDK is told so
#   musl               for Linux on AArch64 with musl (eng/musl/build.sh, once, before), to an assembly by this
#                      checkout's rilica, which eng/bench/programs/musl-run runs. After --address-model host its
#                      pointers are addresses of the process, as those of a library that .NET code calls, and its
#                      malloc is .NET's; with malloc-musl.o after that, it is musl's
#   musl-aot           the program for Linux on AArch64 with --address-model host and its host as one Native AOT
#                      executable (eng/bench/programs/musl-aot), as aot is of the program for WASI
#   wasmtime, node     the same C linked to a module of WebAssembly by wasm-ld, on Wasmtime (WASMTIME, default
#                      wasmtime) or on Node.js (NODE, default node)
#   DIRECTORY          as rilica, by another checkout of Rilica: a worktree of the commit before a change
#   LABEL=SUBJECT      any of them under a name of its own
#
# After a subject there may be more words (so the subject is quoted). An option of clang that begins with -m is
# for the clang that compiles the C for that subject: -msimd128 has it make the vectors of WebAssembly, which
# rilica compiles to the vectors of .NET, and -mavx2 is the same for the host. For AArch64 clang makes vectors by
# itself, and none with -march=armv8-a+nosimd; with -march=armv8-a+crc zlib uses the instructions for a CRC, which clang
# does not by itself. After rilica, r2r, aot, musl, musl-aot or a directory there may also be an option of `rilica
# compile` (--lto), VARIABLE=VALUE for the environment of the run (DOTNET_TieredPGO=0), or for r2r, aot and musl-aot
# -p:PROPERTY=VALUE for the SDK that publishes them (-p:IlcInstructionSet=x86-64-v3). Without subjects they are
# native, rilica, and wasmtime and node where those are installed.
#
# A pass is a path run once over its input. In each run a driver warms a path up (--warm-up, 1000 ms) and then
# times its passes one by one (--time, for 500 ms, and --passes, 5 of them, at least). The first subject is what
# the others are compared with. For each path the script prints every subject's least and median milliseconds for
# a pass, and the ratio of its least to the first subject's; the last lines are the geometric means of those
# ratios, and of the ratios of the medians. A second table has the first pass of each path, which has in it what
# compiled the code for it, with the geometric mean of those, and the start: a run of the driver that measures
# nothing.
#
# What a path made is compared as well (a number of it, bench.h). rilica, r2r, aot, wasmtime and node run the same
# program of 32 bits: if one of them made something else than another, that is said and the script fails. Where musl or the host
# made something else, that is said only: a library may do its work in another way on a machine of 64 bits (LZ4 does), or
# with other code for a processor (Opus has sums in another order with NEON).
#
# The libraries are fetched as their releases (checked by SHA-256) and the C library as wasi-sdk's sysroot
# (eng/wasi/fetch-sysroot.sh), once, into the work directory (artifacts/bench/programs), where what clang made of
# them is kept as well: --clean compiles everything again. The input of the compressors is the tar file of
# Zstandard's release followed by wasi-libc's archive of objects: 11.8 MB of C, text and code.
#
# A run differs from the next by a few percent, and by more on a machine that does other work (on a virtual
# machine in a cloud a path took 10 or 15 ms for seconds at a time, compiled for the host as well): read the least
# and the median together, and take more runs for a difference of a few percent.
set -euo pipefail
# (to a bash before 4.4, and macOS has 3.2, an array with nothing in it is a variable that is not set)
((BASH_VERSINFO[0] > 4 || (BASH_VERSINFO[0] == 4 && BASH_VERSINFO[1] >= 4))) || set +u
export LC_ALL=C
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../.." && pwd)"
processors="$(getconf _NPROCESSORS_ONLN)"
runs=5 warm=1000 time=500 passes=5 values='' clean='' clang="${CLANG:-clang}" work="$root/artifacts/bench/programs"
programs=(zlib zstd lz4 bzip2 sqlite webp lua quickjs opus vector image)
subjects=()
# (not realpath -m, which macOS's has not: the file or the directory need not be there yet)
absolute() { if [[ "$1" == /* ]]; then echo "$1"; else echo "$PWD/$1"; fi; }
while [[ $# -gt 0 ]]; do
  case "$1" in
    --runs) runs="$2"; shift 2 ;;
    --warm-up) warm="$2"; shift 2 ;;
    --time) time="$2"; shift 2 ;;
    --passes) passes="$2"; shift 2 ;;
    --programs) IFS=, read -r -a programs <<< "$2"; shift 2 ;;
    --values) values="$(absolute "$2")"; shift 2 ;;
    --work) work="$(absolute "$2")"; shift 2 ;;
    --clang) clang="$2"; shift 2 ;;
    --clean) clean=1; shift ;;
    -h|--help) sed -n '1d; /^#/!q; p' "${BASH_SOURCE[0]}"; exit 0 ;;
    -*) echo "unknown option: $1" >&2; exit 2 ;;
    *) subjects+=("$1"); shift ;;
  esac
done

wasmtime="${WASMTIME:-wasmtime}" node="${NODE:-node}"
if [[ ${#subjects[@]} -eq 0 ]]; then
  subjects=(native rilica)
  ! command -v "$wasmtime" > /dev/null || subjects+=(wasmtime)
  ! command -v "$node" > /dev/null || subjects+=(node)
fi

# A subject in its parts: its label, its kind (native, wasmtime, node, rilica, musl), and for the last two the checkout, the
# options of `rilica compile`, the environment of the run, and what publishes it compiled ahead (r2r, aot) with
# which properties; and for every kind the options of the clang that compiles its C, with the name they give the
# directory of what it made
labels=() kinds=() checkouts=() compiles=() environments=() aheads=() publishes=() clangs=() flavors=()
for subject in "${subjects[@]}"; do
  read -r -a words <<< "$subject"
  what="${words[0]}" label="${words[0]}"
  if [[ "$what" == *=* ]]; then label="${what%%=*}" what="${what#*=}"; fi
  checkout='' compile='' environment='' ahead='' publish='' machine=''
  case "$what" in
    native|wasmtime|node) kind="$what" ;;
    rilica) kind=rilica checkout="$root" ;;
    musl) kind=musl checkout="$root" ;;
    r2r|aot) kind=rilica checkout="$root" ahead="$what" ;;
    musl-aot) kind=musl checkout="$root" ahead="$what" compile=' --address-model host' ;;
    *)
      [[ -f "$what/src/Rilica.Cli/Rilica.Cli.csproj" ]] || { echo "$what is no subject and no checkout of Rilica" >&2; exit 2; }
      kind=rilica checkout="$(cd "$what" && pwd)"
      [[ "$label" != "$what" ]] || label="$(basename "$checkout")" ;;
  esac
  for word in "${words[@]:1}"; do
    if [[ "$word" == -m* ]]; then machine+=" $word"; continue; fi
    [[ "$kind" == rilica || "$kind" == musl ]] || { echo "$subject: only an assembly of rilica's takes words other than options of clang (-m...)" >&2; exit 2; }
    if [[ "$word" == -p:* ]]; then
      [[ -n "$ahead" ]] || { echo "$subject: $word is for r2r, aot and musl-aot, which the SDK publishes" >&2; exit 2; }
      publish+=" $word"
    elif [[ "$word" == [A-Za-z_]*=* ]]; then environment+=" $word"; else compile+=" $word"; fi
  done
  # Only Native AOT can dispense with splitting large functions for the JIT. Respect an explicit override.
  if [[ "$ahead" == *aot && "$compile" != *" --whole-functions"* ]]; then
    compile+=" --whole-functions"
  fi
  # Nor has Native AOT vectors of more than 128 bits on x64 by itself (IlcInstructionSet)
  if [[ "$ahead" == *aot && "$compile" != *" --widest-vector"* && "$publish" != *IlcInstructionSet* ]]; then
    compile+=" --widest-vector 128"
  fi
  [[ " ${labels[*]} " != *" $label "* ]] || { echo "two subjects are named $label: give one a LABEL=" >&2; exit 2; }
  labels+=("$label") kinds+=("$kind") checkouts+=("$checkout") compiles+=("$compile") environments+=("$environment") aheads+=("$ahead") publishes+=("$publish")
  clangs+=("$machine") flavors+=("${machine// /}")
done
needs() { [[ " ${kinds[*]} " == *" $1 "* ]]; }

[[ -z "$clean" ]] || rm -rf "${work:?}/build" "${work:?}/tools" "${work:?}/input"
mkdir -p "$work/src" "$work/build" "$work/input"

# An archive of a release, checked and unpacked under src/NAME
fetch() {
  local url="$2" sum="$3" directory="$work/src/$1"
  [[ ! -f "$directory/.fetched-$sum" ]] || return 0
  rm -rf "${directory:?}"
  mkdir -p "$directory"
  echo "Fetching $url" >&2
  curl --fail --location --silent --show-error --retry 3 --output "$directory/archive" "$url"
  echo "$sum  $directory/archive" | sha256sum -c - > /dev/null
  tar -xf "$directory/archive" -C "$directory"
  touch "$directory/.fetched-$sum"
}

# What a program is made of: the files of its library (sources) and what they are compiled with (options)
program() {
  local at
  case "$1" in
    zlib)
      fetch zlib https://github.com/madler/zlib/releases/download/v1.3.1/zlib-1.3.1.tar.gz \
        9a93b2b7dfdac77ceba5a558a580e74667dd6fede4585b91eefb60f03b72df23
      at="$work/src/zlib/zlib-1.3.1"
      sources=("$at"/{adler32,crc32,deflate,inffast,inflate,inftrees,trees,zutil}.c)
      options=(-I"$at" -DHAVE_UNISTD_H) ;;
    zstd)
      fetch zstd https://github.com/facebook/zstd/releases/download/v1.5.7/zstd-1.5.7.tar.gz \
        eb33e51f49a15e023950cd7825ca74a4a2b43db8354825ac24fc1b7ee09e6fa3
      at="$work/src/zstd/zstd-1.5.7/lib"
      sources=("$at"/common/*.c "$at"/compress/*.c "$at"/decompress/*.c)
      # (Without the file of assembly that decodes Huffman codes on x86-64: the host runs the C that the others run)
      options=(-I"$at" -DZSTD_DISABLE_ASM) ;;
    lz4)
      fetch lz4 https://github.com/lz4/lz4/releases/download/v1.10.0/lz4-1.10.0.tar.gz \
        537512904744b35e232912055ccf8ec66d768639ff3abe5788d90d792ec5f48b
      at="$work/src/lz4/lz4-1.10.0/lib"
      sources=("$at"/{lz4,lz4hc,lz4frame,xxhash}.c)
      options=(-I"$at") ;;
    bzip2)
      fetch bzip2 https://sourceware.org/pub/bzip2/bzip2-1.0.8.tar.gz \
        ab5a03176ee106d3f0fa90e381da478ddae405918153cca248e682cd0c4a2269
      at="$work/src/bzip2/bzip2-1.0.8"
      sources=("$at"/{blocksort,huffman,crctable,randtable,compress,decompress,bzlib}.c)
      options=(-I"$at") ;;
    sqlite)
      fetch sqlite https://www.sqlite.org/2026/sqlite-autoconf-3530000.tar.gz \
        851e9b38192fe2ceaa65e0baa665e7fa06230c3d9bd1a6a9662d02380d73365a
      at="$work/src/sqlite/sqlite-autoconf-3530000"
      sources=("$at/sqlite3.c")
      # (One thread, no library loaded, and what it sorts kept in memory: WASI has no threads and no dlopen, and
      # no path of the driver is to touch a file)
      options=(-I"$at" -DSQLITE_THREADSAFE=0 -DSQLITE_OMIT_LOAD_EXTENSION -DSQLITE_TEMP_STORE=3) ;;
    webp)
      fetch webp https://storage.googleapis.com/downloads.webmproject.org/releases/webp/libwebp-1.6.0.tar.gz \
        e4ab7009bf0629fd11982d4c2aa83964cf244cffba7347ecd39019a9e38c4564
      at="$work/src/webp/libwebp-1.6.0"
      sources=("$at"/src/{dec,dsp,enc,utils}/*.c "$at"/sharpyuv/*.c)
      options=(-I"$at" -I"$at/src") ;;
    lua)
      fetch lua https://www.lua.org/ftp/lua-5.4.8.tar.gz \
        4f18ddae154e793e46eeab727c59ef1c0c0c2b744e7b94219710d76f530629ae
      at="$work/src/lua/lua-5.4.8/src"
      sources=("$at"/l{api,auxlib,baselib,code,ctype,debug,do,dump,func,gc,lex,mathlib,mem,object,opcodes,parser,state,string,strlib,table,tablib,tm,undump,vm,zio}.c)
      # (The seed of its hashes and where a sort begins are the time otherwise)
      options=(-I"$here/programs/lua" -I"$at" -D_WASI_EMULATED_SIGNAL '-Dluai_makeseed(state)=42' '-Dl_randomizePivot()=42') ;;
    quickjs)
      fetch quickjs https://bellard.org/quickjs/quickjs-2024-01-13.tar.xz \
        3c4bf8f895bfa54beb486c8d1218112771ecfc5ac3be1036851ef41568212e03
      at="$work/src/quickjs/quickjs-2024-01-13"
      sources=("$at"/{quickjs,cutils,libbf,libregexp,libunicode}.c)
      # (Its header, which the driver includes, has parameters that it does not use)
      options=(-I"$here/programs/quickjs" -isystem "$at" -fwrapv -D_GNU_SOURCE -DCONFIG_BIGNUM '-DCONFIG_VERSION="2024-01-13"') ;;
    opus)
      fetch opus https://downloads.xiph.org/releases/opus/opus-1.5.2.tar.gz \
        65c1d2f78b9f2fb20082c38cbe47c951ad5839345876e46941612ee87f9a7ce1
      at="$work/src/opus/opus-1.5.2"
      sources=()
      for file in "$at"/{celt,silk,silk/float,src}/*.c "$here/programs/opus/neon.c"; do
        [[ "$file" == *_demo.c || "$file" == */opus_compare.c ]] || sources+=("$file")
      done
      # (A product and a sum as one operation rounds once, which AArch64 has and WebAssembly has not: they would encode the
      # same sound to other bytes)
      options=(-DHAVE_CONFIG_H -ffp-contract=off -I"$here/programs/opus" -I"$at" -I"$at"/{include,celt,silk,silk/float}) ;;
    # (no library: the loops are the driver's)
    vector|image) sources=() options=() ;;
    *) echo "unknown program: $1 (zlib, zstd, lz4, bzip2, sqlite, webp, lua, quickjs, opus, vector, image)" >&2; exit 2 ;;
  esac
}

# Compiles the program's library and its driver, each file to one of the directory, several at once:
# compile NAME DIRECTORY SUFFIX OPTION... What was compiled by the same clang with the same options stays.
compile() {
  local name="$1" directory="$2" suffix="$3" stamp
  shift 3
  stamp="$("$clang" --version | head -n 1) $* ${options[*]}"
  [[ -f "$directory/.options" && "$(cat "$directory/.options")" == "$stamp" ]] || rm -rf "${directory:?}"
  mkdir -p "$directory"
  echo "$stamp" > "$directory/.options"

  # shellcheck disable=SC2016 # (the words are the inner shell's)
  [[ ${#sources[@]} -eq 0 ]] || printf '%s\0' "${sources[@]}" | xargs -0 -n 1 -P "$processors" sh -c '
    for source; do :; done
    object="$1/$(basename "$source" .c)$2"
    shift 2
    [ "$object" -nt "$source" ] || exec "$@" -o "$object"' sh "$directory" "$suffix" "$clang" "$@" "${options[@]}" -w -c
  "$clang" "$@" "${options[@]}" -I"$here/programs" -Wall -Wextra -Werror -c "$here/programs/$name.c" -o "$directory/driver$suffix"
}

# The C library, and the input: Zstandard's release as the tar file it is, and wasi-libc's objects
"$root/eng/wasi/fetch-sysroot.sh" > /dev/null
sysroot="$(printf '%s\n' "$root"/artifacts/wasi-sysroot/*/ | sort | tail -n 1)"
sysroot="${RILICA_WASI_SYSROOT:-${sysroot%/}}"
lto="$(printf '%s\n' "$sysroot"/lib/wasm32-wasip1/llvm-lto/*/ | sort | tail -n 1)"
lto="${lto%/}"
[[ -f "$lto/libc.a" ]] || { echo "$sysroot has no lib/wasm32-wasip1/llvm-lto: a sysroot of wasi-sdk is expected" >&2; exit 1; }
target=(--target=wasm32-wasip1 --sysroot="$sysroot")
# (macOS has its headers in an SDK, whose place only Apple's own clang knows by itself)
host=()
[[ "$(uname -s)" != Darwin ]] || host=(-isysroot "$(xcrun --show-sdk-path)")
musl="${RILICA_MUSL_SYSROOT:-$root/artifacts/musl-sysroot/aarch64}"
! needs musl || [[ -f "$musl/lib/libc.a" ]] || { echo "$musl has no lib/libc.a: run eng/musl/build.sh" >&2; exit 1; }

program zstd
if [[ ! -f "$work/input/input" ]]; then
  gzip -dc "$work/src/zstd/archive" > "$work/input/input.partial"
  cat "$sysroot/lib/wasm32-wasip1/libc.a" >> "$work/input/input.partial"
  mv "$work/input/input.partial" "$work/input/input"
fi

# What LLVM's code for WebAssembly calls and the sysroot has not (a product of 128 bits): wasi-sdk's own build
if needs wasmtime || needs node; then
  fetch builtins https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-25/libclang_rt.builtins-wasm32-wasi-25.0.tar.gz \
    13aca55665321200b9659b292615adf5110ace9e891ab94511badd970553ca18
  builtins="$work/src/builtins/libclang_rt.builtins-wasm32-wasi-25.0/libclang_rt.builtins-wasm32.a"
fi

# The tools of each checkout of Rilica: the compiler, and the host that runs what it made. A checkout is built
# again in every run of this script, since it is what changes
tools=() built=$'\n'
for ((s = 0; s < ${#labels[@]}; s++)); do
  tools+=('')
  [[ "${kinds[s]}" == rilica || "${kinds[s]}" == musl ]] || continue
  tools[s]="$work/tools/$(printf '%s' "${checkouts[s]}" | sha256sum | cut -c 1-12)"
  [[ "$built" != *$'\n'"${checkouts[s]}"$'\n'* ]] || continue
  echo "Building ${checkouts[s]}" >&2
  for project in src/Rilica.Cli:cli eng/bench/programs/wasi-run:run eng/bench/programs/musl-run:musl samples/WasiRun:run samples/MuslRun:musl; do
    # (an older checkout has the hosts among its samples, or none for musl, and is no subject that needs one then)
    [[ -d "${checkouts[s]}/${project%:*}" ]] || continue
    dotnet build "${checkouts[s]}/${project%:*}" -c Release -o "${tools[s]}/${project#*:}" --nologo -v quiet > "$work/build.log" 2>&1 ||
      { cat "$work/build.log" >&2; exit 1; }
  done
  built+="${checkouts[s]}"$'\n'
done

# Publishes a program and its host compiled ahead: publish SUBJECT-NUMBER NAME
publish() {
  local s="$1" name="$2" words
  read -r -a words <<< "${publishes[s]}"
  dotnet publish "$here/programs/${aheads[s]}" -c Release -p:Program="$work/build/rilica/${labels[s]}/$name.dll" "${words[@]}" \
    -o "$work/build/${aheads[s]}/${labels[s]}/$name" --nologo -v quiet > "$work/build.log" 2>&1 || { cat "$work/build.log" >&2; exit 1; }
}

# The directories that a program has been compiled to in this run, one to a line
is_compiled() { [[ "$compiled" == *$'\n'"$1"$'\n'* ]]; }

for name in "${programs[@]}"; do
  program "$name"
  echo "Compiling $name" >&2
  compiled=$'\n'
  for ((s = 0; s < ${#labels[@]}; s++)); do
    read -r -a machine <<< "${clangs[s]}"
    case "${kinds[s]}" in
      native)
        directory="$work/build/native${flavors[s]}/$name"
        ! is_compiled "$directory" || continue
        compile "$name" "$directory" .o "${host[@]}" -O2 "${machine[@]}"
        "$clang" "${host[@]}" "$directory"/*.o -lm -o "$directory/$name" ;;

      # A module of WebAssembly as wasm-ld links it, with the stack that Rilica gives a program (1 MiB) and with
      # copies and fills as instructions, which is what Rilica makes of them as well
      wasmtime|node)
        directory="$work/build/wasm${flavors[s]}/$name"
        ! is_compiled "$directory" || continue
        compile "$name" "$directory" .o "${target[@]}" -O2 -mbulk-memory "${machine[@]}"
        "$clang" "${target[@]}" -nodefaultlibs "$directory"/*.o -lc "$builtins" -Wl,-z,stack-size=1048576 -o "$directory/$name.wasm" ;;

      rilica)
        directory="$work/build/bitcode${flavors[s]}/$name"
        is_compiled "$directory" || compile "$name" "$directory" .bc "${target[@]}" -O2 -emit-llvm "${machine[@]}"
        mkdir -p "$work/build/rilica/${labels[s]}"
        read -r -a words <<< "${compiles[s]}"
        # (the host of an executable compiled ahead names the program's types, so they are of one namespace)
        [[ -z "${aheads[s]}" ]] || words+=(--namespace Bench)
        "${tools[s]}/cli/rilica" compile "$directory"/*.bc "$lto/crt1-command.o" "$lto/libc.a" --export _start \
          --import wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi "${words[@]}" \
          -o "$work/build/rilica/${labels[s]}/$name.dll"
        if [[ -n "${aheads[s]}" ]]; then
          # The assembly and its host compiled ahead by the SDK: with their CIL for the runtime (ReadyToRun), or
          # as one executable (Native AOT)
          publish "$s" "$name"
        fi ;;

      # For Linux on AArch64 with musl (eng/musl/build.sh)
      musl)
        directory="$work/build/bitcode-musl${flavors[s]}/$name"
        is_compiled "$directory" || compile "$name" "$directory" .bc --target=aarch64-unknown-linux-musl \
          --sysroot="$musl" -fno-pic -O2 -emit-llvm "${machine[@]}"
        mkdir -p "$work/build/rilica/${labels[s]}"
        read -r -a words <<< "${compiles[s]}"
        # (an object of the sysroot is named without its directory)
        words=("${words[@]/#malloc-musl.o/$musl/lib/malloc-musl.o}")
        [[ -z "${aheads[s]}" ]] || words+=(--namespace Bench)
        "${tools[s]}/cli/rilica" compile "$directory"/*.bc "$musl/lib/crt1.o" "$musl/lib/libc.a" --export _start_c \
          --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
          --reference "${tools[s]}/musl/Rilica.LinuxSyscalls.dll" "${words[@]}" \
          -o "$work/build/rilica/${labels[s]}/$name.dll"
        [[ -z "${aheads[s]}" ]] || publish "$s" "$name" ;;
    esac
    compiled+="$directory"$'\n'
  done
done

# The command that runs a program's driver as a subject (command), and the driver's input as it sees it (input)
command_of() {
  local s="$1" name="$2"
  input=/input
  case "${kinds[s]}" in
    native) command=("$work/build/native${flavors[s]}/$name/$name") input="$work/input/input" ;;
    wasmtime) command=("$wasmtime" run --dir "$work/input::/" "$work/build/wasm${flavors[s]}/$name/$name.wasm") ;;
    # (Node.js 22 crashes in some runs when its collector runs inside a call of WASI that V8 made a fast call of:
    # fd_write counts the memory it takes, and that may start a collection. Without fast calls it does not, and
    # the drivers call WASI a few times in a pass)
    node) command=("$node" --no-warnings --no-turbo-fast-api-calls "$here/programs/wasi.mjs" "$work/input" "$work/build/wasm${flavors[s]}/$name/$name.wasm") ;;
    musl)
      read -r -a command <<< "${environments[s]}"
      if [[ -n "${aheads[s]}" ]]; then
        command=(env "${command[@]}" "$work/build/musl-aot/${labels[s]}/$name/run" --root "$work/input")
      else
        command=(env "${command[@]}" dotnet "${tools[s]}/musl/MuslRun.dll" --root "$work/input" "$work/build/rilica/${labels[s]}/$name.dll")
      fi ;;
    rilica)
      read -r -a command <<< "${environments[s]}"
      if [[ "${aheads[s]}" == aot ]]; then
        command=(env "${command[@]}" "$work/build/aot/${labels[s]}/$name/run" --dir "/=$work/input")
      elif [[ "${aheads[s]}" == r2r ]]; then
        command=(env "${command[@]}" dotnet "$work/build/r2r/${labels[s]}/$name/run.dll" --dir "/=$work/input")
      else
        command=(env "${command[@]}" dotnet "${tools[s]}/run/WasiRun.dll" --dir "/=$work/input" "$work/build/rilica/${labels[s]}/$name.dll")
      fi ;;
  esac
}

: > "$work/values"
failed=''
# (a bash before 5 does not know the time: then what it takes to start date is in the start of a program as well)
nanoseconds() { if [[ -n "${EPOCHREALTIME:-}" ]]; then echo "${EPOCHREALTIME/./}000"; else date +%s%N; fi; }
for ((run = 0; run < runs; run++)); do
  for name in "${programs[@]}"; do
    # Each round begins with another subject: whatever the machine does to the first or the last, it does to each
    for ((k = 0; k < ${#labels[@]}; k++)); do
      s=$(((run + k) % ${#labels[@]}))
      command_of "$s" "$name"
      echo "Run $((run + 1)) of $runs: $name, ${labels[s]}" >&2

      # The start: the driver with a path that it has not, so that it reads its input and ends
      start="$(nanoseconds)"
      if ! "${command[@]}" "$input" - > /dev/null; then echo "$name failed to start as ${labels[s]}" >&2; failed=1; continue; fi
      echo "${labels[s]} $name.(start) $(($(nanoseconds) - start))" >> "$work/values"

      if ! "${command[@]}" -w "$warm" -t "$time" -p "$passes" "$input" > "$work/output"; then
        echo "$name failed as ${labels[s]}" >&2
        failed=1
      fi
      awk -v label="${labels[s]}" '!/^#/ && NF == 5 { print label, $0 }' "$work/output" >> "$work/values"
    done
  done
done

[[ -z "$values" ]] || cp "$work/values" "$values"

echo "clang     $("$clang" --version | head -n 1)"
! { needs rilica || needs musl; } || echo ".NET      $(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" { version = $2 } END { print version }')"
! needs wasmtime || echo "wasmtime  $("$wasmtime" --version)"
! needs node || echo "node      $("$node" --version)"
processor="$(sysctl -n machdep.cpu.brand_string 2> /dev/null || awk -F ': *' '/^model name/ { print $2; exit }' /proc/cpuinfo 2> /dev/null)" || true
echo "processor $processor, $processors of them"

# (what a library computes by floating point with other code on AArch64 is only the same where the host is one)
otherwise=opus.music
[[ "$(uname -m)" != aarch64 && "$(uname -m)" != arm64 ]] || otherwise=''
awk -v labels="${labels[*]}" -v kinds="${kinds[*]}" -v runs="$runs" -v otherwise="$otherwise" '
  # The values of a column for a subject and a path, least first, into sorted
  function load(column, subject, name,    key, i, j, t) {
    key = subject SUBSEP name
    for (i = 1; i <= n[key]; i++) {
      t = value[column, key, i]
      for (j = i - 1; j >= 1 && sorted[j] > t; j--) sorted[j + 1] = sorted[j]
      sorted[j + 1] = t
    }
    return n[key] + 0
  }

  function median(size) { return sorted[int((size + 1) / 2)] }

  function heading(columns, what,    s) {
    printf "\n%-17s", ""
    for (s = 1; s <= subjects; s++) printf "%28s", label[s]
    printf "\n%-17s", ""
    for (s = 1; s <= subjects; s++) printf "%28s", columns
    printf "   (%s, of %d runs)\n", what, runs
  }

  function geomean(title, sums, counts,    s) {
    printf "%-17s", title
    for (s = 1; s <= subjects; s++) {
      if (counts[s]) printf "%27.2fx", exp(sums[s] / counts[s])
      else printf "%28s", "-"
    }
    printf "\n"
  }

  {
    if (!($2 in seen)) { seen[$2] = 1; order[++names] = $2 }
    key = $1 SUBSEP $2
    n[key]++
    for (column = 3; column <= 5; column++) value[column, key, n[key]] = $column / 1000000
    if (NF == 6) {
      if (!(key in made)) made[key] = $6
      else if (made[key] != $6) made[key] = "several numbers"
    }
  }

  END {
    subjects = split(labels, label, " ")
    split(kinds, kind, " ")

    heading("least  median  ratio", "ms for a pass")
    for (i = 1; i <= names; i++) {
      if (order[i] ~ /\(start\)$/) continue
      size = load(3, label[1], order[i])
      base = size ? sorted[1] : 0
      size = load(4, label[1], order[i])
      middle = size ? median(size) : 0
      printf "%-17s", order[i]
      for (s = 1; s <= subjects; s++) {
        size = load(3, label[s], order[i])
        if (!size) { printf "%28s", "-"; continue }
        least = sorted[1]
        load(4, label[s], order[i])
        ratio = base > 0 ? least / base : 0
        if (ratio > 0) { logs[s] += log(ratio); ratios[s]++ }
        if (middle > 0) { medians[s] += log(median(size) / middle); middles[s]++ }
        printf "%13.2f %7.2f %5.2fx", least, median(size), ratio
      }
      printf "\n"
    }
    geomean("geomean", logs, ratios)
    geomean("of medians", medians, middles)

    split("", logs); split("", ratios)
    heading("median  ratio", "ms for the first pass, and for a start")
    for (i = 1; i <= names; i++) {
      start = order[i] ~ /\(start\)$/
      column = start ? 3 : 5
      size = load(column, label[1], order[i])
      base = size ? median(size) : 0
      printf "%-17s", order[i]
      for (s = 1; s <= subjects; s++) {
        size = load(column, label[s], order[i])
        if (!size) { printf "%28s", "-"; continue }
        ratio = base > 0 ? median(size) / base : 0
        if (ratio > 0 && !start) { logs[s] += log(ratio); ratios[s]++ }
        printf "%19.2f %7.2fx", median(size), ratio
      }
      printf "\n"
    }
    geomean("of first passes", logs, ratios)

    # What each subject made of a path. Those that run the program of 32 bits (rilica, wasmtime, node) made the
    # same, or one of them is wrong; the host may have made something else, where a library does on 64 bits
    for (i = 1; i <= names; i++) {
      split("", reference)
      for (s = 1; s <= subjects; s++) {
        key = label[s] SUBSEP order[i]
        if (!(key in made)) continue
        group = kind[s] == "native" || kind[s] == "musl" ? "native" : "wasm32"
        if (kind[s] == "musl" && otherwise != "" && index(order[i], otherwise) == 1) group = "musl"
        if (!(group in reference)) { reference[group] = made[key]; of[group] = label[s] }
        if (made[key] == reference[group] && made[key] != "several numbers") continue
        wrong = wrong sprintf("%s: %s made %s, %s %s\n", order[i], label[s], made[key], of[group], reference[group])
      }
      if (("native" in reference) && ("wasm32" in reference) && reference["native"] != reference["wasm32"])
        notes = notes sprintf("%s: the host made something else than the programs of 32 bits\n", order[i])
      if (("native" in reference) && ("musl" in reference) && reference["native"] != reference["musl"])
        notes = notes sprintf("%s: the host made something else than the programs for AArch64\n", order[i])
    }
    if (notes != "") printf "\n%s", notes
    if (wrong != "") printf "\n%s", wrong
    exit wrong != "" ? 1 : 0
  }' "$work/values" || failed=1

[[ -z "$failed" ]]
