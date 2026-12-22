# LIMITATIONS

Things that exist as code in this repo but **do not work end-to-end without external work
that cannot happen inside an AI coding session**. Each entry has a stable anchor so other docs
can link to it.

---

## <a id="write-blocker-windows"></a> Windows software write-blocker

- **Where:** [`drivers/cinder-wb-windows/`](drivers/cinder-wb-windows/)
- **State:** C / WDK source written; produces no `.sys` from a normal `dotnet build`.
- **Blockers:**
  - Microsoft Windows Driver Kit (WDK 10+) installed on a Windows build agent
  - Code-signing certificate (EV) cross-signed by a Microsoft-trusted CA
  - Microsoft attestation signing portal account (free) OR full WHQL submission ($$ + time)
  - HVCI compatibility audit
- **Workaround until then:** `WindowsWriteBlocker.TryEngage()` returns `false`. UI prompts the
  user to use a hardware write-blocker (Tableau, WiebeTech) instead — Cinder detects those by
  vendor/product ID and badges the status bar accordingly.

## <a id="ram-acquisition-windows"></a> Windows RAM acquisition driver

- **Where:** [`drivers/cinder-ram-windows/`](drivers/cinder-ram-windows/)
- **State:** README-only (interface, layout, build plan).
- **Blockers:** identical to the write-blocker — WDK + signing infra.
- **Workaround:** Cinder shells out to `winpmem.exe` (Velocidex) when present on PATH. If
  it isn't, the imager UI surfaces an actionable error pointing users at the winpmem download.

## <a id="ram-acquisition-linux"></a> Linux RAM acquisition

- **Where:** [`drivers/cinder-ram-linux/`](drivers/cinder-ram-linux/)
- **State:** README-only. Cinder does NOT author its own kernel module — uses LiME upstream.
- **Blockers:**
  - Pre-built LiME `.ko` for the user's kernel (kernel modules are not portable across versions)
- **Workaround:** Cinder detects `uname -r`, looks for `lime-<kver>.ko` next to the binary,
  prompts the user to build LiME if absent. CI step in `release.yml` should pre-build for
  popular kernels (Ubuntu LTS, Debian stable, Arch -lts).

## <a id="windows-e01-mount"></a> Windows E01 image mounting

- **Where:** [`Cinder.Imaging.WindowsImageMounter`](src/Cinder.Imaging/IImageMounter.cs)
- **State:** VHD/VHDX/ISO mounting works via `Mount-DiskImage`. E01 / AFF4 throw
  `NotSupportedException`.
