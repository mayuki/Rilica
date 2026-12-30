#!/bin/bash
source ./setup.sh
for model in host isolated; do
    for name in ordinary threads; do
        args=()
        if [[ "$name" == ordinary ]]; then args+=(work/z/libz.a); fi
        "$CLI/rilica" compile --executable --address-model "$model" -o "work/$name-$model.dll" \
            "$S/lib/crt1.o" "work/$name.bc" "${args[@]}" "$S/lib/libc.a"
    done
    timeout 10 dotnet work/threads-"$model".dll >work/stock-"$model".log 2>&1 || test "$?" = 6
    cat work/stock-"$model".log
done
