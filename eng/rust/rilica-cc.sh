#!/bin/sh
# A linker for rustc (-Clinker=) that compiles what rustc links to a .NET assembly, by `rilica compile`. docs/usage.md
# lists the other options that rustc needs.
#
# The assembly is written beside the file that rustc asks for, with .dll appended to its name. That file becomes a
# script that starts the assembly, so that `cargo run` and `cargo test` work.
#
# RILICA names the command to use (default: rilica), and RILICA_MUSL_SYSROOT the sysroot (default: the one that
# eng/musl/build.sh builds). Options with two dashes are passed on to rilica: -Clink-arg=--debug=embedded.
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
sysroot="${RILICA_MUSL_SYSROOT:-$here/../../artifacts/musl-sysroot/aarch64}"
if [ ! -f "$sysroot/lib/libc.a" ]; then
    echo "There is no C library in $sysroot: eng/musl/build.sh builds it" >&2
    exit 1
fi

# rustc puts a command line that is too long for the system into a file: one argument per line, with special characters
# escaped by a backslash
case "${1:-}" in
    @*)
        list="${1#@}"
        shift
        # shellcheck disable=SC2162
        while IFS= read line || [ -n "$line" ]; do
            set -- "$@" "$line"
        done < "$list"
        ;;
esac

# The directories to search for libraries, one per line
directories="$(
    while [ $# -gt 0 ]; do
        case "$1" in
            -L)
                shift
                echo "$1"
                ;;
            -L*) echo "${1#-L}" ;;
        esac
        shift
    done
    echo "$sysroot/lib"
)"

# library_of NAME: the archive that -lNAME refers to
library_of()
{
    echo "$directories" | while IFS= read -r directory; do
        if [ -f "$directory/lib$1.a" ]; then
            echo "$directory/lib$1.a"
            break
        fi
    done
}

# Takes each argument from the front, and appends those that are for rilica
output=
left=$#
while [ "$left" -gt 0 ]; do
    argument="$1"
    shift
    left=$((left - 1))
    case "$argument" in
        -o)
            output="$1"
            shift
            left=$((left - 1))
            ;;
        -L | -m | -z)
            shift
            left=$((left - 1))
            ;;
        # (musl is linked below, and rilica provides the unwinder's functions. rustc has both only as machine code)
        -lc | -lm | -lpthread | -ldl | -lrt | -lutil | -lunwind | -lgcc | -lgcc_eh | -lgcc_s) ;;
        # (crates ask for gcc's C++ library by default, which LLVM's replaces here)
        -lstdc++ | -lc++)
            if [ ! -f "$sysroot/lib/libc++.a" ]; then
                echo "There is no library of C++ in $sysroot: eng/libcxx/build.sh adds it" >&2
                exit 1
            fi

            set -- "$@" "$sysroot/lib/libc++.a" "$sysroot/lib/libc++abi.a"
            ;;
        -l*)
            library="$(library_of "${argument#-l}")"
            if [ -z "$library" ]; then
                echo "There is no lib${argument#-l}.a" >&2
                exit 1
            fi

            set -- "$@" "$library"
            ;;
        # (startup files for machine code)
        crt*.o | rcrt1.o | Scrt1.o | */self-contained/*.o) ;;
        --*) set -- "$@" "$argument" ;;
        # (options for native linkers)
        -*) ;;
        *) set -- "$@" "$argument" ;;
    esac
done

# shellcheck disable=SC2086
${RILICA:-rilica} compile "$@" "$sysroot/lib/crt1.o" "$sysroot/lib/libc.a" --executable -o "$output.dll"

directory="$(cd "$(dirname "$output")" && pwd)"
cat > "$output" << END
#!/bin/sh
exec dotnet '$(echo "$directory/$(basename "$output").dll" | sed "s/'/'\\\\''/g")' "\$@"
END
chmod +x "$output"
