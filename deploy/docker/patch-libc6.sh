#!/bin/sh
# Lays Ubuntu's current libc6 over a chiseled .NET base image, at build time.
#
#   patch-libc6.sh <base-root> <overlay-root>
#
# <base-root> holds two things copied out of the base image: usr/lib and var/lib/dpkg/status.
# <overlay-root> is written here and copied over "/" of the final image by Dockerfile.api.
#
# Why: Microsoft rebuilds the chiseled images when .NET ships, not when Ubuntu patches a package, so the C library in
# them can be weeks behind a security fix that Ubuntu has already published (CVE-2026-136270 in December 2026).
#
# What it does: downloads the libc6 package of the same Ubuntu release from Ubuntu's own archive (apt checks its
# signature), and, only when that one is newer than the base's, copies out the files the base already has (nothing
# new is added to the image) and writes the new version into the package list, which is what scanners read.
# When the base is already current the overlay is empty and the image is the base, untouched.
#
# It stops the build, loudly, if the base lists no libc6, if Ubuntu's package is a different upstream version (this
# only ever applies a patch release), or if a program run with the patched loader does not load the patched library.
set -eu

base=$1
out=$2
status="$base/var/lib/dpkg/status"
say() { echo "patch-libc6: $*"; }
die() { echo "patch-libc6: $*" >&2; exit 1; }

mkdir -p "$out"
[ -f "$status" ] || die "no package list at $status"
have=$(awk '/^Package: /{p=$2} p=="libc6" && /^Version: /{print $2; exit}' "$status")
[ -n "$have" ] || die "the base image lists no libc6"

work=$(mktemp -d)
cd "$work"
apt-get update -qq
apt-get download -qq libc6
deb=$(ls libc6_*.deb)
new=$(dpkg-deb -f "$deb" Version)
[ -n "$new" ] || die "could not read the version of $deb"

if dpkg --compare-versions "$new" le "$have"; then
    say "the base has libc6 $have and Ubuntu has $new: nothing to do"
    exit 0
fi
[ "${new%%-*}" = "${have%%-*}" ] || die "the base has libc6 $have but Ubuntu has $new: a different upstream version, not a patch"

dpkg-deb -x "$deb" deb
( cd deb && find . \( -type f -o -type l \) ) > files
copied=0
while IFS= read -r f; do
    rel=${f#./}
    case "$rel" in lib/*) rel="usr/$rel" ;; esac
    if [ -e "$base/$rel" ] || [ -L "$base/$rel" ]; then
        mkdir -p "$out/$(dirname "$rel")"
        cp -a "deb/${f#./}" "$out/$rel"
        copied=$((copied + 1))
    fi
done < files

libc=$(ls "$out"/usr/lib/*/libc.so.6 2>/dev/null | head -n 1)
loader=$(ls "$out"/usr/lib/*/ld-linux-*.so.* 2>/dev/null | head -n 1)
[ -n "$libc" ] && [ -n "$loader" ] || die "the overlay has no libc.so.6 or no loader ($copied files copied)"
# Run a program with the patched loader and library, and check that the patched libc.so.6 is the one that loads
# (the loader would otherwise fall back, silently, to this build container's own).
"$loader" --library-path "$(dirname "$libc")" /bin/true || die "the patched library cannot run a program"
"$loader" --library-path "$(dirname "$libc")" --list /bin/true | grep -qF "libc.so.6 => $libc " \
    || die "the patched loader did not load the patched libc.so.6"

mkdir -p "$out/var/lib/dpkg"
awk -v v="$new" '/^Package: /{p=$2} p=="libc6" && /^Version: /{print "Version: " v; next} {print}' "$status" > "$out/var/lib/dpkg/status"
grep -qxF "Version: $new" "$out/var/lib/dpkg/status" || die "the package list was not updated"
chmod 0644 "$out/var/lib/dpkg/status"

say "libc6 $have -> $new ($copied files replaced)"
