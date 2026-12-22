#!/usr/bin/env bash
# Fills in the winget manifests for one release. The files in this folder are templates: the hash
# exists only once the zip does.
#
#   packaging/winget/render.sh VERSION PATH_TO_cinder-windows-x64.zip OUTPUT_DIR
set -euo pipefail

version="$1"
sha="$(sha256sum "$2" | cut -d' ' -f1)"
out="${3:?}"
mkdir -p "$out"
for template in "$(dirname "${BASH_SOURCE[0]}")"/*.yaml; do
    sed -e "s/@VERSION@/$version/g" -e "s/@ZIP_SHA256@/${sha^^}/g" -e "s/@RELEASE_DATE@/$(date -u +%F)/g" \
        "$template" > "$out/$(basename "$template")"
done
if grep -l '@[A-Z_0-9]*@' "$out"/*.yaml; then
    echo "A placeholder was not filled in." >&2
    exit 1
fi
