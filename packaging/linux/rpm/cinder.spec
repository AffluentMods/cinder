# Built by packaging/linux/rpm/build.sh, which passes the version (from Directory.Build.props),
# the repository folder and the published program.
%{!?cinder_version:%{error:use packaging/linux/rpm/build.sh}}

# The programs carry their .NET code appended to the executable. Stripping them, or splitting off
# debug information, destroys it.
%global debug_package %{nil}
%global __os_install_post %{nil}
# Libraries private to /opt/cinder are neither offered to other packages nor asked of them.
%global __provides_exclude_from ^/opt/cinder/.*$
%global __requires_exclude_from ^/opt/cinder/.*$

Name:           cinder
Version:        %{cinder_version}
Release:        1%{?dist}
Summary:        Open-source digital-forensics toolkit

License:        Apache-2.0
URL:            https://github.com/AffluentMods/cinder

BuildArch:      x86_64
Requires:       openssl-libs
Requires:       libicu
Requires:       fontconfig
Recommends:     fuse3

%description
Cinder is a digital-forensics workstation: hex, disk images, file systems, Windows and
Linux artifacts, timelines, a hash-chained custody log and reports. It reads E01, VHD, VHDX
and raw images in-process. cinder-cli does the scriptable parts from a terminal.

%install
"%{cinder_root}/packaging/linux/install-tree.sh" "%{cinder_publish}" "%{buildroot}"

%post
/usr/bin/gtk-update-icon-cache -q /usr/share/icons/hicolor &>/dev/null || :
/usr/bin/update-desktop-database -q /usr/share/applications &>/dev/null || :

%files
/opt/cinder
/usr/bin/cinder
/usr/bin/cinder-cli
/usr/bin/cinder-reader
/usr/share/applications/cinder.desktop
/usr/share/icons/hicolor/*/apps/cinder.png
/usr/share/icons/hicolor/scalable/apps/cinder.svg
