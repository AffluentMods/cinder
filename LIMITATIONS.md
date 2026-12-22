# LIMITATIONS

Things that exist as code in this repo but **do not work end-to-end without external work
that cannot be done in this repository**. Each entry has a stable anchor so other docs
can link to it.

---

## <a id="write-blocker-windows"></a> Windows software write-blocker

- **Where:** [`drivers/cinder-wb-windows/`](drivers/cinder-wb-windows/)
- **State:** driver source only. It was type-checked, never built with the Windows Driver Kit,
  signed, loaded or run. Nothing in Cinder uses it: `WindowsWriteBlocker.TryEngage()` always
  returns `false`, and the app does not call it.
- **Blockers:** the Windows Driver Kit, an INF and project file, an EV code-signing certificate,
  Microsoft attestation signing or WHQL, a memory-integrity (HVCI) audit, and tests on a
  virtual machine.
- **Until then:** use a hardware write-blocker. **Cinder does not detect one.** The drive picker
  of the Disk imager shows whether Windows reports a drive as read-only, and the acquisition log
  records it. A write-blocker causes that, and so do other things: it is not proof of one.

## <a id="write-blocker-linux"></a> Linux software write-blocker

- **Where:** [`Cinder.Imaging.LinuxWriteBlocker`](src/Cinder.Imaging/WriteBlocker.cs)
- **State:** sets the kernel's read-only flag on disks and partitions and restores it. No screen
  or command uses it yet, and it was tested against a stand-in for the kernel only. The flag
  stops ordinary writes; it does not stop raw SCSI commands from a program running as root.

## <a id="ram-acquisition-windows"></a> <a id="ram-acquisition-linux"></a> RAM acquisition

- **Where:** [`drivers/cinder-ram-windows/`](drivers/cinder-ram-windows/),
  [`drivers/cinder-ram-linux/`](drivers/cinder-ram-linux/)
- **State:** two plans, no code. Cinder does not capture memory and does not run WinPmem or
  LiME, whether or not they are installed.
- **What to do:** capture with WinPmem (Windows) or LiME (Linux) and open the dump in the Memory
  tool.

## <a id="windows-e01-mount"></a> Mounting images

- **Where:** [`Cinder.Imaging.WindowsImageMounter`, `LinuxLoopMounter`](src/Cinder.Imaging/IImageMounter.cs)
- **State:** Windows attaches VHD, VHDX and ISO. Linux attaches raw images that hold a single
  file system; the partitions of a whole-disk image are not attached. Both need Administrator or
  root. macOS cannot mount.
- **E01 and AFF4** cannot be mounted anywhere. Cinder does not look for or use Arsenal Image
  Mounter. Convert to VHDX or raw first, or read the image with the Filesystem tool.
- Cinder detaches only what it attached itself since it was started. An image that is still
  attached when Cinder closes has to be detached with the system's own tools.

## <a id="tantivy-ffi"></a> Tantivy FFI

- **Where:** [`Cinder.Search`](src/Cinder.Search/)
- **State:** Cinder uses Lucene.NET 4.8.0-beta instead of Tantivy. Per `docs/plan.md` §13.3,
  the choice was open; it was settled on Lucene.NET because Tantivy would have required:
  - A separate Rust crate authored from scratch
  - cdylib builds for win-x64 and linux-x64 shipped as NuGet runtime assets
  - A `cbindgen`-generated C header and matching C# P/Invoke layer
  - Roughly equivalent feature surface but in roughly one more engineer-month
- **Re-visit:** if benchmarks show Lucene.NET indexing falls behind on 1M+ artifact cases.

## <a id="cloud-oauth-clients"></a> Cloud connectors require user-supplied OAuth client_ids

- **Where:** [`Cinder.Cloud.GoogleDriveConnector`](src/Cinder.Cloud/GoogleDriveConnector.cs),
  [`OneDriveConnector`](src/Cinder.Cloud/OneDriveConnector.cs),
  [`DropboxConnector`](src/Cinder.Cloud/DropboxConnector.cs)
