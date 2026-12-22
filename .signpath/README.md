# SignPath configuration

This directory contains the artifact configuration Cinder uses when
its release pipeline hands a build off to [SignPath.io](https://signpath.io)
for signing under the [SignPath Foundation](https://signpath.org)'s free
signing program for open-source projects.

## Files

| File | Purpose |
| --- | --- |
| `artifact-configuration.xml` | Declares which files inside the uploaded artifact ZIP get signed and how (Authenticode for `Cinder.exe`, `cinder-cli.exe` and `CinderReader.exe`). Referenced from the SignPath project as the "artifact configuration slug". |
| `signpath-manifest.yml` | Project metadata (name, upstream repo, release-signing policy) referenced during application review. Not consumed by the SignPath API - it's a human-facing description for the review team. |

## Release pipeline hook

`.github/workflows/release.yml` invokes `signpath/github-action-submit-signing-request`
(pinned by commit) only for a tag, and only when the repo variable `SIGNPATH_ENABLED` is `true`. Until SignPath
Foundation approves the application, Release builds ship unsigned and the
maintainer surfaces this in the release notes + README.

## Trust boundary

Only the `release` GitHub Actions workflow submits signing requests. It also runs by
hand, but the signing step is skipped unless the run is for a `v*.*.*` tag, and the tag must
match the version in `Directory.Build.props`. With signing on, a release without the signed
files fails; the unsigned build is not used in its place. Every other workflow (CI, CodeQL,
lint) has no `SIGNPATH_API_TOKEN` access. The signing policy on the
SignPath side further restricts which git refs can be signed as "release"
vs "test".
