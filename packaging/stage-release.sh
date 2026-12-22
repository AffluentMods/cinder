#!/usr/bin/env bash
# Collects the files of a release from the build artifacts, by name: whatever else a build put in
# its output is not published. Also writes SHA256SUMS.txt and RELEASE_NOTES.md.
#
#   packaging/stage-release.sh ARTIFACTS_DIR OUTPUT_DIR VERSION SIGNED(true|false)
set -euo pipefail

artifacts="${1:?}"
out="${2:?}"
version="${3:?}"
signed="${4:?}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if [[ "$signed" == "true" ]]; then
    # Signing was asked for: the unsigned build is not a substitute.
    windows="$artifacts/cinder-windows-signed"
    signature="Signed through the [SignPath Foundation](https://signpath.org)."
else
    windows="$artifacts/cinder-windows-unsigned"
    signature="**Not signed yet:** Windows shows a SmartScreen prompt at the first start (*More info*, then *Run anyway*). Check the download against \`SHA256SUMS.txt\` first."
fi

mkdir -p "$out"
for file in Cinder.exe cinder-cli.exe CinderReader.exe LICENSE THIRD-PARTY-NOTICES.md licenses; do
    [[ -e "$windows/$file" ]] || { echo "::error::$windows/$file is missing"; exit 1; }
done
cp "$windows/Cinder.exe" "$windows/cinder-cli.exe" "$windows/CinderReader.exe" "$out/"
"$(command -v python3 || command -v python)" - "$windows" "$out/cinder-windows-x64.zip" <<'PY'
import sys, zipfile
from pathlib import Path
source = Path(sys.argv[1])
names = ["Cinder.exe", "cinder-cli.exe", "CinderReader.exe", "LICENSE", "THIRD-PARTY-NOTICES.md"]
names += sorted(p.relative_to(source).as_posix() for p in (source / "licenses").rglob("*") if p.is_file())
with zipfile.ZipFile(sys.argv[2], "w", zipfile.ZIP_DEFLATED) as archive:
    for name in names:
        archive.write(source / name, name)
PY

linux="$artifacts/cinder-linux/cinder-linux-x64.tar.gz"
listing="$(tar tzf "$linux")"
for program in ./Cinder ./cinder-cli ./CinderReader; do
    grep -qx "$program" <<< "$listing" || { echo "::error::$program is not in $linux"; exit 1; }
done
cp "$linux" "$out/"
cp "$artifacts/cinder-sbom/cinder-sbom.cdx.json" "$out/"
cp "$root/THIRD-PARTY-NOTICES.md" "$out/"

(cd "$out" && sha256sum -- * > ../SHA256SUMS.txt && mv ../SHA256SUMS.txt .)

cat > "$out/RELEASE_NOTES.md" <<NOTES
## Cinder $version

Open-source forensics toolkit by Affluent Labs.

### Downloads

- **Windows**: \`cinder-windows-x64.zip\`, the app, the \`cinder-cli\` command line tool and Cinder
  Reader. Keep the first two together: the app hands \`cinder-cli\` to AI clients that connect to it.
  Each program is also here on its own. $signature
- **Linux**: \`cinder-linux-x64.tar.gz\`, the same three programs and their libraries. Unpack it into
  a folder of its own and run \`./Cinder\`.
- **Cinder Reader** (\`CinderReader\`) only looks: give it to someone who has to read a case, or an
  encrypted copy of one, and check its custody log.

No .NET installation is needed.

### Verification

\`\`\`
sha256sum --ignore-missing -c SHA256SUMS.txt
gh attestation verify cinder-windows-x64.zip --repo AffluentMods/cinder
\`\`\`

The second command checks that the file was built by this repository's release workflow.
\`cinder-sbom.cdx.json\` lists every library in the app (CycloneDX), and
\`THIRD-PARTY-NOTICES.md\` their licences.

### Permissions

Only reading a physical disk needs more than a normal account. For that, start Cinder as
administrator (Windows) or with \`sudo\` (Linux). Do not give the program file capabilities with
\`setcap\`: every user of the computer could then read and write its disks through it.

### Status

See [ROADMAP.md](https://github.com/AffluentMods/cinder/blob/main/ROADMAP.md) for what is shipping when.
NOTES

ls -la "$out"
cat "$out/SHA256SUMS.txt"