- **State:** unfinished. The app can build a provider's sign-in link, but cannot complete the
  sign-in or download anything. When finished it is an **opt-in advanced feature**.
- **Why "user supplies their own":** Cinder is 100% public + buildable + redistributable, so the
  project ships **no** baked-in OAuth client_ids. PKCE makes client_ids public-by-design (they're
  not secrets - that's the whole point of PKCE), but registering one ties a personal Google /
  Microsoft / Dropbox account to the OSS project, including its ToS, quotas, and ban risk. Cinder
  declines that obligation.
- **What the user does:** the ten-minute per-provider walkthrough lives in
  [docs/cloud-setup.md](docs/cloud-setup.md). The resulting public client_ids go into
  `%LOCALAPPDATA%\Cinder\settings.json`.

## <a id="parser-libraries"></a> Python parser libraries

The workers under [`parsers/`](parsers/) wrap real libraries. **The app does not use them**: its
tools read evidence in C#, and no release installs them. They are kept and tested as a second
reader to check results against. Two tools start Python of the examiner's own: Memory
(`volatility3`) and Email, for PST and OST files (`libpff-python`).

| Worker | Python packages |
|---|---|
| `parsers/imager` | `libewf-python`, to read E01 only |
| `parsers/filesystem` | `pytsk3`, `libewf-python` |
| `parsers/windows` | `regipy`, `python-evtx`, `pylnk3` |
| `parsers/linux` | none; the `journalctl` program for systemd journals |
| `parsers/memory` | `volatility3` |

[`parsers/requirements.lock`](parsers/requirements.lock) has all of them with exact versions and
hashes. A worker whose library is missing answers with an error that names it.

## <a id="parser-validation"></a> Parser validation against fixtures

`docs/plan.md` §10 requires every parser to have a parity test against a reference tool. None
of those tests exist yet because the fixture corpora (NIST CFReDS, Brian Carrier tsk suite,
AboutDFIR images) are gigabytes of binary data not in the repo.

This means **Cinder's parsers compile and run, but their correctness against real evidence is
unverified**. Treat results from a parser-driven Phase 4-7 view as preliminary until the
fixture-vs-reference diff is in CI.

## <a id="docx-pdfa"></a> PDF/A export

- **Where:** [`Cinder.Reports.ReportExporter`](src/Cinder.Reports/ReportExporter.cs)
- **State:** PDF renders in-process via QuestPDF. DOCX ships for real through
  [`DocxReportWriter`](src/Cinder.Reports/DocxReportWriter.cs) on DocumentFormat.OpenXml -
  covered by `DocxReportWriterTests`.
- **Now:** the PDF export writes PDF/A-2b through QuestPDF (XMP `pdfaid` and output
  intent present) and fails rather than falling back to a converter that cannot. It has
  not been run through an independent validator such as veraPDF.

## <a id="imaging-formats"></a> Image formats

- **AFF4, reading:** physical disk images as pyaff4, libaff4 and Evimetry write them, with zlib,
  Snappy, LZ4 or stored chunks in either index layout. Areas an acquisition marked as unreadable
  or unknown are filled as the standard says and reported. Logical containers (one object per
  file), encrypted volumes and striped sets of several volumes are not read.
- **AFF4, writing:** v1.0 containers with one map range. Unreadable sectors are zeros in the
  stream and are listed in the `.log.json`, not as a separate map target.
- **E01, writing:** the segment size is raised when an image would otherwise need more segments
  than the naming scheme has names. Very large images were tested with sizes and offsets, not
  by writing terabytes.
- **VHD:** images over 2040 GiB are refused, which is the limit Microsoft documents. That limit
  was not tested by attaching such a disk.
- **Ex01, Lx01, L01, VMDK, QCOW and VDI** are recognised and refused. They are not read.

## <a id="imaging-resume"></a> Imaging: continuing and checking

- Only an unfinished **raw** image can be continued. An unfinished E01 or AFF4 can be opened and
  read up to where it stopped, but has to be started again to be completed.
- The check after imaging, and Image verify right after it, may be answered from the memory of
  the operating system instead of from the drive that holds the image. They prove that the
  right data was written. Verify again later, or on another computer, to prove that it can be
  read from that drive.
- Imaging a running system disk gives an image that changed while it was made. Cinder warns and
  does not prevent it.

## <a id="custody-anchor"></a> Chain-of-custody log has no external anchor

- **Where:** [`Cinder.Core.Custody.CustodyLog`](src/Cinder.Core/Custody/CustodyLog.cs)
- **State:** Works as designed - every entry is SHA-256-chained to its predecessor and
  `VerifyAsync` recomputes the chain, catching edited, reordered and spliced entries, and entries deleted
  from the middle. Entries deleted from the end leave a chain that verifies; only an attestation
  that covers them shows it.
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

- **Limits you can meet.** The carver stops at 10,000 results and cannot continue a stopped run.
  File slack is not carved, and neither is the free space of ext volumes that use `meta_bg` or
  `bigalloc`. The `$LogFile` tool works out record numbers for MFT records of 1,024 bytes, the
  usual size. A regular expression in the hex search matches at most 64 KiB. Timesketch exports carry
  microseconds, not the full 100 ns.
- **What the search index leaves out.** Archives are not unpacked. Files over 2 GB are indexed by
  name only. From a document, the first 2,000,000 characters are indexed, and documents are read
  up to 50 MB; from any other file, 32 million characters.
- **Native libraries on Windows.** The single-file programs unpack their native libraries to the
  user's temporary folder when they start. See [SECURITY.md](SECURITY.md).
- **`$LogFile`.** Version 2.0 logs are tested on synthetic logs only. The corrected restart-area layout is tested against a synthetic log built
  from the documented format, not against a real `$LogFile`.
- **Carver.** Format probes (including the GIF block walk and the PDF `%%EOF` chain) were
  written from specifications and tested on synthetic objects, not on a corpus of real files.
  A PDF whose later `startxref` is wrong is carved to its last verifiable revision.
- **Imaging on real devices.** Nothing was run against a real drive: reading a device or a
  volume, the drive picker, the check that an image is not saved on the drive being imaged, the
  Linux write blocker, the Linux loop mounter (its read-only options, btrfs in particular),
  `Mount-DiskImage` and the snapshot lists of both systems were exercised through stand-ins and
  recorded output.
- **Volatility.** The Memory tool's process handling (probe, cancel, the `volatility3.cli`
  entry point) is untested: Volatility was not installed where this was written.
