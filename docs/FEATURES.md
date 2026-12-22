# Cinder: feature reference

A single-document map of what Cinder is, how it is built, and what every tool actually does
today. Written so that someone picking up the codebase can
orient without reading the source first. Status words are used precisely: **works** means
it runs end-to-end against real input in-process; **shell** means the UI exists and the
implementation is a placeholder or depends on an external component that is not shipped.

Companion documents: [README](../README.md) (positioning), [ROADMAP](../ROADMAP.md)
(phase status), [LIMITATIONS](../LIMITATIONS.md) (what is blocked on external work),
[SECURITY](../SECURITY.md) (threat model, audits, what the custody chain proves),
[CHANGELOG](../CHANGELOG.md) (every change by release), [TESTING](../TESTING.md).

---

## 1. What it is

Cinder is a cross-platform (Windows 11 / Linux) desktop digital-forensics workstation:
one application, one case format, one UI over the work that otherwise spans Autopsy,
FTK Imager, the Eric Zimmerman suite, Volatility, Hindsight, ExifTool, Plaso and a hex
editor. C# / .NET 10, Avalonia 11 UI, Apache-2.0, no telemetry.

Honest positioning: the durable value is **one modern shell over the best .NET forensics
libraries** - Eric Zimmerman's parsers, DiscUtils, Lucene.NET, QuestPDF, SharpPcap,
MetadataExtractor, MsgReader - plus the parts Cinder builds itself: the case store with a
hash-chained custody log with signed, RFC 3161-timestamped attestations, in-process
acquisition and conversion across raw / E01 / AFF4 / VHD / VHDX (E01 output verified with
libewf, AFF4 with pyaff4), the NTFS readers (`$MFT` walk, `$UsnJrnl`, `$LogFile`),
the hex viewer, the carver, the super-timeline with ATT&CK tagging and Timesketch export,
and an assistant that runs on a model the examiner chooses. Every Windows-artifact parser and
every image format runs in-process; Python is started only for Volatility 3 and for PST / OST
mail, and it is the examiner's own.

## 2. Architecture

### Projects (`src/`)

