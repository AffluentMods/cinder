#!/usr/bin/env bash
# Builds everything a release contains for one platform: the app, the command line tool and
# Cinder Reader, side by side (the app looks for cinder-cli next to itself), with the licences.
#
#   packaging/publish.sh win-x64|linux-x64 OUTPUT_DIR [VERSION]
#
# OUTPUT_DIR must be new or empty. Run it on the platform it builds for: the app references
# platform projects by build machine.
set -euo pipefail

rid="$1"
out="${2:?an output folder is needed}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version="${3:-$("$root/packaging/version.sh")}"
python="$(command -v python3 || command -v python)"

case "$rid" in
    # One file per program on Windows, where Cinder.exe is also offered on its own. The native
    # libraries inside are unpacked to the user's temp folder at the first start (SECURITY.md).
    win-x64) extract=true; suffix=.exe ;;
    # On Linux they stay beside the program: everything there comes in an archive or a package,
    # and an installed copy then loads nothing from a folder a user can write to.
    linux-x64) extract=false; suffix= ;;
    *) echo "Unknown platform: $rid" >&2; exit 2 ;;
esac
if [[ -d "$out" && -n "$(ls -A "$out")" ]]; then
    echo "$out is not empty; what is in it would end up in the release." >&2
    exit 2
fi

for project in Cinder.App Cinder.Cli Cinder.Reader; do
    # No debug symbols and no documentation XML: they are not part of a release.
    dotnet publish "$root/src/$project" \
        --configuration Release \
        --runtime "$rid" \
        --self-contained \
        -p:PublishSingleFile=true \
        -p:IncludeNativeLibrariesForSelfExtract="$extract" \
        -p:CopyOutputSymbolsToPublishDirectory=false \
        -p:AllowedReferenceRelatedFileExtensions=.none \
        -p:PublishDocumentationFiles=false \
        -p:Version="$version" \
        -o "$out"
done

# Some native packages bring their own symbols along.
rm -f "$out"/*.pdb

cp "$root/LICENSE" "$root/THIRD-PARTY-NOTICES.md" "$out/"
"$python" "$root/packaging/third_party.py" collect "$out/licenses"

for program in Cinder cinder-cli CinderReader; do
    [[ -f "$out/$program$suffix" ]] || { echo "$program was not built" >&2; exit 1; }
done
if [[ "$rid" == linux-* ]]; then
    chmod -R u=rwX,go=rX "$out"
fi
