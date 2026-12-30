#!/bin/bash
source ./setup.sh
: "${Z:?zlib 1.3.1 sources}"
mkdir -p work/z
for unit in adler32 compress crc32 deflate trees zutil; do
    clang "${ccargs[@]}" -O2 "$Z/$unit.c" -o "work/z/$unit.o"
done
llvm-ar rcs work/z/libz.a work/z/*.o
echo "$PWD/work/z/libz.a" > work/z.list
clang "${ccargs[@]}" -O2 -I"$Z" cases/ordinary.c -o work/ordinary.bc
for mode in none legacy yes; do
    FORKLAB_PASS=$mode FORKLAB_INPUTS=work/z.list ./lab build "$S" work/root.bc work/ordinary.bc work/$mode.dll
done