| Project | Role | Notes |
|---|---|---|
| `Cinder.App` | Avalonia shell, every view-model, every tool implementation, app services | ~55% of all code. **Parsing logic lives here**, in `ViewModels/Tools/*.cs`, not in the library projects - the biggest structural debt (see §9). |
| `Cinder.Core` | Case store (SQLite + Dapper + migrations), custody log, hash service (MD5/SHA-1/SHA-256/BLAKE3 streaming), signature scanner (60+ magics), encrypted-container heuristic, `ExecutableResolver`, `TabularExporter`, `FeatureExtractor` | The genuinely reusable core. |
| `Cinder.Imaging` | `DriveList` (model, serial, size), `EwfReader`/`EwfStream` (in-process E01, multi-segment, verification), `Aff4Reader`/`Aff4Writer` (AFF4 standard + pre-standard index layouts, zlib/snappy/LZ4/stored), `EwfWriter`, `InProcessImager` (raw/E01/AFF4/VHD/VHDX, retry + sector fallback), `ImageConverter` (any ↔ any with re-read), `EvidenceOpener` (E01 / AFF4 / VHD / VHDX / raw → `Stream`, detected by magic), mounters (VHD/VHDX/ISO via PowerShell; Linux loop), shadow-copy enumeration, write-blocker wrappers | Ex01, L01, VMDK, QCOW and VDI are recognised and refused; split raw images are joined. EWF reader is hardened against malformed input; damaged chunks are zero-filled and reported, never silently truncated. |
| `Cinder.Carving` | `FileCarver` (header/footer, vectorised, 30+ signatures), `SlackUnallocCarver` (given regions, used for free space) | At most 10,000 results a run. |
| `Cinder.Hex` | `HexViewer` control (virtualised, `ILogicalScrollable`), `FileHexBuffer` (positioned reads, not a memory map: a file that vanishes is an error message, not a crash), `HexSearch` (streaming find), bookmarks, overlays | |
| `Cinder.Search` | Lucene.NET `CaseIndex`, `SuperTimeline` + `TimelineExporter` + `MitreTagger`, `HashSetService` (NSRL, SQLite), `CommunicationGraph`, `GeoPoint` index, `VirusTotalClient` | YARA scanning is `Cinder.App/Services/YaraLite`. |
| `Cinder.Reports` | `ReportBuilder` (Markdown model), `ReportExporter` (MD/HTML/PDF/DOCX/JSON), `QuestPdfDocument`, `DocxReportWriter` (OpenXml) | PDF and DOCX are real, in-process. |
| `Cinder.Cases` | `EncryptedBundle` (AES-256-GCM encrypted copy of a case, PBKDF2 600k), `CaseBranching` (multi-examiner branches/commits) | Encrypted copies are used by the app, the command line and the Reader. `CaseBranching` is library code only: nothing in the app uses it. |
| `Cinder.AI` | `IAiProvider` with Ollama, LM Studio, Anthropic and OpenAI-compatible providers, `AiProviderPresets`, `CinderToolRegistry` (the tools a model may call), `Mcp` (MCP server over stdio and loopback HTTP), `UntrustedText` (marks evidence text as data), `AnomalyDetector` (statistical, no model) | The tools themselves are in `Cinder.App/Services/WorkspaceAiBridge.cs`. |
| `Cinder.Workflow` | JSON DAG model + topological executor | Handlers live in `Cinder.App/ViewModels/Tools/WorkflowHandlers.cs`. |
| `Cinder.Plugins` | `IPlugin` contract, `PluginLoader` (per-user trust store, SHA-256 approval per file and per dependency; native libraries are loaded from a private copy that was checked), `PythonScriptingHost` | Plugins run in-process; isolation is planned. |
| `Cinder.Artifacts`, `.Windows`, `.Linux` | `IArtifact` contract; sidecar clients for the Python workers | The app does not use the clients. The Windows/Linux projects are thin - the real parsers are in `Cinder.App`. |
| `Cinder.Filesystems` | `DiscUtilsWalker`, `UsnJournal`, `NtfsLogFile`, `FreeSpaceMap`, `EvidenceVolumes` | In-process, no Python. |
| `Cinder.Memory`, `.Mobile`, `.Network`, `.Cloud` | Sidecar clients (vol3, backup, pcap) and cloud OAuth/PKCE connectors | The tools do not use the sidecar clients; cloud sign-in is unfinished. |
| `Cinder.Sidecar` | JSON-RPC 2.0 over NDJSON stdio, `SidecarClient` | |
| `Cinder.Native`, `.Windows`, `.Linux` | `IPlatform` abstraction; raw-device IO is stubbed | |
| `Cinder.Cli` | `cinder-cli`: `image`, `image verify`, `image convert`, `image list`, `case create / migrate / pack / unpack`, `custody verify`, `report build`, `hash`, `sig identify`, `mcp` | One command table and one parser: options in any order. Exit 0 = done, 2 = failed, 64 = wrong command line and nothing was run, 130 = stopped; `image` and `custody verify` also use 1 (`--help`). Image commands write no custody entries. |
| `Cinder.Reader` | Read-only viewer, in every download: opens a case or an encrypted copy, checks the custody log and its signatures, shows the findings and the log | Never writes to the case. |

`parsers/` holds the Python workers (`windows`, `linux`, `filesystem`, `imager`, `memory`,
`scripting`, `echo`). They are tested, and the app does not use them. Cinder downloads nothing: the two tools that need Python (PST / OST
mail and Volatility) use a virtual environment at `%LOCALAPPDATA%\Cinder\venv` if you have
created one, otherwise `python` on PATH. `drivers/` holds WDK/LiME sources that do not build in
CI (see LIMITATIONS).

### Shell composition

`MainWindowViewModel` owns the command palette, the hex buffer tabs, the open-case tab strip
(`CaseSession` records) and `WorkspaceViewModel`, which builds the five rail sections and every
tool view-model. `ToolHost.axaml` picks a view per tool `Kind`; most parser tools share
`SidecarRunnerView` (pick evidence → grid → status bar) bound to `SidecarToolViewModel`.

Key services (`Cinder.App/Services`): `CommandRegistry`/`CommandRegistration` (Ctrl+K),
`SettingsStore` (settings.json, API keys DPAPI-encrypted on Windows, 0600 on Unix),
`RecentsStore`, `CrashHandler` (+ `FatalErrorDialog` for Linux / macOS), `UpdateChecker`
(GitHub releases over HTTPS, only when the examiner runs "Check for updates"; nothing is
downloaded), `ThemeService`, `DocumentReader`, `TimelineIngester`, `YaraLite`, `Vol3Runner`,
`ActiveCaseContext` (the active case for custody logging), `AppNavigator` (tools asking the
shell to open a file or a case).

### Case format

