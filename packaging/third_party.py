"""Licences of the libraries that are part of a Cinder release.

Reads what NuGet restored for the app (run `dotnet restore src/Cinder.App` first), so nothing has
to be listed by hand except the packages that do not state a licence NuGet understands.

    python packaging/third_party.py write           rewrite THIRD-PARTY-NOTICES.md
    python packaging/third_party.py check           fail when a package or licence is not in it
    python packaging/third_party.py collect DIR     copy the packages' own licence files to DIR
"""

from __future__ import annotations

import json
import re
import shutil
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "src/Cinder.App/obj/project.assets.json"
NOTICES = ROOT / "THIRD-PARTY-NOTICES.md"
TEXTS = Path(__file__).resolve().parent / "licenses"

# Used while building, or for platforms Cinder is not released for: not in what is shipped.
NOT_SHIPPED = re.compile(
    r"^(Avalonia\.BuildServices|Avalonia\.Diagnostics|Microsoft\.Build\.Tasks\.Git|Microsoft\.SourceLink\..*"
    r"|Microsoft\.NETCore\.Platforms|NETStandard\.Library|.*\.NativeAssets\.(WebAssembly|macOS))$",
    re.IGNORECASE,
)

# Packages whose metadata holds only a link or a file. Each was read at the project's own source.
STATED_ELSEWHERE = {
    "AhoCorasick": "MIT",
    "Avalonia.Angle.Windows.Natives": "BSD-3-Clause",
    "Crc32.NET": "MIT",
    "HarfBuzzSharp": "MIT",
    "HarfBuzzSharp.NativeAssets.Linux": "MIT",
    "HarfBuzzSharp.NativeAssets.Win32": "MIT",
    "J2N": "Apache-2.0",
    "Lucene.Net": "Apache-2.0",
    "Lucene.Net.Analysis.Common": "Apache-2.0",
    "Lucene.Net.Queries": "Apache-2.0",
    "Lucene.Net.QueryParser": "Apache-2.0",
    "Lucene.Net.Sandbox": "Apache-2.0",
    "QuestPDF": "QuestPDF Community (MIT terms)",
    "RtfPipe": "MIT",
    "ServiceStack.Text": "AGPL-3.0-only with the ServiceStack FOSS exception",
    "UTF.Unknown": "MPL-1.1",
    "XmpCore": "BSD-3-Clause",
}

# Not packages of their own, but in the release all the same.
BUNDLED = [
    (".NET runtime", "MIT", "(c) .NET Foundation and Contributors", "https://github.com/dotnet/runtime"),
    ("Inter typeface (in Avalonia.Fonts.Inter)", "OFL-1.1", "Copyright The Inter Project Authors", "https://github.com/rsms/inter"),
    ("SQLite (in SQLitePCLRaw)", "Public domain", "", "https://www.sqlite.org/copyright.html"),
]

INTRO = """# Third-party notices

Cinder is licensed under Apache-2.0 (see LICENSE). A release also contains the libraries below,
each under its own licence. The exact versions in a release are in its `cinder-sbom.cdx.json`.
The Windows zip and the Linux packages carry the licence files the libraries came with in their
`licenses` folder, including those of the native code some of them bundle.

This file is written by `packaging/third_party.py`; CI fails when a library is missing from it.

Some deserve a closer look before you redistribute Cinder or build on it:

- **ServiceStack.Text** comes with `evtx`, the event log reader. It is under AGPL-3.0, with an
  exception for open-source applications under the licences it lists; Apache-2.0 is one of them.
  A closed-source product built from Cinder is not covered by that exception.
- **QuestPDF** writes the PDF reports. Its community licence is free for open-source projects,
  for companies below 1 million USD in yearly revenue, and for those who only use it through
  another package. A larger company that builds on Cinder's source should read its terms.
- **OpenMcdf**, **PacketDotNet** (MPL-2.0) and **UTF.Unknown** (MPL-1.1) are used unmodified.
  Their source code is at the addresses in the table.
- **Inter** is a font under the SIL Open Font License.
"""


