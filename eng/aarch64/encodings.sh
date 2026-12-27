#!/bin/sh
# Writes src/Rilica.AArch64/A64Encodings.g.cs, the table that the decoder of A64 instructions works with, from Arm's
# machine readable description of the instruction set (AARCHMRS, its BSD-licensed edition) and from encodings/omitted.txt.
# The description is 118 MB and no part of the repository: this fetches the commit named below to artifacts/aarchmrs, or
# takes the Instructions.json that RILICA_AARCHMRS names. What it writes depends on nothing else, so running it again
# changes nothing.
set -eu

commit=44c80854e2b9dbe83e2300b041efda2ca2355ce5
sha256=ff4fc8bb82e15ffa1831bfb234b20b445643ccd2c4656eabdd42e72bbef2fcd4
archive="https://kernel.googlesource.com/pub/scm/linux/kernel/git/maz/AARCHMRS/+archive/$commit.tar.gz"

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
description="${RILICA_AARCHMRS:-$root/artifacts/aarchmrs/Instructions.json}"

if [ ! -f "$description" ]; then
    target="$(dirname "$description")"
    mkdir -p "$target"
    echo "Fetching $archive"
    curl --fail --location --retry 3 --output "$target/aarchmrs.tar.gz" "$archive"
    tar -xzf "$target/aarchmrs.tar.gz" -C "$target" Instructions.json
    rm "$target/aarchmrs.tar.gz"
fi

# (macOS has shasum, Linux and Git Bash have sha256sum)
if command -v sha256sum > /dev/null; then
    actual="$(sha256sum < "$description")"
else
    actual="$(shasum -a 256 < "$description")"
fi

if [ "${actual%% *}" != "$sha256" ]; then
    echo "$description is not the description that the table is made from (SHA-256 ${actual%% *}, not $sha256)" >&2
    exit 1
fi

dotnet run --project "$here/encodings" -c Release -- \
    "$description" "$here/encodings/omitted.txt" "$root/THIRD-PARTY-NOTICES.md" "$root/src/Rilica.AArch64/A64Encodings.g.cs"
