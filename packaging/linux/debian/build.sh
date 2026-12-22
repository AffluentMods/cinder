#!/usr/bin/env bash
# Builds cinder_VERSION_amd64.deb from the output of packaging/publish.sh linux-x64.
#
#   packaging/linux/debian/build.sh [PUBLISH_DIR] [OUTPUT_DIR]
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
publish="${1:-$root/publish/linux-x64}"
output="${2:-$root/publish}"
version="$("$root/packaging/version.sh")"

work="$(mktemp -d)"
trap 'rm -rf "${work:?}"' EXIT
chmod 755 "$work"

"$root/packaging/linux/install-tree.sh" "$publish" "$work"
install -Dm644 "$root/LICENSE" "$work/usr/share/doc/cinder/copyright"
install -d "$work/DEBIAN"
# A tilde sorts before the release: 1.0.0~rc1 is older than 1.0.0.
sed "s/@VERSION@/${version/-/\~}/" "$root/packaging/linux/debian/control" > "$work/DEBIAN/control"
install -m755 "$root/packaging/linux/debian/postinst" "$work/DEBIAN/postinst"

mkdir -p "$output"
dpkg-deb --root-owner-group --build "$work" "$output/cinder_${version}_amd64.deb"
