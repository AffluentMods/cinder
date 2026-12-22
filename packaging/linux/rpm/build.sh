#!/usr/bin/env bash
# Builds the RPM from the output of packaging/publish.sh linux-x64.
#
#   packaging/linux/rpm/build.sh [PUBLISH_DIR] [OUTPUT_DIR]
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
publish="$(cd "${1:-$root/publish/linux-x64}" && pwd)"
output="${2:-$root/publish}"
version="$("$root/packaging/version.sh")"

work="$(mktemp -d)"
trap 'rm -rf "${work:?}"' EXIT
rpmbuild -bb "$root/packaging/linux/rpm/cinder.spec" \
    --target x86_64 \
    --define "_topdir $work" \
    --define "cinder_version ${version/-/\~}" \
    --define "cinder_root $root" \
    --define "cinder_publish $publish"
mkdir -p "$output"
cp "$work"/RPMS/x86_64/*.rpm "$output/"