- **SRUM.** Column names for the application table were corrected from knowledge of the
  schema; no `SRUDB.dat` was available to confirm them.
- **Linux and macOS.** The fatal-error dialog, the "needs Windows" messages for SRUM and
  compressed Prefetch, and plugin signature display were not run on those systems. The
  whole test suite does run on Linux in CI.
- **Plugins.** Native-library loading through the new trust gate is untested. Signatures are
  informational; revocation is not checked online.
- **Python sidecar.** It still has no caller in the desktop app. Its imager writes raw images
  only: `libewf-python` cannot write E01 files. Compressed (MAM) Prefetch is reported but not
  decoded there.
- **Update check.** The "Check for updates" command was tested against a fake server, not
  the live GitHub API.
- **Cloud pull and RAM capture** remain non-functional. They are no longer listed in the
  app; `CloudPullTool` and `RamCaptureTool` are still in the tree and are registered again
  by adding them back to the Acquire section in `WorkspaceViewModel`.

## <a id="trademark-domains"></a> Trademark and domains

Per plan §13.8 - file USPTO trademark on "Cinder" + Cinder logo before v0.1.0. Per §13.9 -
secure `cinder.dev` and `cinderforensics.com`. Both are out-of-scope for code automation.

## <a id="signpath-account"></a> SignPath.io account

The plan repeatedly references SignPath.io for OSS Windows code signing. The OSS tier is
free but requires a manual application and approval from SignPath. Until that's set up, no
Windows artifact (App, Reader, drivers) is signed.