One SQLite file per case (`CaseStore`, migrations embedded). Tables: the case row,
`custody_entries` (sequence, timestamp, examiner, action, details JSON, prev/entry hash,
`hash_version`), `custody_attestations`, `bookmarks`, `hashes` and `report_drafts`. A file holds
one case. Entries written since 0.3.0 also hash the case id, so an entry cannot be moved to
another case; older entries keep their own version and still verify. Chain, version 1: `SHA-256(prev ‖ US ‖ seq ‖ US ‖ ts ‖ US ‖ examiner ‖ US ‖ action ‖ US ‖ details)`
with U+001F rejected from every field. **Tamper-evident, not tamper-proof** - the hash is
unkeyed and stored beside the data; SECURITY.md explains.

## 3. Tools: Files, Windows, Other sources

The rail has six groups under Home: Files, Windows, Other sources, Analyze, Acquire and Case.

| Tool | Status | What it does | Where |
|---|---|---|---|
| **Hex Viewer** | works | Reads only what is shown, so any size opens at once; 14-type inspector at caret (ints LE/BE, floats, GUID, epoch, FILETIME); selection, copy-as-hex, bookmarks, nav history, goto, multi-tab; **Find** (ASCII/UTF-16/hex/regex, streaming with window overlap); signature badge + extension-mismatch flag; one-click route to the right tool | `Cinder.Hex`, `HexViewModel`, `Inspector` |
| **Strings** | works | ASCII + UTF-16LE extraction with min-length, from a file or the disk inside an image; live filter with **modes**: substring, regex, or a **feature preset** (email, URL, IPv4/6, domain, Luhn-checked card numbers, phone, BTC/ETH, MD5/SHA-1/SHA-256, Windows/UNC paths, MAC, JWT, AWS key, private key, Base64); gibberish suppression (never applied to what a search found); container-format banner; double-click → hex offset; CSV/JSON export | `StringsTool.cs`, `Core/Analysis/FeatureExtractor` |
| **Gallery** | works | Image viewer with EXIF panel (MetadataExtractor); GPS → Map; pictures over 210 million pixels are not decoded | `GalleryTool.cs` |
| **Documents** | works | Text extraction for DOCX/DOCM, XLSX/XLSM, PPTX, ODT/ODS/ODP, EPUB, RTF, PDF (PdfPig), HTML/XML, 20+ text/code formats; 50 MB in / 2 MB out caps; XXE closed | `Services/DocumentReader` |
| **Filesystem** | works | `DiscUtilsWalker` (in `Cinder.Filesystems`, tested against a checked-in NTFS image on Windows and Linux): NTFS / FAT / ext2-4 / ISO9660, whole-disk images per partition, VHD/VHDX, E01 via `EwfReader`; times from the file's own record; hidden and system files; alternate data streams; **deleted files** with the folder they were in, from the NTFS $MFT (`IsDeleted = true`); folders that could not be read are named; paged; **optional hashing + hash-set verdict** per file (Settings ▸ Hash sets) so `Unknown` in the row filter is the known-good filter; metadata row shows recorded E01 hashes labelled UNVERIFIED | `Cinder.Filesystems/DiscUtilsWalker.cs`, `ViewModels/Tools/` |
| **$LogFile** | works | `NtfsLogFile` parses the NTFS transaction log from any NTFS volume in an image or an extracted file: fixups, multi-page records, LSN ↔ offset validation, stale slack flagged, names / parent / `$FILE_NAME` timestamps from InitializeFileRecordSegment, Add/DeleteIndexEntry and Create/DeleteAttribute payloads; Microsoft's operation names; log format 1.x and 2.0 (2.0 tested on synthetic logs only); paged | `Cinder.Filesystems/NtfsLogFile.cs`, `LogFileTool.cs` |
| **USN journal** | works | `UsnJournal` parses `$UsnJrnl:$J` (V2/V3) from any NTFS volume in an image or an extracted `$J`; reason flags in MFTECmd/Plaso naming, MFT + parent references; paged, no row limit; reads on past a damaged stretch. Also ingested into the timeline from triage folders | `Cinder.Filesystems/UsnJournal.cs`, `UsnJournalTool.cs` |
| **Registry** | works | Eric Zimmerman `Registry` lib walk of any hive (NTUSER/SYSTEM/SOFTWARE/SAM/Amcache); `.LOG1` / `.LOG2` beside the hive are applied to a private copy, and a warning says when they are missing; row and depth budgets with truncation banner | `ViewModels/Tools/` |
| **Event Log** | works | `evtx` lib; every record with time, channel, provider, id, level, user, computer, the event data, and a built-in description for common ids; damaged records are counted | " |
| **Prefetch** | works | `Prefetch` lib; all 8 run times, run count, loaded files/dirs; single file, or a folder with its subfolders | " |
| **Shellbags** | works | BagMRU walk via `Lnk.ShellItems` decoders, reconstructed paths | `ViewModels/Tools/` |
| **Jumplists** | works | Automatic + custom destinations, AppId resolution | `ViewModels/Tools/` |
| **LNK** | works | `Lnk` lib; target, args, working dir, MAC times, volume serial, machine id | " |
| **Browser history** | works | Chromium family + Firefox SQLite read (staged copy so locked DBs parse) | " |
| **USB history** | works | Registry-driven USBSTOR across ControlSets | " |
| **Wi-Fi history** | works | `NetworkList\Profiles` SSIDs + timestamps | " |
| **SRUM** | works | ESE via `Microsoft.Database.Isam`; app resource usage, network usage, energy; SID + AppId resolution. Windows only: it needs the system's ESE engine | `ViewModels/Tools/` |
| **Amcache** | works | `InventoryApplicationFile` / legacy `File` | `ViewModels/Tools/` |
| **ShimCache** | works | Win8/10/11 AppCompatCache decoder | " |
| **Recycle Bin** | works | `$I` decode: original path, size, deletion time, owning SID | `ViewModels/Tools/` |
| **Email** | works / partial | `.msg` (MsgReader), `.eml`, `.mbox` in-process, sent and received times apart, unreadable messages counted; `.pst`/`.ost` via inline pypff script (needs Python + libpff-python) | `ViewModels/Tools/` |
| **Linux artifacts** | works | shell history (bash, zsh, fish), auth.log and syslog with rotated and `.gz` logs, wtmp / btmp, cron, passwd/shadow, SSH known_hosts from a mounted root or triage folder; the binary systemd journal is not read | `ViewModels/Tools/` |
| **Memory** | works (external) | `Vol3Runner` starts `volatility3.cli.main` in your Python with JSON output; pstree/psscan/netscan/dlllist/malfind/hashdump/lsadump | `Services/Vol3Runner` |
| **Network (PCAP)** | works | SharpPcap + PacketDotNet; per-packet time/proto/endpoints/flags; at most 50,000 packets, and says so; stops with a message on a corrupt capture | `ViewModels/Tools/` |
| **Mobile backup** | works | iOS `Manifest.db` enumeration; Android `.ab`, compressed or not, and a broken-off file says so; encrypted backups surfaced, not decrypted | " |

