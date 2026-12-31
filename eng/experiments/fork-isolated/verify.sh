#!/bin/bash
source ./setup.sh
ulimit -c 0
./build
dotnet build -m:1 -c Release -p:RunOnly=true -p:UseSharedCompilation=false -p:IntermediateOutputPath=obj/runonly/ -o "$PWD/work/runner" -v:q
runner="$PWD/work/runner/ForkLab.dll"
say() { printf '%s\n' "$*" | tee -a work/report.txt; }
: > work/report.txt
for t in basic nested tree snapshot returns cost files events watches notify shared segments filemap threads workers workerfork busy blocked waiters ipc signalfiles; do
   gcc -O2 -Wall -pthread cases/$t.c -o work/$t.native
   native=$(mktemp -d -p work)
   (cd "$native"; timeout 15 ../$t.native token) >work/$t.expected
   for opt in 0 1 2 3 2-default; do
      name=$t-O$opt
      flags=(-O"${opt%%-*}" -fno-optimize-sibling-calls -fno-inline)
      if [ "$opt" = 2-default ]; then flags=(-O2);fi
      clang "${ccargs[@]}" "${flags[@]}" cases/$t.c -o work/$name.bc
      if [ "$t" = snapshot ]; then
          llvm-dis "work/$name.bc" -o "work/$name.ll"
          grep -q 'call .*@malloc(' "work/$name.ll"
          grep -q 'load volatile i32' "work/$name.ll"
          grep -q 'store volatile i32 88' "work/$name.ll"
      fi
      ./lab build "$S" work/root.bc work/$name.bc work/$name.dll 2>work/$name.link || { tail -9 work/$name.link; exit 1; }
      dir=$(mktemp -d -p work)
      FORKLAB_DIR="$PWD/$dir" FORKLAB_TRACE=1 timeout 20 dotnet "$runner" run work/$name.dll token > work/$name.out 2> work/$name.trace || { rc=$?; echo "$name exit $rc"; tail -12 work/$name.trace; exit 1; }
      diff -u work/$t.expected work/$name.out
      if [ "$t" = snapshot ];then cmp "$native/dump.txt" "$dir/dump.txt"; fi
      say "$name PASS (stdout and exit)$([ "$t" = snapshot ] && echo ' dump.txt matches')"
   done
done
clang "${ccargs[@]}" -O1 cases/indirect.c -o work/indirect.bc
if ./lab build "$S" work/root.bc work/indirect.bc work/indirect.dll 2>work/indirect.link;then exit 1;fi
grep -q 'indirect call' work/indirect.link
say "indirect PASS (rejected at build time)"
for t in files events watches notify signalfiles blocked; do
    dir=$(mktemp -d -p work)
    FORKLAB_DIR="$PWD/$dir" FORKLAB_PORTABLE=1 timeout 20 dotnet "$runner" run work/$t-O2-default.dll >work/portable-$t.out
    diff -u work/$t.expected work/portable-$t.out
    say "$t portable PASS"
done
clang "${ccargs[@]}" -O2 -DNO_FORK cases/workers.c -o work/pool.bc
FORKLAB_PASS=none ./lab build "$S" work/root.bc work/pool.bc work/pool.dll 2>work/pool.link
timeout 20 dotnet "$runner" run work/pool.dll >work/pool.out
diff -u work/workers.expected work/pool.out
say "workers PASS (no fork transformation)"
clang "${ccargs[@]}" -O2 -DNO_POLLS cases/busy.c -o work/busy.bc
FORKLAB_POLLS=0 ./lab build "$S" work/root.bc work/busy.bc work/busy.dll 2>work/busy.link
timeout 20 dotnet "$runner" run work/busy.dll >work/busy.out
grep -q 'snapshot refused, retry after join OK' work/busy.out
say "busy PASS (EAGAIN and retry)"
clang "${ccargs[@]}" -O2 -DROUNDS=80 cases/cost.c -o work/reap.bc
./lab build "$S" work/root.bc work/reap.bc work/reap.dll 2>work/reap.link
timeout 30 dotnet "$runner" run work/reap.dll >work/reap.out
grep -q 'rounds=80 data=122' work/reap.out
say "reap PASS (80 sequential children)"
gcc -O2 -Wall -pthread cases/automatic.c -o work/automatic.native
timeout 20 work/automatic.native >work/automatic.expected
for opt in 0 2; do
    name=automatic-O$opt
    clang "${ccargs[@]}" -DCHECK_UNSUPPORTED -Ddispatch=other -Dlaunch=relay -O$opt cases/automatic.c -o work/$name.bc
    FORKLAB_PASS=auto ./lab build "$S" work/root.bc work/$name.bc work/$name.dll 2>work/$name.link
    timeout 20 dotnet "$runner" run work/$name.dll >work/$name.out
    diff -u work/automatic.expected work/$name.out
    say "$name PASS (callback, signal handler, pthread and untracked fork)"
