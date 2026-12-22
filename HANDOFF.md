# Handoff

Where the project stands and what is next. Keep it short; replace old text instead of adding to it.

## State (2026-12-22)

- Version 0.3.0 is written in `Directory.Build.props` and in the CHANGELOG. **It is not released.**
- A full review of the code was worked through: evidence integrity, imaging, file systems, tools,
  assistant and MCP, plugins, command line, packaging. The CHANGELOG lists it.
- Releases carry three programs: `Cinder`, `cinder-cli` and `CinderReader`.

## To release

1. CI is green on `main`, and the date of `## [0.3.0]` in the CHANGELOG is right.
2. Push the tag `v0.3.0`. `release.yml` refuses a tag that differs from the version in
   `Directory.Build.props`, runs the tests, builds both platforms and **creates the GitHub release**.
3. Afterwards: `gh attestation verify cinder-windows-x64.zip --repo AffluentMods/cinder`, and start
   the Windows and Linux downloads once.

`.deb`, `.rpm`, AppImage and winget are built by scripts in `packaging/` and not published.

## Decisions

- Avalonia stays on 11.3: 12 is a migration of its own, and `Avalonia.Diagnostics` has no version 12.
- `SkiaSharp.NativeAssets.Linux` is pinned to the same version as SkiaSharp. When they differ, the
  Linux app stops at startup.
- FluentAssertions stays on 7: version 8 has a paid licence for commercial use.
- `Lnk` and `JumpList` are held back: newer versions drop types that Shellbags uses.
- No `setcap` on Linux, no software write-blocker claim, no detection of hardware blockers.
- Case databases hold one case. New custody entries use hash version 2, which covers the case id.

## Not tested

Real drives, real Windows evidence, macOS, hosted AI providers with a real key, a real PST, a live
time-stamp service, screen readers, installing the `.rpm`, and the release workflow itself.

## Open

- SignPath approval, so that the Windows programs can be signed.
- Parsers compared with reference tools ([LIMITATIONS.md](LIMITATIONS.md#parser-validation)).
- Windows single-file programs unpack native libraries to `%TEMP%` (SECURITY.md).
- NuGet lock files.
- Unused code: `PcapSidecar`, `MobileBackupSidecar`, `WindowsArtifactSidecar`,
  `LinuxArtifactSidecar`, `CaseBranching`, and the RAM capture and cloud screens.