Every grid tool inherits `SidecarToolViewModel`: pick evidence → `LoadAsync` → `Rows`;
`AddRows(rows, budget)` flags truncation (status line + banner); **row filter** across all
columns (`VisibleRows`); **Export CSV / JSON** (formula-injection safe, exports what the
filter shows); **Bookmark selected** with a note → case `bookmarks` table + custody
annotation; every run is written to the custody log.

## 4. Tools: Analyze

| Tool | Status | What it does |
|---|---|---|
| **Super-timeline** | works | `TimelineIngester` walks a triage folder: EVTX records, Prefetch run times, LNK MAC times, NTUSER UserAssist (ROT13), Chromium/Firefox history, `.eml/.msg` dates, `$I` deletions, `$UsnJrnl$J` change records, `$LogFile` name events at `$FILE_NAME` creation. One timeline per case, kept in memory and not saved. Merged, sorted, histogram, filters (from/to, user, source, text, **ATT&CK**). **ATT&CK auto-tagging** on ingest (`MitreTagger`: Security/Sysmon/PowerShell event ids, execution evidence, deletions). **Export** to Timesketch JSONL, Timesketch CSV, and Sleuth Kit bodyfile - every matching event, not just the visible 5,000. |
| **Map** | works | EXIF GPS auto-ingest from a folder of images; manual points |
| **Comm graph** | works | `.eml/.msg/.mbox` From/To → directed who-talked-to-whom, deduped identities, degrees |
| **Full-text search** | works | Lucene.NET index built from a folder (hidden files included; DocumentReader for structured formats, readable text for binaries). Finds words as typed, needs every word, shows the text around a hit; Lucene syntax is an option. An index made before 0.3.0 has to be built again |
| **Hash sets** | works | NSRL CSV import into SQLite by column name (~200k rows/s), lookup by algorithm; refuses a database that is not a hash set; database path remembered in Settings and consumed by the Filesystem walk for per-file verdicts |
| **YARA** | works (subset) | `YaraLite`: rule parser + Aho-Corasick for literal, hex, nocase and wide strings, boolean conditions, global and private rules. Regex strings, wildcards and modules are not supported: such a rule is skipped and listed, and so are includes |
| **IOC match** | works | Indicator list (`IocList`: hashes / IPv4 / IPv6 / domain / URL / email / text, CSV-tolerant) × folder. `IocScanner` matches file hashes, paths, contents (YARA-lite, ASCII + UTF-16LE) and timeline events. Bounded and reports its limits |
| **VirusTotal** | works (needs your API key) | Hash-only lookup; only a well-formed MD5 / SHA-1 / SHA-256 is sent; logged to custody |
| **Assistant** (dock, not in the rail) | works with your model | Ollama, LM Studio, Anthropic, OpenAI, OpenRouter, Mistral or any OpenAI-compatible server. Reads the workspace through named tools; off by default. The same tools are offered over MCP (`cinder-cli mcp`), among them `find_timeline_anomalies`, which is statistics and needs no model |

