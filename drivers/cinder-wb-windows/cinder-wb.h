// Cinder write-blocker: the control codes shared by the kernel driver and a user-mode caller.
// Nothing has shipped with these yet. From the first release on they are ABI: append, never
// reuse a code.
#pragma once

#define CINDER_WB_DEVICE_NAME      L"\\Device\\CinderWriteBlocker"
#define CINDER_WB_DOS_DEVICE_NAME  L"\\DosDevices\\CinderWB"

// The access bits matter: the I/O manager refuses the call unless the handle was opened with
// that access, and the device's security descriptor gives access to administrators only.

// In: CINDER_WB_TARGET. Returns when no write is under way on the disk any more.
#define IOCTL_CINDER_WB_ENGAGE    \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_READ_ACCESS | FILE_WRITE_ACCESS)

// In: CINDER_WB_TARGET.
#define IOCTL_CINDER_WB_DISENGAGE \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_READ_ACCESS | FILE_WRITE_ACCESS)

// In: CINDER_WB_TARGET. Out: CINDER_WB_STATE.
#define IOCTL_CINDER_WB_QUERY     \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_READ_ACCESS)

// The N of \\.\PhysicalDriveN.
typedef struct _CINDER_WB_TARGET {
    ULONG DiskNumber;
} CINDER_WB_TARGET, *PCINDER_WB_TARGET;

typedef struct _CINDER_WB_STATE {
    ULONG Active;               // 0 or 1
    ULONG BlockedWriteCount;    // write requests refused since the disk was attached
    ULONG BlockedControlCount;  // control requests refused since the disk was attached
} CINDER_WB_STATE, *PCINDER_WB_STATE;
