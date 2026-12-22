# Security policy

## Reporting a vulnerability

**Do not open a public GitHub issue for security vulnerabilities.**

Use [GitHub Security Advisories](https://github.com/AffluentMods/cinder/security/advisories/new) to report privately. This goes to maintainers only and supports a coordinated disclosure timeline.

Alternatively, email **security@cinder.dev** with PGP encryption (key on the website).

## What to include

- Description of the vulnerability
- Steps to reproduce
- Affected versions
- Potential impact (data exposure, code execution, evidence integrity, etc.)
- Suggested mitigation if you have one

## Disclosure timeline

- **Acknowledgment**: within 72 hours
- **Initial assessment**: within 7 days
- **Patch development**: timeline communicated based on severity
- **Public disclosure**: 90 days after report, or earlier if a patch ships sooner

We coordinate disclosure with reporters and credit them in the CHANGELOG and security advisory unless they request anonymity.

## Scope

In scope:
- The Cinder application binaries
- The Cinder.* C# libraries
- Python sidecar workers in `parsers/`
- The Windows kernel write-blocker driver
- GitHub Actions CI/CD configuration
- Build/release pipeline integrity

Out of scope:
- Vulnerabilities in upstream dependencies (report those upstream; we will update once patched)
- Vulnerabilities in third-party AI providers (Ollama, OpenAI, etc.)
- Social engineering of maintainers
- Denial of service via resource exhaustion on intentionally malformed evidence (forensic tools must handle untrusted input by definition; we'll fix crashes but won't treat them as security issues unless they enable code execution)

## Bug bounty

Cinder is a free OSS project with no funding for bounties. Reporters are credited in the CHANGELOG, the GitHub Security Advisory, and a Hall of Fame on the website. We're sorry we can't pay you — and very grateful you reported.

## Threat model

Cinder reads evidence created or controlled by an attacker (disk images, registry hives, EVTX,
malware samples) and parses it on a workstation that may be running with elevated privileges.
The threat actors we defend against:

- **Malicious evidence files.** An examiner opens a `*.E01` / `*.evtx` / `*.docx` / `*.lnk` that
  was crafted to exploit a parser. Cinder treats every byte of evidence as untrusted.
- **Malicious case bundles.** A `*.cinder` or encrypted bundle sent between examiners is
  attacker-controlled. We defend against zip-slip, decompression bombs, and tampered chain
  hashes.
- **Malicious plugins.** A `.dll` or `.py` dropped into the user's plugin folder by malware
  must not auto-load on next launch.
- **Memory-resident secrets.** AES keys, PBKDF2 outputs, and decrypted bundle plaintext are
  zeroed from process memory as soon as their useful lifetime ends.

We do **not** defend against:

- A privileged-local-user attacker who has already compromised the box. They can replace
  Cinder.exe itself.
- An examiner who deliberately writes malicious tooling and shares it with peers. Code-signing
  on Windows raises the bar but is not a complete defense.

## What v0.1.0 hardened against (security pass landed May 2026)

The first public release was preceded by a security audit. The fixes that landed in code:

- **Command injection.** Every `Process.Start` call site that runs a system tool (`losetup`,
  `mount`, `umount`, `vssadmin`, `blockdev`, `lsblk`, `btrfs`, `lvs`, `zfs`, `powershell.exe`,
  `wkhtmltopdf`, headless Chromium) now uses `ProcessStartInfo.ArgumentList` to pass each
  argument as its own slot. No more string interpolation into command lines.
- **PowerShell single-quote injection.** The Windows VHD/ISO mount path now passes the image
  path via `$args[0]` instead of interpolating into the script body, so a filename containing
  `'` can't break out of the PS quoting.
- **wkhtmltopdf SSRF / local-file-read.** Dropped the `--enable-local-file-access` flag from
  the PDF exporter. Without it, a malicious report template can no longer reach
  `file:///etc/shadow` (or equivalent) via embedded `<iframe>` / `<img>` and bake it into the
  PDF.
- **Plugin loader.** `Cinder.Plugins.PluginLoader` loads nothing unless the user has turned
  plugins on and approved that exact file by SHA-256. Both the switch and the approved hashes
  live in the per-user store (`%LOCALAPPDATA%\Cinder\plugin-trust.json`, `PluginTrustStore`),
  not in the plugin folder: an earlier design kept a `.cinder-trusted` sentinel and a
  `.cinder-plugins.sha256` manifest beside the plugins, which anything able to drop a `.dll`
  there could also forge. Those files are now ignored and are not migrated. Each plugin loads
  in its own `AssemblyLoadContext` from the bytes that were hashed, and every assembly it
  pulls from the plugin folder, managed or native, must itself be an approved hash; a swapped
  dependency fails the load. A native library can only be loaded by path, so approved ones are
  copied to a private folder, checked there, and loaded from the copy. Untrusted files are listed in the Plugins tool with their hash
  and signer, and are approved there one at a time.
- **EncryptedBundle.** Hardened against zip-slip (manual entry walk + destination clamp),
  decompression bombs (8 GB ciphertext / 32 GB extracted caps), and post-decrypt memory
  hygiene (`CryptographicOperations.ZeroMemory` on the derived key, plaintext, and ciphertext
  buffers).
- **Custody log separator injection.** `CustodyLog.AppendAsync` now rejects U+001F (the chain
  hash field separator) and other C0 control characters in `examiner` / `action` / `detailsJson`.
  Closes a theoretical preimage attack against the court-defensible custody chain.
- **Crypto choices.** AES-256-GCM with random 12-byte nonce per encryption; PBKDF2-SHA256 at
  600,000 iterations (OWASP 2024 minimum); cryptographically random salt per encryption.
- **NuGet transitive vulnerability.** Pinned `Tmds.DBus.Protocol 0.21.3` to override
  Avalonia.FreeDesktop's transitively-vulnerable `0.20.0` (GHSA-xrw6-gwf8-vvr9).
- **Dependency audit.** `dotnet list package --vulnerable --include-transitive` reports zero
  vulnerabilities. CI and the release workflow fail when that changes, and CI checks the Python
  lists the same way.

## What the pre-release audit hardened (September 2026)

A second audit ahead of the public release. The findings that produced code changes:

- **Helper binaries were resolved by bare name.** ~20 call sites passed `python.exe`,
  `powershell.exe`, `vssadmin.exe`, `lsblk`, `blockdev`, `zfs` and friends straight to
  `Process.Start`. Windows resolves a bare name against *the directory the running executable
  was loaded from* before the system directory and before PATH. Cinder ships as a portable
  single-file executable that examiners keep alongside their case files, and it processes
  adversary-authored data — so a `python.exe` dropped next to `Cinder.exe` was executed in
  preference to the real interpreter, at whatever privilege Cinder held. The documentation asks
  for Administrator.

  Verified by experiment, not by reading: a probe executable with `cmd.exe` renamed to
  `python.exe` beside it ran the planted binary. (The *current* directory turned out not to be
  searched — safe process search mode is active — so only the application-directory half of the
  documented search order was actually exploitable.) All call sites now go through
  `Cinder.Core.Diagnostics.ExecutableResolver`, which searches the Windows system directory and
  PATH and never the application or working directory. Re-verified with the same probe.

- **The case-bundle extraction cap counted attacker-declared bytes.** `EncryptedBundle` summed
  `ZipArchiveEntry.Length` — the uncompressed size the archive *claims* — against its 32 GB
  ceiling, then extracted without bound. A crafted bundle could declare a few hundred bytes per
  entry and inflate arbitrarily. Extraction is now a counting copy that aborts on the real byte
  total and deletes the partial file. (Bundles are AES-GCM authenticated, so this needed a
  bundle from someone you accepted one from — which is the normal way bundles move.)

- **settings.json was world-readable on Linux/macOS.** It holds the AI provider API key, and
  the non-Windows encryption fallback derives its key from the machine and user name — so any
  local account that could read the file could also reproduce the key. Two documented-but-weak
  controls cancelling each other out. The file is now created 0600 on Unix; Windows
  `%LOCALAPPDATA%` was already ACL-scoped.

Checked and found already correct: XXE closed on all five `XmlReader` sites; no
`BinaryFormatter` anywhere; the zip-slip guard; `ArgumentList` used throughout with no shell
string interpolation; PowerShell arguments passed via `$args[]`; the absent
`--enable-local-file-access` on the PDF path; the per-user plugin trust store;
PKCE S256; no secrets in the working tree or in git history; zero vulnerable NuGet packages.

Two more findings, the OAuth loopback flow without a `state` parameter and the Dropbox connector
that discarded its PKCE verifier, have been fixed since; see "OAuth loopback flow" below.

## Review of the format and journal work (September 2026, post-audit)

The EWF writer, AFF4 reader / writer, `$LogFile` parser, RFC 3161 client and in-process
imager landed after the pre-release audit. They were reviewed against the same threat model —
evidence files are attacker-controlled bytes; network peers are hostile — with these results:

- **Fixed — `Rfc3161Timestamper` unbounded response buffering** (Medium). Headers-first read,
  1 MiB declared-length ceiling, streamed body under a running cap.
- **Fixed — `Aff4Reader` bevy ceiling** (Low). 2 GiB → 512 MiB; a container can no longer ask
  for a 2 GiB allocation per stream. Chunk indices are 64-bit so a multi-TiB image with small
  chunks cannot wrap into the wrong chunk.
- **Fixed — Verify tool false negatives on VHD / VHDX** (correctness, not security, but a
  false "verification failed" against evidence is a finding in its own right).
- **Reviewed, no change:** `NtfsLogFile` (1 MiB client-data ceiling, continuation bounded by
  page count, attribute walk capped, every payload decoder length-checked, torn pages left
  unfixed rather than guessed); snappy and LZ4 block decoders (every copy bounds-checked
  against both buffers; negative tests for literal and match overruns); `EwfWriter` (no
  untrusted input; metadata sanitised before the tab-separated header); `InProcessImager`
  (devices opened read-only and shared; VHD / VHDX refuse an unknown-length source instead of
  guessing a capacity); `EvidenceOpener` magic detection (fixed-size reads at two offsets, no
  parsing before the reader's own bounds checks).
- **Tested adversarially:** scrambled AFF4 bevy, implausible AFF4 geometry, unterminated turtle,
  torn `$LogFile` page, random bytes as `$LogFile`, hostile snappy / LZ4 streams.

## Known limitations (tracked, fix planned)

These items came out of the audit and are tracked but not yet fixed. We documented them in
the open rather than leaving them implicit.

- **API keys at rest**. Settings.json values containing `apiKey` / `ApiKey` / `api_key`
  are now encrypted before write and decrypted on load. On Windows we use DPAPI
  (`CurrentUser` scope) — only the same user on the same machine can decrypt. On Linux /
  macOS we fall back to an AES-GCM scheme with the key derived from
  `MachineName + UserName + "cinder.v1"`; that's obfuscation rather than real protection
  (anyone with read access to your home directory and machine ID can decrypt). True
  libsecret / KeyChain integration on Linux / macOS remains tracked.
- **Passphrases are passed as `string`.** Garbage-collected, immutable, not zeroable. Argon2id
  + `SecureString` / `byte[]` adapters are tracked for the Phase 8 case-management deepening.
- **Plugin signatures are informational.** On Windows the signer shown beside a plugin is
  verified with `WinVerifyTrust` (the signature must cover the file's current bytes and chain
  to a trusted root; revocation is not checked online). It does not gate loading: the
  per-user SHA-256 approval does. There is no signature check on Linux or macOS.
- **Plugins run in the host process.** Each plugin gets its own `AssemblyLoadContext`, which
  controls what it can load, not what it can do: a trusted plugin has the same access to the
  machine and the evidence as Cinder. Process isolation is not implemented.
- **Python scripts are not sandboxed.** The scripting host runs scripts with the examiner's
  full rights (file system, network, process launch). Run only scripts you trust.
- **Native libraries of the Windows programs are unpacked to the temp folder.** `Cinder.exe` and
  `cinder-cli.exe` are single files. At the first start .NET writes their native libraries to
  `%TEMP%\.net`, and later starts load what is there without checking it. A program running as
  the same user can replace those files, and an elevated Cinder would then load them with
  administrator rights. Before running Cinder as administrator on a computer where that matters,
  set `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to a folder only administrators can write to. The Linux
  packages are not affected: their libraries are installed beside the program.
- **No disk capabilities on Linux.** Reading a physical disk needs `sudo cinder`. Packages up to
  0.2.2 and the release notes suggested `setcap cap_sys_rawio,cap_sys_admin+ep`, which lets every
  user of the computer read and write its disks through Cinder. To undo it:
  `sudo setcap -r "$(readlink -f "$(command -v cinder)")"`.
- **Self-update.** Not implemented. Users are responsible for downloading new releases and
  verifying SHA-256 against `SHA256SUMS.txt` in the GitHub Release. From 0.3.0 on,
  `gh attestation verify FILE --repo AffluentMods/cinder` also shows that a file was built by this
  repository's release workflow.
- **OAuth loopback flow**: fixed. Every connector issues a `state` nonce, and
  `AwaitRedirectCodeAsync` requires it back (constant-time compare). A request without it is
  refused and does not end the sign-in. The listener surfaces provider `error` responses and
  refuses to bind anything but a loopback prefix. The Dropbox connector keeps its PKCE verifier
  and asks for its own scope. Covered by `OAuthPkceHelperTests` against a live
  loopback listener. The connectors' end-to-end token exchange is still unfinished
  (Phase 10.1).

## What the chain-of-custody log does and does not prove

This deserves to be stated plainly, because the phrase "hash-chained custody log" invites a
stronger reading than the implementation supports.

`Cinder.Core.Custody.CustodyLog` chains each entry to its predecessor with
SHA-256 over the case id, the previous hash and every field of the entry, and `VerifyAsync`
recomputes the whole chain. (Entries written before schema v5 leave the case id out. They still
verify, and one of them after a newer entry is reported.) That reliably detects **accidental**
corruption and **naive** tampering: editing one row's text, deleting a row from the middle,
reordering rows, or splicing a row in all break the chain and are reported, and so is a log with
no entries at all.

It does **not** notice entries cut from the **end**: what is left is a shorter chain with nothing
wrong in it.

It does **not** resist a deliberate rewrite. The hash is unkeyed and every entry — including
every stored hash — lives in the same SQLite file as the data it protects. Anyone who can write
that file can recompute the entire chain from the genesis entry forward and produce a log that
verifies cleanly. There is no secret an attacker lacks and no external anchor to check against.

So the correct claim is **tamper-evident against modification of an existing log**, not
tamper-proof, and not "court-defensible" on its own. Its evidentiary value comes from the same
place it does for any examiner's notes: the surrounding process — who held the file, on what
media, under what access controls.

### Attestations — the anchor (shipped)

`CustodySigner` signs the chain's tip — `(case_id, sequence, entry_hash, signed_utc)` — with an
ECDSA P-256 key generated in the examiner's own profile
(`<LocalAppData>/Cinder/examiner-signing-key.p8`, mode 0600 on Unix). The attestation, public
key included, is stored in the case file (`custody_attestations`) and can be exported as a
self-contained JSON document. Signing is itself an entry in the log, and is noted on the signing
computer (`signed-tips.jsonl`, beside the key).

What that changes: a rewrite of the log after signing re-hashes the chain consistently, and
`VerifyAsync` on the chain says "intact" — but the entry at the attested sequence no longer
carries the attested hash, and re-signing needs the private key. So the guarantee becomes:
**nobody who lacks the examiner's key can alter the log up to the attested point and still show
a valid attestation for it.** `CustodySignerTests` demonstrates exactly this: full rewrite, chain
re-verifies, attestation fails.

Someone with write access can still **remove** the attestation, along with every entry from the
signed one on, and the file alone will not show it. Two places do: the computer that signed, from
its own record, and any computer given the exported attestation (`--attestation` on the command
line, "Compare with a signature…" in the app). Every check says how far the log is signed and that
entries after that point are not covered.

What it still does not do on its own: protect against the examiner themself, whose key it
is. Two things close that, one in code and one in process:

- **RFC 3161 trusted timestamps** (`Rfc3161Timestamper`). With a Time-Stamp Authority
  configured, signing also sends the SHA-256 of the attestation signature to the TSA and
  stores its countersigned token (DER, self-contained) beside the attestation. The examiner
  can still sign a rewritten log, but cannot make the new attestation look older than it is —
  the time comes from the TSA's clock and signature. Verification checks the token's imprint
  against the signature and the token's CMS signature under the certificate it carries; whether
  that certificate chains to a root the machine trusts is reported separately, because many
  TSAs run roots that are not in system stores. `Rfc3161TimestamperTests` runs the exchange
  against a BouncyCastle TSA rather than a mock, and includes grafting a token onto a different
  signature (rejected).
- **Publishing the export** somewhere the examiner cannot edit — a supervisor's inbox, a
  ticket, a WORM share — which remains a process step, not code.

Present a Cinder custody log with attestations as: a self-checking activity record whose
state at each attested point is signed by the examiner's key. Without attestations, present
it as a self-checking record only.

If you find anything that isn't listed here, report it through GitHub Security Advisories.