## 5. Tools: Acquire

| Tool | Status | What it does |
|---|---|---|
| **Disk imager** | works (raw, E01, AFF4, VHD, VHDX) | `InProcessImager`: file / block device / E01 / AFF4 → `.dd`, EnCase 6 `.E01` chain (`EwfWriter`, libewf-verified), AFF4 v1.0 container (`Aff4Writer`, pyaff4-verified), or a dynamic VHD/VHDX (DiscUtils). Hash-on-read, retry then sector-level fallback with bad-sector offsets in `.log.json` (and the E01 error section), read-back of the finished image, custody entry. Drive list with model and serial; never writes over its source or onto the drive being imaged; an unfinished raw image can be continued. Devices need Administrator/root. No sidecar for any format |
| **Image verify** | works | In-process. E01: `EwfReader.VerifyAsync` re-reads the decoded media and compares to the recorded MD5/SHA-1. AFF4: re-reads the map and compares every digest recorded in `information.turtle` (MD5/SHA-1/SHA-256). VHD/VHDX: hashes the disk *contents* (what the imager's companion covers), not the container file. Raw: hashes and compares to a `.sha256/.sha1/.md5` companion or a `SHA256SUMS` line. Three distinct outcomes - verified / failed / **unverifiable** - and the result is written to custody with digests |
| **Mount image** | partial | VHD/VHDX/ISO via `Mount-DiskImage` (Windows); Linux `losetup`+`mount` read-only for a raw image of one file system. E01 and AFF4 cannot be mounted: convert, or use Filesystem. Detaches only what Cinder attached |
| **Convert format** | works (any ↔ any) | `ImageConverter.ConvertAsync`: raw / E01 / AFF4 / VHD / VHDX in any direction; output re-read through its own reader and checked against the digest computed while writing; a container source is checked against its recorded acquisition hash too |
| **Shadow copies** | works | `vssadmin` (Windows), btrfs/LVM/ZFS snapshots (Linux), with their times |
| **File carver** | works | Vectorised header/footer carving, 30+ signatures, validators for JPEG/PNG/PE, exact window ownership (no duplicate hits), whole image or free space only, partial files marked. At most 10,000 results, no resume |

All helper binaries (`python`, `powershell`, `vssadmin`, `lsblk`, `blockdev`, `zfs`,
`wkhtmltopdf`, browsers) are resolved through `ExecutableResolver` - system directory then
PATH, never the application or working directory (a verified planting vector for a
portable exe run as Administrator).

## 6. Tools: Case

| Tool | Status | What it does |
|---|---|---|
| **Cases** | works | Create / open / recents; multi-case tabs; make and open an encrypted copy of a case (AES-256-GCM, passphrase) |
| **Reports** | works | Templates: Expert Witness, Incident Response, Internal Audit, Plain. Sections editor, Markdown preview, **bookmarks → numbered Exhibits section** (note + every row column + who/when + index), what was not covered, optional chain-of-custody section, text saved in the case, export to Markdown / HTML / PDF (QuestPDF: cover, sections, exhibit cards, index, header/footer) / DOCX (OpenXml, core properties) / JSON playbook. The SHA-256 of every export is logged to custody, and an export fails if the case cannot be read |
| **Chain of custody** | works | View + verify. Records case created/opened, every parser run (tool, evidence, row count, truncation), verifications (digests + verdict), mounts, imaging, data exports, report exports, bookmarks, manual hashes. **Sign chain tip** with the examiner's ECDSA P-256 key (`CustodySigner`); attestations verify from the file alone and catch a rewrite of what they cover; "Compare with a signature…" checks the log against one kept elsewhere, which also shows entries cut from the end; optional RFC 3161 countersignature from a configured TSA (`Rfc3161Timestamper`) so they cannot be backdated; export as JSON for out-of-band publication |
| **Bookmarks** | works | Review / delete (custody-logged) / export the case's bookmarks |
| **Workflows** | works | JSON DAG, topological run; handlers `open-image`, `hash`, `registry`, `fs-enumerate`, `carve`, `report`, `index`; `ai-summary` degrades without a provider. Shows the paths it will read and write before it runs, reads only the chosen folder, never overwrites, and is logged to custody |
| **Plugins** | partial | Off by default; each file is trusted by SHA-256 in a per-user store and loads in its own `AssemblyLoadContext`; signer shown; native libraries from a private checked copy; no process isolation |
| **Settings** | works | Theme, hash-set database, custody time-stamp service, AI provider (key encrypted on Windows), MCP server |

Also: **Home dashboard** (recent cases/evidence, first-run guide), **command palette**
(Ctrl+K), **per-tool help** (`?`/F1, written for every tool in `BuiltInToolsHelp.cs`),
**Hash dialog** (multi-hash any file, logged to custody), **crash bundle** handler.

## 7. Cross-cutting behaviours worth knowing

- **Evidence opening.** `EvidenceOpener.Open(path)` returns a seekable `Stream` over the
  *media* for E01 (multi-segment), AFF4, VHD, VHDX or raw - detected by magic, not extension,
  so a renamed container still opens as a disk. Everything byte-oriented consumes that.
- **Truncation is never silent.** Parsers cap rows (5k-100k); `IsTruncated` drives a banner
  and the status line, and the custody entry records it.
- **Custody logging.** `ActiveCaseContext.LogAsync(CustodyAction.X, details)` from anywhere;
  no-op without an open case; never throws.
- **Export.** `TabularExporter` (CSV/JSON from any row objects, formula-injection guard);
  `TimelineExporter` (Timesketch JSONL/CSV, bodyfile).
- **ATT&CK.** `MitreTagger.Tag(source, summary)` is applied by `SuperTimeline.Add` whenever
  a caller supplies no tags; filter by id prefix; `Describe(id)` for names.
- **Hostile input.** `EwfReader` bounds every length/count/offset, requires forward progress
  in the section chain, caps decompression; `HexSearch` and `FeatureExtractor` regexes carry
  match timeouts; `EncryptedBundle` counts real extracted bytes and guards zip-slip; XML
  readers disable DTDs.
- **No telemetry, and no network calls Cinder makes by itself.** The only outbound requests are ones the examiner starts: "Check for updates" (GitHub releases), a VirusTotal lookup, an RFC 3161 time-stamp when one is configured, and the AI assistant's endpoint.

## 8. Tests and CI

`tests/`: `Cinder.Core.Tests` (custody, cases, hashing, signatures, search, DOCX, plugin
loader, `ExecutableResolver`, `EncryptedBundle`, `TabularExporter`, `TimelineExporter`,
`MitreTagger`, `FeatureExtractor`), `Cinder.Imaging.Tests` (synthetic EWF containers -
round-trip, verification pass/fail/unverifiable, damage, every hostile-input case),
`Cinder.Carving.Tests` (window boundaries, duplicates, non-seekable sources, slack regions),
`Cinder.Hex.Tests` (termination, boundary spanning, vanished files, short reads), `Cinder.Native.Tests`.
About 2,100 tests across nine projects (`Cinder.App.Tests`, `Cinder.Libs.Tests`,
`Cinder.Sidecar.Tests` and `Cinder.Ui.Tests` added; the Hex and Ui tests drive the controls
headlessly); `dotnet test` exits 0 on Windows and Linux. The Python workers have their own suite
(`parsers/tests`, 203 tests). `DiscUtilsWalkerTests` walks a
checked-in NTFS image (`tests/fixtures/`, generated by `tools/ntfs-fixture-gen`);
`BookmarkStoreTests` includes a v1 → v2 schema migration; `IocListTests` covers
classification. Added since: `CustodySignerTests` (rewrite-and-rechain attack detected),
`Rfc3161TimestamperTests` (BouncyCastle TSA on a loopback listener; nonce mismatch and grafted
token rejected), `OAuthPkceHelperTests` (live listener), `UsnJournalTests`, `NtfsLogFileTests`
(synthetic log with fixups, multi-page record, stale slack, torn page), `EwfWriterTests`
(round trip, multi-segment, every Adler-32), `Aff4Tests` (round trip, pyaff4-style container,
snappy/LZ4 reference vectors, VHD/VHDX read back through DiscUtils),
`EvidenceOpenerHardeningTests` (renamed virtual disks, scrambled bevy, hostile geometry and
turtle), `InProcessImagerTests` (byte-exact, bad sectors zero-filled and listed).
Independent readers checked Cinder's writer output: libewf (pyewf 20240506) for E01, pyaff4
0.34 for AFF4 - hashes and metadata round-trip in both.

CI (`.github/workflows/ci.yml`): build + test on Windows and Linux with job timeouts,
`dotnet format` gate, dependency-audit gate, Python lint, types and tests, packaging checks, and a
start of the published Linux programs. Release (`release.yml`) refuses to
publish unless the suite passes on both platforms; Windows binary is currently unsigned
(SignPath pending). Every file carries signed build provenance. Dependabot covers NuGet, pip and Actions.

## 9. Known gaps (the honest list)

1. **Parser parity is unverified for the Windows-artifact parsers.** None is diffed against a
   reference tool; needs the CFReDS/tsk corpora. README marks Phase 4 "shipped, unverified".
   The filesystem walker is the exception - it has a real NTFS fixture image.
2. **Most parsing still lives in view-models.** The files under
   `src/Cinder.App/ViewModels/Tools/` hold the real parsers; the
   `Cinder.Artifacts.*` projects are thin. The filesystem walker has been moved down to
   `Cinder.Filesystems`; the same move for registry/EVTX/etc. is what would make them testable.
3. **Custody attestations need a configured TSA to bind time**; without one the examiner's
   own key is the only anchor, and publishing the export out of their reach is a process step.
4. **Deleted-file recovery is names only**; contents via the carver.
5. **AFF4 read support covers disk images**, not logical (file-per-object) containers; encrypted
   AFF4 is not supported.
6. **IOC matching is folder-scoped**, not against the Lucene index or an open case's parsed
   grids; hash indicators require exact digests.
7. RAM capture and cloud pull are not functional and are not listed in the app (the code is in the tree); VirusTotal needs your own API key.
8. Windows binary unsigned (SignPath pending). Actions are SHA-pinned; releases carry a
   CycloneDX SBOM.
9. Linux: the suite passes under WSL Ubuntu; settings 0600, executable resolution, snapshot
   enumeration and the NTFS read path were probed there. Loop mounts (`losetup`/`mount`) need
   root and a real device and remain unexercised.

## 10. Conventions when adding to Cinder

- New grid tool: subclass `SidecarToolViewModel`, override `LoadAsync`, add rows via
  `AddRows(rows, budget)`; register in `WorkspaceViewModel`; write its `HelpMarkdown` in
  `BuiltInToolsHelp.cs`. Export, truncation banner and custody logging come for free.
- Anything that spawns a process: `ExecutableResolver.ResolveRequired(name)` first.
- Anything evidential (mount, verify, export, parse): `ActiveCaseContext.LogAsync(...)`.
- Anything parsing attacker-controlled bytes: bound every length/count/offset, add a
  timeout to every regex, and write a hostile-input test that would hang or OOM the old code.
- Test names are prose (`Verify_rejects_a_container_whose_recorded_hash_is_wrong`); the
  async-suffix rule is off under `tests/`.
- `dotnet format --verify-no-changes --severity warn` must pass; Release build is
  warnings-as-errors.

## 11. State of `main`

Everything above is merged. In order: PR #1 (correctness + evidence-integrity pass, audit
fixes, export/ATT&CK/presets/deleted entries), #25 (raw imager, E01 → raw, `$UsnJrnl`,
custody attestations, Bookmarks tool, OAuth `state`, SHA-pinned Actions, SBOM), #26 (EWF
writer, raw → E01, RFC 3161 timestamps), #27 (`$LogFile`, AFF4 reader/writer, VHD/VHDX
output, any ↔ any conversion), #28 (post-audit hardening, Verify on virtual disks,
`EvidenceOpener` by magic, `$LogFile` in the timeline), and the 0.3.0 review pass (see the
CHANGELOG). What remains is external: SignPath code-signing, and a signed kernel driver for the
write-blocker and RAM capture.

