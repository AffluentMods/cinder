#!/usr/bin/env bash
# Checks the built .deb and .rpm: all three programs inside and on the PATH, no install script that
# grants raw-disk access, and no debug files.
#
#   packaging/linux/check-packages.sh DIR
set -euo pipefail

cd "${1:?}"
deb="$(ls cinder_*_amd64.deb)"
rpm="$(ls cinder-*.x86_64.rpm)"

check() { # check NAME LISTING SCRIPTS
    for path in /opt/cinder/Cinder /opt/cinder/cinder-cli /opt/cinder/CinderReader /opt/cinder/LICENSE /opt/cinder/THIRD-PARTY-NOTICES.md \
        /usr/bin/cinder /usr/bin/cinder-cli /usr/bin/cinder-reader /usr/share/applications/cinder.desktop; do
        grep -qxF "$path" <<< "$2" || { echo "$1: $path is missing" >&2; exit 1; }
    done
    if grep -E '\.pdb$' <<< "$2"; then echo "$1: contains debug files" >&2; exit 1; fi
    if grep -E 'setcap +cap_|cap_sys_' <<< "$3"; then echo "$1: grants capabilities" >&2; exit 1; fi
    echo "$1: ok"
}

control="$(mktemp -d)"
trap 'rm -rf "${control:?}"' EXIT
dpkg-deb --control "$deb" "$control/deb"
check "$deb" "$(dpkg-deb --fsys-tarfile "$deb" | tar t | sed 's:^\.::')" "$(cat "$control"/deb/postinst)"
check "$rpm" "$(rpm -qpl "$rpm")" "$(rpm -qp --scripts "$rpm")"
