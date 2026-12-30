#!/bin/bash
source ./setup.sh
for model in host isolated; do
    for name in ordinary threads; do
        args=()
        object="work/$name.bc"
        if [[ "$name" == threads ]]; then object=work/threads-O2-default.bc; fi
        if [[ "$name" == ordinary ]]; then args+=(work/z/libz.a); fi
        "$CLI/rilica" compile --executable --address-model "$model" -o "work/$name-$model.dll" \
            "$S/lib/crt1.o" "$object" "${args[@]}" "$S/lib/libc.a"
    done
    timeout 10 dotnet work/threads-"$model".dll >work/stock-"$model".log 2>&1 || test "$?" = 6
    cat work/stock-"$model".log
done
