# Linux packaging

Drop-in resources for downstream Linux packagers (.deb / .rpm / AppImage / Flatpak).

## Files

| File | Install location | Purpose |
| --- | --- | --- |
| `cinder.desktop` | `/usr/share/applications/cinder.desktop` | Desktop launcher entry - Activities / app menu / file-manager "Open with" |
| `../../assets/branding/png/cinder-16.png` | `/usr/share/icons/hicolor/16x16/apps/cinder.png` | Hicolor icon (matched by `Icon=cinder` in the .desktop) |
| `../../assets/branding/png/cinder-32.png` | `/usr/share/icons/hicolor/32x32/apps/cinder.png` | |
| `../../assets/branding/png/cinder-48.png` | `/usr/share/icons/hicolor/48x48/apps/cinder.png` | |
| `../../assets/branding/png/cinder-64.png` | `/usr/share/icons/hicolor/64x64/apps/cinder.png` | |
| `../../assets/branding/png/cinder-128.png` | `/usr/share/icons/hicolor/128x128/apps/cinder.png` | |
| `../../assets/branding/png/cinder-256.png` | `/usr/share/icons/hicolor/256x256/apps/cinder.png` | |
| `../../assets/branding/png/cinder-512.png` | `/usr/share/icons/hicolor/512x512/apps/cinder.png` | |
| `../../assets/branding/cinder-logo.svg` | `/usr/share/icons/hicolor/scalable/apps/cinder.svg` | Scalable vector for HiDPI desktops |

After install, packagers should run:

```bash
gtk-update-icon-cache -q /usr/share/icons/hicolor || true
update-desktop-database -q /usr/share/applications || true
```

The `Exec=cinder` line assumes the binary is on `$PATH`. The packages below install under `/opt/cinder/` and link `/usr/bin/cinder`, `/usr/bin/cinder-cli` and `/usr/bin/cinder-reader` to it. Keep the programs in one folder: the app looks for `cinder-cli` beside itself.

Do not give the program file capabilities (`setcap cap_sys_rawio,...`). Every user of the computer could then read and write its raw disks through it. Reading a disk needs `sudo cinder`.

## Building the packages

```bash
packaging/publish.sh linux-x64 publish/linux-x64   # the app, cinder-cli, Cinder Reader, their libraries, licences
packaging/linux/debian/build.sh                    # publish/cinder_VERSION_amd64.deb
packaging/linux/rpm/build.sh                       # publish/cinder-VERSION-1.x86_64.rpm
packaging/linux/appimage/build.sh                  # Cinder-VERSION-x86_64.AppImage
```

The version comes from `Directory.Build.props`. CI builds and installs the first two on every pull request; releases carry the `.tar.gz` only, for now.

In the AppImage, `cinder-cli` and `cinder-reader` run through a link of that name to the AppImage, or with the name as its first argument.

## Source of truth

The icons in this directory are NOT committed copies - they live under
`assets/branding/png/` and are generated from `assets/branding/cinder-logo.svg`
by `tools/icons` (run `dotnet run` from `tools/icons` to regenerate). Packagers
should copy from `assets/branding/` at build time.
