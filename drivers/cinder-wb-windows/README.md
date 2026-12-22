# cinder-wb-windows: software write-blocker for Windows

Kernel filter driver on the disk class. While it is engaged for a disk, writes and every
control request that could change that disk are refused with `STATUS_MEDIA_WRITE_PROTECTED`.

## Status

**Source only. Not built, not signed, never run on a real computer.** The source has been
type-checked against the MinGW driver headers, which finds mistakes in names and types and
nothing else. Nothing in Cinder loads this driver: `WindowsWriteBlocker.TryEngage()` always
returns `false` and no part of the app calls it. Use a hardware write-blocker.

A `.sys` file needs:

1. The Windows Driver Kit (WDK), a project file and an INF. Neither of the last two is written.
2. A code-signing certificate for kernel mode (EV certificate).
3. Microsoft attestation signing, or a full WHQL submission.
4. For a first try on a throwaway virtual machine: `bcdedit /set testsigning on`.

## How it works

- WDM upper filter for the disk class (`{4D36E967-E325-11CE-BFC1-08002BE10318}`). It attaches to
  every disk and passes requests down unchanged until it is engaged for one of them.
- Engaged per disk, by the number in `\\.\PhysicalDriveN`, never for all disks at once.
  Engaging waits for writes that are already on their way and refuses new ones in the same step.
- Refuses `IRP_MJ_WRITE`, every control code that asks for write access (TRIM, SCSI, ATA and
  NVMe pass-through, partitioning, formatting, firmware) and all internal control requests.
- Refuses to engage for a disk that holds a page, hibernation or crash dump file, and refuses
  such a file on an engaged disk. The caller must also leave the Windows disk alone when it has
  none of these: the driver does not recognise it by itself.
- Controlled through `\\.\CinderWB`, which only administrators and the system can open. Control
  codes: `IOCTL_CINDER_WB_ENGAGE`, `IOCTL_CINDER_WB_DISENGAGE`, `IOCTL_CINDER_WB_QUERY`.
- It cannot stop drivers below it or the firmware of the drive. A hardware write-blocker can.

## TODO before this driver can ship

- [ ] Set up SignPath.io OSS account (free for Cinder)
- [ ] Generate EV code-signing CSR; submit to a Microsoft-trusted CA
- [ ] Cross-sign with Microsoft attestation portal
- [ ] Add Microsoft DevCenter publisher account ($99/yr, used for WHQL)
- [ ] Write the INF and the WDK project file (`cinder-wb.vcxproj`)
- [ ] Run it under Driver Verifier on a virtual machine: attach, engage, remove a disk while engaged, sleep and resume
- [ ] Write the user-mode side in `WindowsWriteBlocker`
- [ ] HVCI compatibility audit (no PsCreateSystemThread on imported sections, etc.)
- [ ] Add CI step to download WDK in `release.yml` and build the driver

## File layout (planned)

```
cinder-wb-windows/
├── cinder-wb.inf            # driver install manifest (not written)
├── cinder-wb.c              # DriverEntry, AddDevice, IRP dispatch
├── cinder-wb.h              # IOCTLs, structures
├── cinder-wb.rc             # version resource (not written)
├── cinder-wb.vcxproj        # WDK build project (not written)
└── README.md                # this file
```