- **Blockers:** Microsoft Windows ships no native E01 mounter. Options:
  1. Wrap [Arsenal Image Mounter](https://arsenalrecon.com/products/arsenal-image-mounter)
     CLI when installed — license is friendly to wrappers but requires the user-mode binary
  2. Build a userland virtual-disk shim using the libewf Windows DLL + a custom storage
     port (significant project of its own; not started)
- **Workaround:** the imager UI prompts the user to install Arsenal Image Mounter the first
  time they try to mount an E01 on Windows.

## <a id="tantivy-ffi"></a> Tantivy FFI

- **Where:** [`Cinder.Search`](src/Cinder.Search/)
- **State:** Cinder uses Lucene.NET 4.8.0-beta instead of Tantivy. Per `docs/plan.md` §13.3,
  the choice was open; this session locked it to Lucene.NET because Tantivy would have required:
  - A separate Rust crate authored from scratch
  - cdylib builds for win-x64 and linux-x64 shipped as NuGet runtime assets
  - A `cbindgen`-generated C header and matching C# P/Invoke layer
  - Roughly equivalent feature surface but in roughly one more engineer-month
- **Re-visit:** if benchmarks show Lucene.NET indexing falls behind on 1M+ artifact cases.

## <a id="cloud-oauth-clients"></a> Cloud connectors require user-supplied OAuth client_ids

- **Where:** [`Cinder.Cloud.GoogleDriveConnector`](src/Cinder.Cloud/GoogleDriveConnector.cs),
  [`OneDriveConnector`](src/Cinder.Cloud/OneDriveConnector.cs),
  [`DropboxConnector`](src/Cinder.Cloud/DropboxConnector.cs)
- **State:** code is complete; cloud connectors are an **opt-in advanced feature**.
- **Why "user supplies their own":** Cinder is 100% public + buildable + redistributable, so the
  project ships **no** baked-in OAuth client_ids. PKCE makes client_ids public-by-design (they're
  not secrets — that's the whole point of PKCE), but registering one ties a personal Google /
  Microsoft / Dropbox account to the OSS project, including its ToS, quotas, and ban risk. Cinder
  declines that obligation.
- **What the user does:** the ten-minute per-provider walkthrough lives in
  [docs/cloud-setup.md](docs/cloud-setup.md). Paste the resulting public client_ids into Settings
  → Cloud (or directly into `%LOCALAPPDATA%\Cinder\settings.json`); no client secrets are ever
  involved. The Settings → Cloud UI itself is Phase 8.2 — until then, edit the JSON directly per
  the guide.

## <a id="parser-libraries"></a> Python parser libraries

The sidecars under [`parsers/`](parsers/) wrap real libraries. Cinder ships no library code
itself for filesystems, registries, EVTX, mobile backups, or memory dumps. The bundled
installer (planned for `release.yml`) creates a per-user venv with these installed:

| Sidecar | Required pip packages |
|---|---|
| `parsers/imager` | `libewf-python`, optionally `pyaff4` |
| `parsers/filesystem` | `pytsk3`, `libewf-python` |
| `parsers/windows` | `regipy`, `python-evtx`, `pylnk3`, `libesedb-python` |
| `parsers/linux` | (none — pure-Python; `journalctl` binary on PATH for systemd journals) |
| `parsers/memory` | `volatility3` |
| `parsers/network` | `dpkt`, `scapy` |
| `parsers/mobile` | `iphone-backup-decrypt` (iOS), no extra deps for Android |

Until the bundled venv ships, users see a clean `RuntimeError` when triggering a sidecar that
needs a missing lib. The C# layer translates these to actionable UI prompts.

## <a id="parser-validation"></a> Parser validation against fixtures

`docs/plan.md` §10 requires every parser to have a parity test against a reference tool. None
of those tests exist yet because the fixture corpora (NIST CFReDS, Brian Carrier tsk suite,
AboutDFIR images) are gigabytes of binary data not in the repo.

This means **Cinder's parsers compile and run, but their correctness against real evidence is
unverified**. Treat results from a parser-driven Phase 4–7 view as preliminary until the
fixture-vs-reference diff is in CI.

## <a id="docx-pdfa"></a> PDF/A export

- **Where:** [`Cinder.Reports.ReportExporter`](src/Cinder.Reports/ReportExporter.cs)
- **State:** PDF renders in-process via QuestPDF. DOCX ships for real through
  [`DocxReportWriter`](src/Cinder.Reports/DocxReportWriter.cs) on DocumentFormat.OpenXml —
  covered by `DocxReportWriterTests`.
- **Now:** the PDF export writes PDF/A-2b through QuestPDF (XMP `pdfaid` and output
  intent present) and fails rather than falling back to a converter that cannot. It has
  not been run through an independent validator such as veraPDF.

## AFF4

Read support covers physical disk images as pyaff4, libaff4 and Evimetry write them: `Image →
Map → ImageStream` chains with zlib / snappy / LZ4 / stored chunks in either index layout.
Logical containers (one object per file), encrypted volumes and striped multi-volume sets are
not read. The writer produces v1.0 containers with a single map range; unreadable sectors are
zero-filled in the stream and listed in the `.log.json` rather than as a separate map target.

## <a id="custody-anchor"></a> Chain-of-custody log has no external anchor

- **Where:** [`Cinder.Core.Custody.CustodyLog`](src/Cinder.Core/Custody/CustodyLog.cs)
- **State:** Works as designed — every entry is SHA-256-chained to its predecessor and
  `VerifyAsync` recomputes the chain, catching edited, deleted, reordered and spliced entries.
- **The gap:** the hash is unkeyed and the chain lives in the same SQLite file as the entries
  it protects. Anyone who can write the case database can recompute the chain from genesis and
  produce a log that verifies clean. That makes it tamper-**evident** against modification of
  an existing log, not tamper-proof against a deliberate rewrite.
- **Now:** the Custody tool signs the chain tip with an examiner key (`CustodySigner`,
  ECDSA P-256) and stores the attestation in the case file. A rewrite of the entries up to the
  signed one no longer matches the attestation, even though the chain re-verifies. With a
  Time-Stamp Authority configured the attestation is also RFC 3161 countersigned, so the
  examiner cannot backdate it either.
- **What the case file alone still cannot show:** entries cut from the end, or a signature
  taken out together with everything after it. The computer that signed notices both, because it
  keeps its own list of what it signed (`signed-tips.jsonl`, beside the key). Any other computer
  notices only when given an attestation that was exported and kept elsewhere: "Compare with a
  signature…" in the Custody tool, or `cinder custody verify --attestation <file>`. Entries made
  after the last signature are vouched for by nothing.
- **What remains is a process step:** sign at milestones, export the attestation and put it out of
  the examiner's reach. Full reasoning in [SECURITY.md](SECURITY.md).

## <a id="review-gaps"></a> Known gaps left by the full review pass

Things the review found and did not fix, or fixed without being able to exercise them on the
real thing:

- **`$LogFile`.** The corrected restart-area layout is tested against a synthetic log built
  from the documented format, not against a real `$LogFile`.
- **Carver.** Format probes (including the GIF block walk and the PDF `%%EOF` chain) were
  written from specifications and tested on synthetic objects, not on a corpus of real files.
  A PDF whose later `startxref` is wrong is carved to its last verifiable revision.
- **Imaging on real devices.** The unbuffered device path, the Linux write blocker, the Linux
  loop mounter (its per-file-system read-only options, btrfs in particular) and
  `Mount-DiskImage` were exercised through fakes, not hardware or a real kernel. On Linux a
  whole-disk image with a partition table cannot be mounted (partitions are not attached).
- **Volatility.** The Memory tool's process handling (probe, cancel, the `volatility3.cli`
  entry point) is untested: Volatility was not installed where this was written.
- **SRUM.** Column names for the application table were corrected from knowledge of the
  schema; no `SRUDB.dat` was available to confirm them.
- **Linux and macOS.** The fatal-error dialog, the "needs Windows" messages for SRUM and
  compressed Prefetch, and plugin signature display were not run on those systems. The
  whole test suite does run on Linux in CI.
- **Plugins.** Native-library loading through the new trust gate is untested. Signatures are
  informational; revocation is not checked online.
- **Python sidecar.** It still has no caller in the desktop app. Its E01 writer uses libewf
  calls that could not be checked without the library, and compressed (MAM) Prefetch is
  reported but not decoded there. The sidecar imager does not honour the new
  "do not overwrite" flag.
- **Update check.** The "Check for updates" command was tested against a fake server, not
  the live GitHub API.
- **Cloud pull and RAM capture** remain non-functional. They are no longer listed in the
  app; `CloudPullTool` and `RamCaptureTool` are still in the tree and are registered again
  by adding them back to the Acquire section in `WorkspaceViewModel`.

## <a id="trademark-domains"></a> Trademark and domains

Per plan §13.8 — file USPTO trademark on "Cinder" + Cinder logo before v0.1.0. Per §13.9 —
secure `cinder.dev` and `cinderforensics.com`. Both are out-of-scope for code automation.

## <a id="signpath-account"></a> SignPath.io account

The plan repeatedly references SignPath.io for OSS Windows code signing. The OSS tier is
free but requires a manual application and approval from SignPath. Until that's set up, no
Windows artifact (App, Reader, drivers) is signed.