## 12. UI surface

Redesigned on `redesign/hex-shell` to a dense, dark-first desktop shell. Everything below is
how the app looks and behaves after that branch.

**Shell.** A custom 40 px title bar (`ExtendClientAreaToDecorationsHint`) carries the brand,
a case crumb (menu flyout: switch, open, close), the evidence crumb, the write-block state, a
Pre-alpha badge and the command search button. A warn-tinted banner appears when no case is
open. The body is a `232 | 4 | * | 4 | 300` grid: rail, splitter, tool, splitter, inspector.
The rail has a filter box (`/` focuses it, Enter opens the first match, Esc clears),
collapsible groups with counts, pinned tools, maturity badges (`partial`, `external`, `shell`, `subset`)
on tools that are not complete, and a pinned Settings entry. `Ctrl+B` and `Ctrl+Alt+B`
collapse the rail and inspector; the widths you drag them to are remembered. Window
position, size, maximised state and pane widths persist in
`%LOCALAPPDATA%\Cinder\window.json` (`WindowLayoutStore`), separate from `settings.json`
because the Settings page rewrites that record wholesale. The 26 px status bar shows the
last event, the hex caret and selection, the byte-class legend, and the three shortcuts
worth knowing (F1, Ctrl+K, Ctrl+B).

**Hex Viewer** (`Cinder.Hex.HexViewer` + `HexMinimap`, `HexView.axaml`,
`HexInspectorView.axaml`). File tabs (de-duplicated by full path). Toolbar: format chip
(warns when the extension disagrees with the magic), size chip, whole-file SHA-256 (runs in
the background automatically up to 2 GiB, a button above that), inline find with
ASCII / UTF-16 / Hex / Regex modes and an *n of m* count (`Ctrl+F`, `F3`, `Shift+F3`, Esc),
Go to (`Ctrl+G`), ASCII / UTF-16LE text column, bookmark (`Ctrl+D`), Open in Strings, help.
The grid colours bytes by class (printable, whitespace, control, high, null), leaves an
8-byte gap, draws sector rules every 512 bytes on files ≥ 64 KiB, and widens the offset
column to 16 digits above 4 GiB. The minimap is a Shannon-entropy strip sampled 4 KiB per
band off the UI thread; ≥ 7.2 bits is drawn in the "high" hue, zeros are empty, and it is
a scrollbar you can click and drag. The inspector shows the caret byte (hex / dec / char /
binary), the selection with copy-as-hex and copy-as-text, a LE / BE data inspector (int8 -
uint64, float32 / 64, GUID, Unix, FILETIME, DOS, WebKit, HFS+, OLE) with `future` /
`unlikely` plausibility notes, and the bookmark list. Both controls resolve their brushes
from the theme tokens and repaint on theme change, so light mode is readable.

