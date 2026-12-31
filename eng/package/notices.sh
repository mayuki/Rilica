#!/bin/sh
# Prints the comments of C sources that have a notice of copyright in them, each once, with the name of the first file that it
# is in. Those of musl's files are not in its COPYRIGHT, which names them and leaves the texts to the files.
#
#   eng/package/notices.sh FILE...
set -eu

LC_ALL=C awk '
    function finish() {
        if (text ~ /[Cc]opyright|[Pp]ublic domain/ && !(text in printed)) {
            printed[text] = 1
            print FILENAME ":\n\n" text
        }
        text = ""
        inside = 0
    }
    FNR == 1 { text = ""; inside = 0 }
    !inside {
        start = index($0, "/*")
        if (!start) next
        inside = 1
        $0 = substr($0, start + 2)
    }
    {
        end = index($0, "*/")
        line = end ? substr($0, 1, end - 1) : $0
        sub(/^[ \t]*\*?/, "", line)
        sub(/[ \t]+$/, "", line)
        text = text line "\n"
        if (end) finish()
    }' "$@"
