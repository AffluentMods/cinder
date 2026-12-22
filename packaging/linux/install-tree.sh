#!/usr/bin/env bash
# Lays out an installed Cinder below a folder. The Debian and RPM packages both use it, so they
# cannot differ in what they contain.
#
#   packaging/linux/install-tree.sh PUBLISH_DIR DESTINATION
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
publish="${1:?}"
dest="${2:?}"

for program in Cinder cinder-cli CinderReader; do
    [[ -x "$publish/$program" ]] || { echo "$publish/$program is missing; run packaging/publish.sh linux-x64 first." >&2; exit 2; }
done

install -d "$dest/opt/cinder" "$dest/usr/bin"
cp -R "$publish"/. "$dest/opt/cinder/"
ln -s /opt/cinder/Cinder "$dest/usr/bin/cinder"
ln -s /opt/cinder/cinder-cli "$dest/usr/bin/cinder-cli"
ln -s /opt/cinder/CinderReader "$dest/usr/bin/cinder-reader"

install -Dm644 "$root/packaging/linux/cinder.desktop" "$dest/usr/share/applications/cinder.desktop"
for size in 16 32 48 64 128 256 512; do
    install -Dm644 "$root/assets/branding/png/cinder-$size.png" "$dest/usr/share/icons/hicolor/${size}x${size}/apps/cinder.png"
done
install -Dm644 "$root/assets/branding/cinder-logo.svg" "$dest/usr/share/icons/hicolor/scalable/apps/cinder.svg"
