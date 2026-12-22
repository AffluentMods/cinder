#!/usr/bin/env bash
# Writes cinder-sbom.cdx.json (CycloneDX) for the app to OUTPUT_DIR.
#
#   packaging/sbom.sh OUTPUT_DIR [VERSION]
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="${1:?}"
version="${2:-$("$root/packaging/version.sh")}"

tools="$(mktemp -d)"
trap 'rm -rf "${tools:?}"' EXIT
dotnet tool install CycloneDX --version 6.3.2 --tool-path "$tools"
"$tools/dotnet-CycloneDX" "$root/src/Cinder.App/Cinder.App.csproj" \
    --output "$out" --output-format Json --filename cinder-sbom.cdx.json \
    --exclude-dev --set-name Cinder --set-version "$version"

# The tool reports success for an empty list too.
python="$(command -v python3 || command -v python)"
"$python" - "$out/cinder-sbom.cdx.json" <<'PY'
import json, sys
bom = json.load(open(sys.argv[1], encoding="utf-8"))
names = {c["name"] for c in bom.get("components", [])}
missing = {"Avalonia", "evtx", "QuestPDF", "SQLitePCLRaw.lib.e_sqlite3"} - names
if bom.get("bomFormat") != "CycloneDX" or missing:
    sys.exit(f"The SBOM is not usable; missing: {sorted(missing)}")
print(f"{len(names)} packages in the SBOM")
PY