def packages() -> dict[str, tuple[Path, ET.Element]]:
    """Shipped packages by name: the folder NuGet unpacked each to, and its metadata."""
    if not ASSETS.is_file():
        sys.exit(f"{ASSETS} is missing. Run: dotnet restore src/Cinder.App")
    assets = json.loads(ASSETS.read_text(encoding="utf-8"))
    folders = [Path(folder) for folder in assets["packageFolders"]]
    found: dict[str, tuple[Path, ET.Element]] = {}
    for key, library in assets["libraries"].items():
        name = key.split("/")[0]
        if library["type"] != "package" or NOT_SHIPPED.match(name):
            continue
        folder = next((f / library["path"] for f in folders if (f / library["path"]).is_dir()), None)
        if folder is None:
            sys.exit(f"{key} is not in the NuGet cache. Run: dotnet restore src/Cinder.App")
        found[name] = (folder, ET.parse(next(folder.glob("*.nuspec"))).getroot())
    return dict(sorted(found.items(), key=lambda item: item[0].lower()))


def field(nuspec: ET.Element, name: str) -> str:
    element = next((e for e in nuspec.iter() if e.tag.rpartition("}")[2] == name), None)
    return " ".join((element.text or "").split()) if element is not None else ""


def licence_of(name: str, nuspec: ET.Element) -> str:
    element = next((e for e in nuspec.iter() if e.tag.rpartition("}")[2] == "license"), None)
    if element is not None and element.get("type") == "expression" and element.text:
        return element.text.strip()
    if name in STATED_ELSEWHERE:
        return STATED_ELSEWHERE[name]
    sys.exit(f"{name} does not state its licence in a form NuGet understands. "
             f"Read it at {field(nuspec, 'projectUrl')} and add it to STATED_ELSEWHERE in {__file__}.")


def rows() -> list[tuple[str, str, str, str]]:
    listed = [
        (name, licence_of(name, nuspec), field(nuspec, "copyright") or field(nuspec, "authors"), field(nuspec, "projectUrl").split("?utm")[0])
        for name, (_, nuspec) in packages().items()
    ]
    return listed + BUNDLED


def write() -> None:
    listed = rows()
    lines = [INTRO, "## Libraries\n", "| Library | Licence | Copyright or authors | Source |", "| --- | --- | --- | --- |"]
    lines += [f"| {name} | {licence} | {holder.replace('|', '/')} | {source} |" for name, licence, holder, source in listed]
    lines.append("\n## Licence texts\n")
    for text in sorted(TEXTS.glob("*.txt")):
        if any(text.stem in licence or text.stem == name for name, licence, _, _ in listed):
            lines += [f"### {text.stem}\n", "```text", text.read_text(encoding="utf-8").strip("\n"), "```\n"]
    NOTICES.write_text("\n".join(lines).rstrip("\n") + "\n", encoding="utf-8", newline="\n")
    print(f"{NOTICES.name}: {len(listed)} entries")


def check() -> None:
    text = NOTICES.read_text(encoding="utf-8")
    missing = [f"{name} ({licence})" for name, licence, _, _ in rows() if f"| {name} | {licence} |" not in text]
    if missing:
        sys.exit("THIRD-PARTY-NOTICES.md does not list: " + ", ".join(missing)
                 + "\nRun: python packaging/third_party.py write")
    print("THIRD-PARTY-NOTICES.md lists every shipped package.")


def collect(target: Path) -> None:
    """Copies each package's own licence and notice files; identical ones are stored once."""
    shutil.rmtree(target, ignore_errors=True)
    target.mkdir(parents=True)
    sources = [(name, folder) for name, (folder, _) in packages().items()]
    cache = Path(next(iter(json.loads(ASSETS.read_text(encoding="utf-8"))["packageFolders"])))
    sources += [("dotnet-runtime", folder) for folder in sorted(cache.glob("microsoft.netcore.app.runtime.*/*"))[-1:]]
    stored: set[bytes] = set()
    for name, folder in sources:
        for file in sorted(folder.rglob("*")):
            relative = file.relative_to(folder)
            if not file.is_file() or file.suffix.lower() not in ("", ".txt", ".md"):
                continue
            if not re.search(r"licen[cs]e|notice|copying|third-?party", str(relative), re.IGNORECASE):
                continue
            content = file.read_bytes()
            if content in stored:
                continue
            stored.add(content)
            shutil.copyfile(file, target / ("-".join((name, *relative.parts))))
    print(f"{len(stored)} licence files in {target}")


if __name__ == "__main__":
    match sys.argv[1:]:
        case ["write"]:
            write()
        case ["check"]:
            check()
        case ["collect", directory]:
            collect(Path(directory))
        case _:
            sys.exit(__doc__)