done
if FORKLAB_PASS=auto ./lab build "$S" work/root.bc work/returns-O0.bc work/unsafe.dll 2>work/unsafe.link; then exit 1; fi
grep -q 'No child exit boundary' work/unsafe.link
say "automatic PASS (child returning to caller rejected)"
FORKLAB_PASS=hybrid ./lab build "$S" work/root.bc work/returns-O0.bc work/hybrid.dll 2>work/hybrid.link
timeout 20 dotnet "$runner" run work/hybrid.dll >work/hybrid.out
diff -u work/returns.expected work/hybrid.out
say "hybrid PASS (return through caller to main)"
FORKLAB_PASS=hybrid ./lab build "$S" work/root.bc work/indirect.bc work/indirect-hybrid.dll 2>work/indirect-hybrid.link
timeout 20 dotnet "$runner" run work/indirect-hybrid.dll
say "hybrid PASS (function pointer to fork)"
gcc -O2 -Wall cases/archive/*.c -o work/archive.native
timeout 15 work/archive.native >work/archive.expected
for opt in 0 2; do
    name=archive-O$opt
    for unit in main route leaf; do
        clang "${ccargs[@]}" -DCHECK_UNSUPPORTED -O$opt cases/archive/$unit.c -o work/$unit.o
    done
    # This member also calls fork, but no selected object references it.
    clang "${ccargs[@]}" -O$opt -Droute=unused -Dtable=unused_table cases/archive/route.c -o work/unused.o
    llvm-ar rcs work/routes.a work/route.o work/unused.o
    llvm-ar rcs work/leaves.a work/leaf.o
    printf '%s\n' "$PWD/work/main.o" "$PWD/work/leaves.a" "$PWD/work/routes.a" >work/$name.inputs
    FORKLAB_PASS=hybrid ./link-objects work/$name.inputs work/$name.dll 2>work/$name.link
    grep -q 'selected=3/4 application modules' work/$name.link
    grep -q 'indirect route' work/$name.link
    timeout 20 dotnet "$runner" run work/$name.dll >work/$name.out
    diff -u work/archive.expected work/$name.out
    say "$name PASS (two archives, saved dispatch targets and unknown callback refusal)"
done
# Promote arguments to SSA without specializing the known direct call.
clang "${ccargs[@]}" -O0 -Xclang -disable-O0-optnone cases/callback.c -o - | opt -passes=mem2reg -o work/callback.bc
FORKLAB_PASS=auto ./lab build "$S" work/root.bc work/callback.bc work/callback.dll 2>work/callback.link
grep -q 'guard dispatch' work/callback.link
timeout 20 dotnet "$runner" run work/callback.dll >work/callback.out
grep -q 'known callback resumed, returning callback refused' work/callback.out
say "callback PASS (guarded indirect call)"
gcc -O2 -Wall cases/rights.c -o work/rights.native
timeout 15 work/rights.native >work/rights.expected
clang "${ccargs[@]}" -O1 cases/rights.c -o work/rights.bc
./lab build "$S" work/root.bc work/rights.bc work/rights.dll 2>work/rights.link
FORKLAB_CHANNELS=1 timeout 20 dotnet "$runner" run work/rights.dll >work/rights.out
diff -u work/rights.expected work/rights.out
say "rights PASS (SIGIO and socket transfer after fork)"
gcc -O2 -Wall cases/selfexec.c -o work/selfexec.native
native=$(mktemp -d -p work)
(cd "$native"; timeout 15 "$OLDPWD/work/selfexec.native") >work/selfexec.expected
clang "${ccargs[@]}" -O1 cases/selfexec.c -o work/selfexec.bc
FORKLAB_PASS=auto ./lab build "$S" work/root.bc work/selfexec.bc work/selfexec.dll 2>work/selfexec.link
dir=$(mktemp -d -p work)
FORKLAB_DIR="$PWD/$dir" FORKLAB_EXEC_SELF=1 FORKLAB_TRACE=1 timeout 20 dotnet "$runner" run "$PWD/work/selfexec.dll" >work/selfexec.out 2>work/selfexec.trace
diff -u work/selfexec.expected work/selfexec.out
grep -q '^exec pid=.* command=after' work/selfexec.trace
say "selfexec PASS (new image, process identity and inheritance)"
