#!/usr/bin/env bash
# Checks the packaging scripts without building anything.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.." || exit 2
python="$(command -v python3 || command -v python)"
failed=0

expect() { # expect DESCRIPTION pass|fail COMMAND...
    local description="$1" wanted="$2" got=pass
    shift 2
    "$@" >/dev/null 2>&1 || got=fail
    if [[ "$got" == "$wanted" ]]; then echo "ok    $description"; else echo "WRONG $description (wanted $wanted, got $got)"; failed=1; fi
}
# shellcheck disable=SC2329 # called through expect
release() { # release REF EVENT INPUT
    env GITHUB_REF="$1" GITHUB_EVENT_NAME="$2" INPUT_VERSION="$3" packaging/version.sh for-release
}

version="$(packaging/version.sh)"
expect "a tag equal to the version is accepted" pass release "refs/tags/v$version" push ""
expect "any other tag is refused" fail release "refs/tags/v99.0.0" push ""
expect "a run by hand on a tag must name that version" fail release "refs/tags/v$version" workflow_dispatch 99.0.0
expect "a run by hand on a branch may name any version" pass release refs/heads/main workflow_dispatch 9.9.9-rc1
expect "shell syntax in the version is refused" fail release refs/heads/main workflow_dispatch '1.0.0"; echo owned; "'

expect "the version is written nowhere else in packaging" fail grep -rnE '[0-9]+\.[0-9]+\.[0-9]+' \
    packaging/linux/debian/control packaging/linux/rpm/cinder.spec packaging/linux/appimage/build.sh
expect "no package gives the program raw-disk capabilities" fail \
    grep -rnE 'setcap +cap_|cap_sys_' \
    packaging/linux/debian packaging/linux/rpm packaging/linux/appimage packaging/linux/install-tree.sh .github/workflows
expect "SkiaSharp and its Linux library have the same version" pass "$python" -c '
import re
found = dict(re.findall(r"Include=\"(SkiaSharp[^\"]*)\" Version=\"([^\"]+)\"", open("Directory.Packages.props", encoding="utf-8").read()))
assert found["SkiaSharp"] == found["SkiaSharp.NativeAssets.Linux"], found'

work="$(mktemp -d)"
trap 'rm -rf "${work:?}"' EXIT
echo zip > "$work/cinder-windows-x64.zip"
expect "the winget manifests can be filled in" pass packaging/winget/render.sh "$version" "$work/cinder-windows-x64.zip" "$work/winget"
expect "and carry the hash" pass grep -q "$(sha256sum "$work/cinder-windows-x64.zip" | cut -c1-64 | tr a-f A-F)" "$work/winget/AffluentLabs.Cinder.installer.yaml"
exit "$failed"