**Grid tools** (`SidecarToolViewModel`, `SidecarRunnerView.axaml`). One generic view:
toolbar (evidence chip, Change…, run again, filter, Bookmark flyout with a note, Export
menu), truncation and error banners, an empty state with the tool's icon, a `DataGrid` whose
columns are generated from the first row's runtime type (`c:AutoColumns.FromFirstItem`;
numbers, dates, hashes, offsets and paths get the mono face), and a footer row count.
Picking a file or dropping one runs the parser immediately.

**Everything else.** The command palette (`Ctrl+K`) ranks by prefix, word start, substring
and subsequence, lists recents first on an empty query, shows shortcuts, and is keyboard-
driven. Home lists New / Open case, Open evidence, recent cases and evidence, and shows the open
case with the next steps for it. The job forms (Imager, Verify, Convert, Mount, VirusTotal)
share one two-column task page (`TaskPage`): inputs and one accent action on the left;
numbered "what happens" steps, then progress and the result, on the right. Settings is a
page with a Save / Discard bar, not a dialog. Timeline and IOC
match have their own toolbars over the same grid pattern. Icons are stroke geometries drawn
by `CinderIcon` (`Controls/Icons.cs`); there are no emoji.

**Tokens and styles.** `Cinder.Tokens.axaml` holds the dark and light palettes (surfaces
`#0A0B0E` → `#1F232B`, text `#E7E9EE` / `#9AA2AE` / `#5F6672`, accent `#FF7A1B`, byte
classes, warn / danger, the type scale, the mono stack). `Cinder.FluentOverrides.axaml`
re-points FluentAvalonia's WinUI palette at those tokens so stock controls match.
`Cinder.Styles.axaml` is the class vocabulary: `Button.tb / .ghost / .icon / .accent / .seg
/ .rail`, `Border.tab / .chip / .badge / .kbd / .field`, `TextBlock.section / .mono / .muted
/ .dim`, `TextBox.bare`, plus the DataGrid, scrollbar and focus-ring templates.

**Dev harness.** `Cinder.exe --shot out.png [--tool id] [--open file] [--caret 0x..]
[--select a:b] [--size WxH] [--light] [--case] [--filter text] [--no-rail] [--diag]` renders
the window off-screen to a PNG using a temporary recents file and without touching
`window.json`. It exists so a redesign can be checked without clicking through the app.
