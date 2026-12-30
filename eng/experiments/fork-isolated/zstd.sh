#!/bin/bash
source ./setup.sh
: "${ZSTD:?path to the zstd 1.5.7 source tree}"
lib="$ZSTD/lib"
units=("$lib"/{common,compress,decompress}/*.c)
flags=(-O2 -I"$lib" -DZSTD_MULTITHREAD -DZSTD_DISABLE_ASM -DZSTD_LEGACY_SUPPORT=0)
mkdir -p work/zstd
for source in "${units[@]}"; do
    clang "${ccargs[@]}" "${flags[@]}" "$source" -o "work/zstd/$(basename "$source" .c).o"
done
llvm-ar rcs work/zstd/libzstd.a work/zstd/*.o
echo "$PWD/work/zstd/libzstd.a" >work/zstd.list
clang "${ccargs[@]}" "${flags[@]}" cases/zstd-workers.c -o work/zstd.bc
FORKLAB_INPUTS=work/zstd.list ./lab build "$S" work/root.bc work/zstd.bc work/zstd.dll
FORKLAB_MIB=64 timeout 60 ./lab run work/zstd.dll >work/zstd.out
gcc -pthread "${flags[@]}" cases/zstd-workers.c "${units[@]}" -o work/zstd.native
timeout 30 work/zstd.native >work/zstd.expected
diff -u work/zstd.expected work/zstd.out
cat work/zstd.out
