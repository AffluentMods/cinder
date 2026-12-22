<div align="center">

<img src="assets/branding/cinder-hero.png" alt="Cinder - open-source digital-forensics toolkit" width="100%" />

# Cinder

**The open-source forensics toolkit that's both genuinely powerful and genuinely beautiful.**

*What remains tells the story.*

[![License: Apache 2.0](https://img.shields.io/badge/License-Apache%202.0-FF7A1A.svg)](LICENSE)
[![CI](https://github.com/AffluentMods/cinder/actions/workflows/ci.yml/badge.svg)](https://github.com/AffluentMods/cinder/actions/workflows/ci.yml)
[![CodeQL](https://github.com/AffluentMods/cinder/actions/workflows/codeql.yml/badge.svg)](https://github.com/AffluentMods/cinder/actions/workflows/codeql.yml)
[![GitHub release](https://img.shields.io/github/v/release/AffluentMods/cinder?color=FF7A1A)](https://github.com/AffluentMods/cinder/releases)
[![Sponsor](https://img.shields.io/badge/sponsor-%E2%9D%A4-FF7A1A)](https://github.com/sponsors/AffluentMods)

[**Download**](https://github.com/AffluentMods/cinder/releases) ·
[**Documentation**](docs/) ·
[**Roadmap**](ROADMAP.md) ·
[**Contributing**](CONTRIBUTING.md) ·
[**Security**](SECURITY.md)

</div>

---

## What is Cinder?

Cinder is a unified, cross-platform digital forensics workstation that
consolidates what currently requires eight separate tools - Autopsy,
FTK Imager, the Eric Zimmerman suite, Volatility, Hindsight, ExifTool,
Plaso, and WinHex - into one modern application with one UI, one case
format, and one workflow.

Built for digital forensics examiners, incident responders, security
students, and homelab tinkerers who deserve better than 1995-era UIs and
five-figure price tags. Built natively in C# .NET 10 on Avalonia 11 so it
looks and feels right on both Windows 11 and Linux.

## Status: v0.3.0, December 2026

Cinder is **pre-alpha but actively useful**. Most parsers and the core
case workflow run end-to-end today, but none of the artifact parsers has
been compared with a reference tool yet. Signed kernel drivers, RAM
capture and package-manager installs are still on the roadmap.

| Phase | Status | What's in it |
|---|---|---|
| **0 - Foundation** | ✅ shipped | Avalonia shell, design system, command palette, SQLite case store, hash-chained custody log, Serilog, branding, CI |
| **1 - Hex viewer & hashing** | ✅ shipped | Hex viewer that reads only what is shown, so a 100 GB image opens at once, inspector, MD5/SHA-1/SHA-256/BLAKE3, 60+ signature scanner |
| **1.5 - Shell & UX** | ✅ shipped | Home dashboard, per-tool help (F1), multi-case tabs, persistent recents, friendly empty states |
| **2 - Imaging & verification** | ✅ shipped | In-process acquisition to raw / E01 / AFF4 / VHD / VHDX with hash-on-read and bad-sector fallback (E01 verified with libewf, AFF4 with pyaff4); read + verify for all of them; any→any conversion with re-read; VHD, VHDX and ISO mount on Windows, raw images on Linux. Signed write-blocker driver pending |
| **3 - Filesystem & carving** | ✅ shipped | NTFS / FAT / ext2-4 / ISO9660 / VHD(X) via DiscUtils; `$UsnJrnl` and `$LogFile` parsers; alternate data streams, hidden and deleted files; carver for whole images or free space only |
| **4 - Windows artifacts** | 🟡 shipped, unverified | Registry, EVTX, Prefetch, LNK, Jumplists, Shellbags, USB/Wi-Fi history, Amcache, ShimCache, SRUM, browser history, email - all parse, none yet diffed against a reference tool ([why](LIMITATIONS.md#parser-validation)) |
| **5 - Linux artifacts** | ✅ shipped | shell history (bash, zsh, fish), auth.log and syslog with rotated and `.gz` logs, wtmp / btmp, cron, passwd/shadow, SSH known_hosts |
| **6 - Search, timeline, YARA** | ✅ shipped | Full-text search, super-timeline with ATT&CK tags (one per case, kept in memory), YARA-lite (a subset of the language), IOC match, hash sets, Map, Communication graph |
| **7 - Memory forensics** | 🟡 partial | The Memory tool runs Volatility 3 when you have it installed; RAM capture needs a signed driver |
| **8 - Reporting & case mgmt** | ✅ shipped | Real PDF (QuestPDF) + DOCX (OpenXml) reports, signed custody log, encrypted case copies, the read-only Cinder Reader, JSON workflows |
| **9 - AI assistant** | ✅ shipped, off by default | A dock beside your work. Local (Ollama, LM Studio) or hosted (Anthropic, OpenAI, OpenRouter, Mistral, any OpenAI-compatible server); reads the open case through named tools; the same tools over MCP |
| **10 - Network, mobile, cloud** | 🟡 partial | PCAP ✅, iOS backup ✅, Android adb ✅, cloud sign-in unfinished and not listed in the app |

Full status with line-by-line detail: **[ROADMAP.md](ROADMAP.md)**.
Known limits with workarounds: **[LIMITATIONS.md](LIMITATIONS.md)**.

## Screenshots

Every frame is synthetic: a generated NTFS volume and a made-up case. How they
are produced, and the rules for what may appear in them, are in
[docs/screenshots.md](docs/screenshots.md).

<div align="center">

| Home | Hex Viewer |
|---|---|
| <img src="assets/screenshots/home.png" alt="Home showing the open case with its next steps, recent cases and evidence, and the first-time guide" /> | <img src="assets/screenshots/hex.png" alt="Hex Viewer on an NTFS image with a FILETIME selected and decoded in the data inspector" /> |
| The open case and what to do next with it; start a case, reopen one, or look at a file without one. | Bytes coloured by class, an entropy overview strip, and a data inspector that decodes the selection. |

| Filesystem | Disk imager |
|---|---|
| <img src="assets/screenshots/filesystem.png" alt="Filesystem tool listing an NTFS volume with MFT record numbers and timestamps" /> | <img src="assets/screenshots/imager.png" alt="Disk imager after imaging a volume to E01, showing the bytes written and the MD5 and SHA-256 hashes" /> |
| Every file and folder on a disk image, with its record number and times. Filter, bookmark, export. | Image a disk or file to raw, E01, AFF4, VHD or VHDX. Every byte is hashed as it is read. |

| Reports | Command palette |
|---|---|
| <img src="assets/screenshots/report.png" alt="Reports tool with a findings section and bookmarks loaded as exhibits" /> | <img src="assets/screenshots/palette.png" alt="Command palette open over the Hex Viewer, listing commands with their shortcuts" /> |
| Write the report in sections; bookmarks become numbered exhibits; export PDF/A, Word, HTML, Markdown or JSON. | Ctrl+K reaches every command and tool by name, with its shortcut beside it. |

</div>

## Cinder vs the alternatives

| Capability | **Cinder** | Autopsy | FTK Imager | EZ Tools | Volatility |
|---|---|---|---|---|---|
| Modern native cross-platform UI | ✅ Avalonia 11 | 🟡 Java Swing | 🟡 Win32 only | ❌ separate CLIs | ❌ CLI |
| Open source | ✅ Apache-2.0 | ✅ Apache-2.0 | ❌ freeware, closed | ✅ MIT | ✅ GPL-2 |
| Hex viewer (100 GB+ images) | ✅ paged reads + streaming find | 🟡 basic | 🟡 basic | ❌ | ❌ |
| Disk imaging (raw / E01 / AFF4 / VHD / VHDX) | ✅ in-process, libewf- and pyaff4-verified output | ✅ | ✅ E01 / raw / AFF4 | ❌ | ❌ |
| NTFS journals (`$UsnJrnl`, `$LogFile`) | ✅ in-process, names recovered from slack | 🟡 USN via plugin | ❌ | ✅ MFTECmd / LogFileParser | ❌ |
| Filesystem parsers (NTFS/FAT/ext) | ✅ DiscUtils, in-process | ✅ via pytsk | ❌ | ❌ | ❌ |
| Windows artifact suite | 🟡 EZ libs in-process, unverified vs reference | ✅ ingest modules | ❌ | ✅ separate CLIs | ❌ |
| Email (.msg / .eml / .mbox) | ✅ | ✅ via plugin | ❌ | ❌ | ❌ |
| PCAP / PCAPNG | ✅ SharpPcap | 🟡 via plugin | ❌ | ❌ | ❌ |
| YARA scanning | 🟡 subset, no regex strings | ✅ | ❌ | ❌ | ✅ |
| Full-text Lucene search | ✅ | ✅ | ❌ | ❌ | ❌ |
| Map (EXIF GPS auto-ingest) | ✅ | 🟡 | ❌ | ❌ | ❌ |
| Communication graph (email → DAG) | ✅ | ❌ | ❌ | ❌ | ❌ |
| Memory forensics | 🟡 runs your Volatility 3 | 🟡 plugin | ❌ | ❌ | ✅ canonical |
| PDF + DOCX reports | ✅ in-process | ✅ HTML/PDF | ❌ | ❌ | ❌ |
| AI assistant, your own model | ✅ local or hosted | ❌ | ❌ | ❌ | ❌ |
| Workflow DAG runner | ✅ JSON DAG + handlers | 🟡 ingest modules | ❌ | ❌ | 🟡 plugins |
| Single unified case format | ✅ SQLite + tamper-evident custody log | ✅ | ❌ | ❌ | ❌ |
| Telemetry | ✅ never | ✅ never | ✅ never | ✅ never | ✅ never |
| Price | Free, forever | Free, forever | Free download, closed | Free | Free |

✅ ships and works · 🟡 partial / shell-only · ❌ not provided · ⬜ planned

Where Cinder distinguishes itself: **one app instead of eight**, **modern
cross-platform native UI**, **everything in-process** (no Python venv
churn for the common Windows-artifact cases), and an **assistant that
runs on a model you choose**, including one on your own machine.

Where the established tools win today: **Autopsy** has a decade-plus of
courtroom history and deeper ingest-module ecosystem; **Volatility** is
the canonical memory tool, and Cinder runs it rather than replacing it; **FTK Imager** is still the friendliest single-purpose
acquisition tool on Windows.

## Install

### Today

Download the self-contained build for your platform from the
[**latest GitHub Release**](https://github.com/AffluentMods/cinder/releases/latest) -
no dependencies to install, no Python venv to manage, the runtime is
bundled.

Each download holds three programs: **Cinder**, the command line tool
**cinder-cli**, and **Cinder Reader**, a small read-only viewer for someone
you hand a case to.

**Windows** - `cinder-windows-x64.zip`. Extract it to a folder of its own and
start `Cinder.exe`. `cinder-cli.exe` and `CinderReader.exe` are beside it.
Right-click → Run as administrator if you need to read a physical disk.

**Linux** - `cinder-linux-x64.tar.gz`. Extract it to a folder of its own:
```bash
mkdir cinder && tar xzf cinder-linux-x64.tar.gz -C cinder
./cinder/Cinder
```

**Verify the download** against `SHA256SUMS.txt` from the release page:
```bash
sha256sum -c SHA256SUMS.txt
```

### Signature status

Windows releases are **currently unsigned**. Cinder has an active
application with the [SignPath Foundation](https://signpath.org)'s free
code-signing program for open-source projects; the release workflow at
[`.github/workflows/release.yml`](.github/workflows/release.yml) is already
wired to submit signing requests via `signpath/github-action-submit-signing-request`
the moment approval lands - see [`.signpath/`](.signpath/) for the artifact
configuration and signing policies.

**Until the certificate is issued you will see one of two things on Windows:**

1. **SmartScreen**: a blue "Windows protected your PC" panel on first
   launch of `Cinder.exe`. Click **More info** → **Run anyway**.
2. **A yellow badge in your browser's download bar**: the browser (Edge /
   Chrome / Firefox) doesn't yet recognise the SHA-256 of the exe.
   Choose **Keep** (Chrome / Edge) or the equivalent in Firefox.

Neither of these means the file is malicious. They mean the file is
new to Microsoft's reputation service and unsigned - the same state as
every open-source Windows binary before it accumulates enough downloads
or gets code-signed.

**How to verify a release manually** (Windows PowerShell):

```powershell
# 1. Download cinder-windows-x64.zip + SHA256SUMS.txt from the release page
$expected = (Get-Content .\SHA256SUMS.txt | Select-String cinder-windows-x64.zip).ToString().Split()[0].ToLower()
$actual   = (Get-FileHash .\cinder-windows-x64.zip -Algorithm SHA256).Hash.ToLower()
if ($expected -eq $actual) { "OK" } else { "MISMATCH - do not run" }
```

Or on Linux / WSL:
```bash
sha256sum -c SHA256SUMS.txt --ignore-missing
```

The `SHA256SUMS.txt` in every release is generated inside GitHub Actions
from the exact bytes that will be published, so a match shows the download
arrived whole. It does not show who made it: the list sits beside the
files. From 0.3.0 on, every file also carries a signed statement of which
workflow run built it from which commit. Check that with the
[GitHub CLI](https://cli.github.com/):

```bash
gh attestation verify cinder-windows-x64.zip --repo AffluentMods/cinder
```

### Coming (package-manager installers)

`winget`, `.deb`, `.rpm` and AppImage packages are not published yet. The
scripts that build the Linux ones are in
[`packaging/linux`](packaging/linux/), and the winget manifests in
[`packaging/winget`](packaging/winget/).

## Quickstart: your first case in five minutes

1. **Launch Cinder** and click **New case** from the home dashboard.
   Pick a name and a directory; Cinder creates a SQLite-backed case store
   with a hash-chained chain-of-custody log inside it.
2. **Open evidence**: drop a disk image (`.E01`, `.aff4`, `.dd`, `.raw`, `.vhd`,
   `.vhdx`), a registry hive (`NTUSER.DAT`, `SYSTEM`), an event log
   (`.evtx`), a PCAP, a `.msg` / `.eml` / `.mbox`, or basically anything.
   Cinder's signature scanner auto-routes the file to the right tool.
3. **Browse with the Hex viewer** (Ctrl+O) and the **Inspector** to read
   bytes, decode integers / floats / GUIDs / FILETIME at the caret.
4. **Search the text**: Search tool → "Index a folder…". It indexes the
   folder you choose, documents and binaries alike, and finds words as you
   type them. The files on a disk image are not in it until you extract them.
5. **Export a report** (Reports tool) as PDF or DOCX with cover metadata,
   per-section narrative, embedded exhibit cards, and a full exhibit
   index - no external converters.

Press **F1** on any tool for a "what it is, when to use it, how" written
explainer. Press **Ctrl+K** anywhere to open the command palette.

## Build from source

Prerequisites: **.NET 10 SDK** and **Git**. Python 3.12 is only needed to
read memory dumps (Volatility 3) and PST / OST mail. Full setup in
[CONTRIBUTING.md](CONTRIBUTING.md).

```bash
git clone https://github.com/AffluentMods/cinder.git
cd cinder
dotnet build
dotnet run --project src/Cinder.App
```

Tests:
```bash
dotnet test
```

## Permissions

Forensic tools need raw disk access.

- **Windows**: start Cinder as Administrator.
- **Linux**: `sudo cinder`. Do not use `setcap`: every user of the computer
  could then read and write its disks through Cinder.
- **Either way**: put a hardware write-blocker in front of original
  evidence. Cinder does not block writes itself.

## Architecture

```
┌─────────────────────────────────────────────────────────────────────┐
│                 Avalonia UI 11  (cross-platform shell)              │
│              MVVM via CommunityToolkit · FluentAvalonia             │
└──────────────────┬──────────────────────────────────┬───────────────┘
                   │                                  │
   ┌───────────────▼─────────────┐    ┌───────────────▼──────────────┐
   │     Cinder.Core (.NET 10)   │    │  Cinder.AI / Search /        │
   │  case store · custody log · │    │  Reports / Workflow / Hex /  │
   │  hash service · signatures  │    │  Carving / Imaging / Plugins │
   └──────┬─────────┬────────────┘    └──────────────────────────────┘
          │         │
   ┌──────▼─────┐ ┌─▼─────────────────┐    ┌─────────────────────────┐
   │ SQLite     │ │ Cinder.Native     │    │  Your own Python        │
   │ case DB    │ │ ↓ Windows / Linux │ ←→ │  Volatility 3 (Memory), │
   └────────────┘ │ platform code     │    │  libpff (PST / OST)     │
                  └───────────────────┘    └─────────────────────────┘
```

Detail in [docs/plan.md](docs/plan.md) §2 (Architecture).

## Why open source?

When defense counsel can audit the tool that produced your evidence,
methodology challenges are easier to defeat. Open-source forensic tools
(The Sleuth Kit, Volatility, Plaso) hold their ground in courtrooms
against five-figure commercial alternatives for exactly this reason.
Cinder follows that posture: every parser is reviewable, every algorithm
is auditable, and the SHA-256 of every exported report is in the case's
custody log.

## Security

Cinder reads attacker-controlled bytes by definition. The threat model,
the v0.1.0 hardening pass (command injection, decompression bombs,
plugin trust gates, key zeroization), and the responsible-disclosure
process all live in **[SECURITY.md](SECURITY.md)**. Report
vulnerabilities privately via [GitHub Security
Advisories](https://github.com/AffluentMods/cinder/security/advisories/new) -
**never as a public issue.**

## Telemetry

**None.** Cinder does not phone home. Ever. No analytics, no crash
reporting that uploads to a server, no usage pings, and no network call
it makes by itself: the update check runs only when you choose "Check
for updates" from the command palette. Your evidence stays on your
machine.

## Contributing

Contributions are welcomed and encouraged - every parser, every artifact,
every UI polish helps. Read **[CONTRIBUTING.md](CONTRIBUTING.md)** for the
dev setup, coding conventions, and PR workflow. Issues tagged
[`good first issue`](https://github.com/AffluentMods/cinder/labels/good%20first%20issue)
are intentionally scoped for newcomers.

This project adheres to the [Contributor Covenant 2.1
Code of Conduct](CODE_OF_CONDUCT.md). Be excellent to each other.

## Sponsor

Cinder is free and will stay free. If it saves you time,
[sponsor on GitHub](https://github.com/sponsors/AffluentMods) or
contribute a parser. Funds go toward code-signing certificates, test
hardware, and domain renewals - not salaries.

## License

[Apache License 2.0](LICENSE) - use it commercially, fork it, embed it,
modify it. Just keep the copyright notice and don't sue us over patents.

## Acknowledgments

Cinder stands on the shoulders of giants in the digital-forensics
community, both open-source projects and individuals:

- [The Sleuth Kit](https://www.sleuthkit.org/) and Brian Carrier
- [Autopsy](https://www.autopsy.com/) and Basis Technology
- [Volatility Framework](https://volatilityfoundation.org/) and the
  Volatility Foundation
- [Eric Zimmerman's tools](https://ericzimmerman.github.io/) - `Registry`,
  `evtx`, `Lnk`, `Prefetch`, `JumpList`
- [Plaso / log2timeline](https://plaso.readthedocs.io/)
- [DiscUtils](https://github.com/LTRData/DiscUtils),
  [PdfPig](https://github.com/UglyToad/PdfPig),
  [QuestPDF](https://www.questpdf.com/),
  [SharpPcap](https://github.com/dotpcap/sharppcap),
  [MetadataExtractor](https://github.com/drewnoakes/metadata-extractor-dotnet),
  [MsgReader](https://github.com/Sicos1977/MSGReader),
  [Lucene.NET](https://lucenenet.apache.org/), and every other library
  listed, with its licence, in
  [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- [Avalonia UI](https://avaloniaui.net/) and the Avalonia community

Built by [Affluent Labs](https://github.com/AffluentMods).
