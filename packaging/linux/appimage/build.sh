#!/usr/bin/env bash
# Build a Cinder AppImage from the output of packaging/publish.sh linux-x64.
# Run from the repo root. Requires appimagetool on PATH (https://github.com/AppImage/appimagetool).
#
#   packaging/linux/appimage/build.sh [VERSION] [PUBLISH_DIR]
#
# The command line tool and Cinder Reader are inside as well: name a link to the AppImage
# "cinder-cli" or "cinder-reader" and run that, or give that name as the first argument.

set -euo pipefail

VERSION="${1:-$(packaging/version.sh)}"
PUBLISH_DIR="${2:-publish/linux-x64}"

for program in Cinder cinder-cli CinderReader; do
    if [[ ! -x "$PUBLISH_DIR/$program" ]]; then
        echo "Expected $PUBLISH_DIR/$program; run packaging/publish.sh linux-x64 $PUBLISH_DIR first." >&2
        exit 2
    fi
done

WORK=$(mktemp -d)
trap 'rm -rf "${WORK:?}"' EXIT
APPDIR="$WORK/Cinder.AppDir"
mkdir -p "$APPDIR/usr/bin" \
         "$APPDIR/usr/share/applications" \
         "$APPDIR/usr/share/icons/hicolor/512x512/apps" \
         "$APPDIR/usr/share/icons/hicolor/scalable/apps"

# The entire self-contained Linux publish output.
cp -R "$PUBLISH_DIR"/* "$APPDIR/usr/bin/"

# Icons and .desktop: copies, not symlinks, so the AppImage is self-contained.
cp packaging/linux/cinder.desktop                    "$APPDIR/cinder.desktop"
cp packaging/linux/cinder.desktop                    "$APPDIR/usr/share/applications/cinder.desktop"
cp assets/branding/png/cinder-512.png                "$APPDIR/cinder.png"
cp assets/branding/png/cinder-512.png                "$APPDIR/usr/share/icons/hicolor/512x512/apps/cinder.png"
cp assets/branding/cinder-logo.svg                   "$APPDIR/usr/share/icons/hicolor/scalable/apps/cinder.svg"

# AppRun: the launcher AppImage looks for at the root of the AppDir.
cat > "$APPDIR/AppRun" <<'EOF'
#!/usr/bin/env bash
HERE="$(dirname "$(readlink -f "${0}")")"
export PATH="${HERE}/usr/bin:${PATH}"
name="$(basename "${ARGV0:-}")"
case "${1:-}" in cinder-cli | cinder-reader) name="$1"; shift ;; esac
case "$name" in
    cinder-cli) exec "${HERE}/usr/bin/cinder-cli" "$@" ;;
    cinder-reader) exec "${HERE}/usr/bin/CinderReader" "$@" ;;
    *) exec "${HERE}/usr/bin/Cinder" "$@" ;;
esac
EOF
chmod +x "$APPDIR/AppRun"

OUTPUT="Cinder-${VERSION}-x86_64.AppImage"
appimagetool "$APPDIR" "$OUTPUT"
echo "Built $OUTPUT"
