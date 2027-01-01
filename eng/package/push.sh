#!/bin/sh
# Publishes the packages in artifacts/packages to nuget.org, which .github/workflows/publish.yml does for a tag. What is
# published can be hidden there, and neither deleted nor replaced.
#
#   eng/package/push.sh TAG        v0.1.0-preview.1
#
# TAG is the tag that the packages were made for (pack.sh --tag). Packages of another version are not published, nor those of
# a commit that the tag does not name any more at the origin of this repository, or that is not in main there.
# NUGET_API_KEY is the key. NUGET_SOURCE names another feed than nuget.org, to try this script.
#
# The libraries and the packages of the systems go first, and Rilica, which names the latter, once they can be downloaded:
# nuget.org examines a package for some minutes before that, and until then Rilica could not be installed. Run again
# after a failure, the script leaves out what is there already, and fails if that was made of another commit: a version has
# the packages of one commit.
set -eu

root="$(cd "$(dirname "$0")/../.." && pwd)"
packages="$root/artifacts/packages"
source="${NUGET_SOURCE:-https://api.nuget.org/v3/index.json}"
tag="${1:?the tag of the version is needed}"
: "${NUGET_API_KEY:?is needed}"

fail() {
    echo "eng/package/push.sh: $*" >&2
    exit 1
}

lower() {
    echo "$1" | tr '[:upper:]' '[:lower:]'
}

# The commit in a package's manifest, which is on the standard input
commit_of() {
    sed -n 's/.*<repository [^>]*commit="\([0-9a-f]*\)".*/\1/p'
}

# Rilica's own is the one whose name goes on with the version
tool="$(ls "$packages"/Rilica.[0-9]*.nupkg)"
[ -f "$tool" ] || fail "one package Rilica is expected in $packages, and there is: $tool"
version="$(basename "$tool" .nupkg)"
version="${version#Rilica.}"
[ "$tag" = "v$version" ] || fail "the packages are of the version $version, and the tag is $tag"
commit="$(unzip -p "$tool" Rilica.nuspec | commit_of)"
[ -n "$commit" ] || fail "$tool does not say which commit it was made of"

# A tag can be moved while a run waits for an approval, or for the packages. (Of one with a message the last line has the
# commit)
check_tag() {
    tagged="$(git -C "$root" ls-remote origin "refs/tags/$tag" "refs/tags/$tag^{}" | tail -1 | cut -f1)"
    [ "$tagged" = "$commit" ] || fail "the packages are of the commit $commit, and the tag $tag names ${tagged:-(none)}"
}
check_tag
git -C "$root" fetch --quiet origin refs/heads/main
git -C "$root" merge-base --is-ancestor "$commit" FETCH_HEAD || fail "the commit $commit is not in main"

# Those of the systems are the ones that it names
systems="$(unzip -p "$tool" '*/DotnetToolSettings.xml' | sed -n 's/.*<RuntimeIdentifierPackage [^>]*Id="\([^"]*\)".*/\1/p')"
[ -n "$systems" ] || fail "$tool names no package of a system"
parts="Rilica.Runtime Rilica.LinuxSyscalls $systems"
for name in $parts; do
    package="$packages/$name.$version.nupkg"
    [ -f "$package" ] || fail "there is no $package"
    [ "$(unzip -p "$package" "$name.nuspec" | commit_of)" = "$commit" ] || fail "$package is not of the commit $commit, as $tool is"
done

content="$(curl --fail --silent --show-error --retry 3 --max-time 60 "$source" |
    jq -r '[.resources[] | select(."@type" == "PackageBaseAddress/3.0.0")."@id"][0] // empty')"
[ -n "$content" ] || fail "$source does not say where its packages are"

push() {
    dotnet nuget push "$packages/$1.$version.nupkg" --source "$source" --api-key "$NUGET_API_KEY" --skip-duplicate
}

# Whether a package can be downloaded. Fails if it is not of the commit of the packages here: is_there ID
is_there() {
    id="$(lower "$1")"
    number="$(lower "$version")"
    directory="${content%/}/$id/$number"
    curl --fail --silent --retry 3 --max-time 60 --head --output /dev/null "$directory/$id.$number.nupkg" || return 1
    manifest="$(curl --fail --silent --retry 3 --max-time 60 "$directory/$id.nuspec")" || return 1
    published="$(echo "$manifest" | commit_of)"
    [ "$published" = "$commit" ] ||
        fail "$1 $version is published already, made of the commit ${published:-(none)}, and the one here is of $commit: publish another version"
}

# Waits until packages can be downloaded, 45 minutes for all of them: the key is valid for an hour
wait_for() {
    attempts=0
    for name in "$@"; do
        until is_there "$name"; do
            attempts=$((attempts + 1))
            [ "$attempts" -lt 90 ] || fail "$name $version was pushed, and cannot be downloaded after 45 minutes: run this again later"
            sleep "${PUSH_INTERVAL:-30}"
        done
        echo "$name $version can be downloaded"
    done
}

# (before anything is published)
for name in $parts Rilica; do
    if is_there "$name"; then echo "$name $version is published already"; fi
done

for name in $parts; do
    push "$name"
done
wait_for $parts
check_tag
push Rilica
wait_for Rilica
