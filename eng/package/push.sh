#!/bin/sh
# Publishes the packages in artifacts/packages to nuget.org, which .github/workflows/publish.yml does for a tag. What is
# published can be hidden there, and neither deleted nor replaced.
#
#   eng/package/push.sh
#
# NUGET_API_KEY is the key. NUGET_SOURCE names another feed than nuget.org, to try this script.
#
# The packages of the systems go first, and Rilica, which names them, once they can be downloaded: nuget.org examines a
# package for some minutes before that, and until then Rilica could not be installed. Run again after a failure, the script
# leaves out what is there already.
set -eu

root="$(cd "$(dirname "$0")/../.." && pwd)"
packages="$root/artifacts/packages"
source="${NUGET_SOURCE:-https://api.nuget.org/v3/index.json}"
: "${NUGET_API_KEY:?is needed}"

fail() {
    echo "eng/package/push.sh: $*" >&2
    exit 1
}

# Rilica's own is the one whose name goes on with the version
tool="$(ls "$packages"/Rilica.[0-9]*.nupkg)"
[ -f "$tool" ] || fail "one package Rilica is expected in $packages, and there is: $tool"
version="$(basename "$tool" .nupkg)"
version="${version#Rilica.}"

content="$(curl --fail --silent --show-error --retry 3 "$source" | jq -r '[.resources[] | select(."@type" == "PackageBaseAddress/3.0.0")."@id"][0]')"
[ "$content" != null ] || fail "$source does not say where its packages are"

push() {
    dotnet nuget push "$1" --source "$source" --api-key "$NUGET_API_KEY" --skip-duplicate
}

# Waits until a package can be downloaded: wait_for ID
wait_for() {
    id="$(echo "$1" | tr '[:upper:]' '[:lower:]')"
    number="$(echo "$version" | tr '[:upper:]' '[:lower:]')"
    url="${content%/}/$id/$number/$id.$number.nupkg"
    attempts=0
    until curl --fail --silent --head --output /dev/null "$url"; do
        attempts=$((attempts + 1))
        [ "$attempts" -lt 90 ] || fail "$1 $version was pushed, and is not at $url after 45 minutes: run this again later"
        sleep "${PUSH_INTERVAL:-30}"
    done
    echo "$1 $version can be downloaded"
}

parts=
for package in "$packages"/Rilica.*.nupkg; do
    [ "$package" != "$tool" ] || continue
    name="$(basename "$package" ".$version.nupkg")"
    [ -f "$packages/$name.$version.nupkg" ] || fail "$package is not of the version $version"
    parts="$parts $name"
done
[ -n "$parts" ] || fail "there is no package of a system in $packages"

for name in $parts; do
    push "$packages/$name.$version.nupkg"
done
for name in $parts; do
    wait_for "$name"
done
push "$tool"
wait_for Rilica
