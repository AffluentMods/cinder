// Cinder write-blocker: an upper filter on the disk class. While it is engaged for a disk, no
// request that could change that disk gets past it. Everything else is passed down untouched.
//
// NOT BUILT, NOT SIGNED, NEVER RUN. See README.md. Link with wdmsec.lib.
//
// What it blocks on an engaged disk:
//   - every IRP_MJ_WRITE;
//   - every control code that asks for write access. That is how Windows marks the ones that
//     change a disk or can carry any command to it: TRIM (IOCTL_STORAGE_MANAGE_DATA_SET_
//     ATTRIBUTES), SCSI, ATA and NVMe pass-through, partitioning, formatting, firmware;
//   - every internal control request, because those carry raw SCSI commands.
// Refusing what is not known to be harmless is the point: a write blocker that lets an unknown
// command through is worse than none.
//
// What it cannot do: stop a filter below it, a driver that talks to the port directly, or the
// drive's own firmware. A hardware write blocker can.

#include <ntddk.h>
#include <wdmsec.h>
#include <ntdddisk.h>
#include "cinder-wb.h"

#define CINDER_WB_TAG   'bWnC'
#define NO_DISK_NUMBER  0xFFFFFFFFUL

typedef struct _WB_EXTENSION {
    LIST_ENTRY      Link;               // in g_Disks, guarded by g_DisksLock
    PDEVICE_OBJECT  Lower;
    IO_REMOVE_LOCK  RemoveLock;

    // Held by every write on its way down. Engaging waits until all of them are done and makes
    // new ones fail, in one step: there is no moment at which "engaged" is not true yet.
    EX_RUNDOWN_REF  Writes;
    volatile LONG   Active;

    ULONG           DiskNumber;
    LONG            SystemUses;         // page, hibernation and crash dump files on this disk
    volatile LONG   BlockedWrites;
    volatile LONG   BlockedControls;
} WB_EXTENSION, *PWB_EXTENSION;

static PDEVICE_OBJECT g_ControlDevice;
static LIST_ENTRY     g_Disks;
static FAST_MUTEX     g_DisksLock;

DRIVER_INITIALIZE     DriverEntry;
DRIVER_UNLOAD         CinderWbUnload;
DRIVER_ADD_DEVICE     CinderWbAddDevice;
DRIVER_DISPATCH       CinderWbDispatch;
IO_COMPLETION_ROUTINE CinderWbWriteDone;

static NTSTATUS Complete(PIRP Irp, NTSTATUS Status, ULONG_PTR Information)
{
    Irp->IoStatus.Status = Status;
    Irp->IoStatus.Information = Information;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return Status;
}

// ---- the control device ------------------------------------------------------------------------

static PWB_EXTENSION FindDisk(ULONG DiskNumber)   // g_DisksLock is held
{
    for (PLIST_ENTRY e = g_Disks.Flink; e != &g_Disks; e = e->Flink)
    {
        PWB_EXTENSION ext = CONTAINING_RECORD(e, WB_EXTENSION, Link);
        if (ext->DiskNumber == DiskNumber && DiskNumber != NO_DISK_NUMBER)
        {
            return ext;
        }
    }
    return NULL;
}

static NTSTATUS Control(PIRP Irp, PIO_STACK_LOCATION Stack, PULONG_PTR Information)
{
    ULONG code = Stack->Parameters.DeviceIoControl.IoControlCode;
    if (code != IOCTL_CINDER_WB_ENGAGE && code != IOCTL_CINDER_WB_DISENGAGE && code != IOCTL_CINDER_WB_QUERY)
    {
        return STATUS_INVALID_DEVICE_REQUEST;
    }
    if (Stack->Parameters.DeviceIoControl.InputBufferLength < sizeof(CINDER_WB_TARGET))
    {
        return STATUS_INVALID_PARAMETER;
    }
    if (code == IOCTL_CINDER_WB_QUERY &&
        Stack->Parameters.DeviceIoControl.OutputBufferLength < sizeof(CINDER_WB_STATE))
    {
        return STATUS_BUFFER_TOO_SMALL;
    }
    // Input and output share this buffer: take the input out first.
    CINDER_WB_TARGET target = *(PCINDER_WB_TARGET)Irp->AssociatedIrp.SystemBuffer;

    NTSTATUS status = STATUS_SUCCESS;
    ExAcquireFastMutex(&g_DisksLock);
    PWB_EXTENSION ext = FindDisk(target.DiskNumber);
    if (ext == NULL)
    {
        status = STATUS_NO_SUCH_DEVICE;
    }
    else if (code == IOCTL_CINDER_WB_QUERY)
    {
        PCINDER_WB_STATE state = (PCINDER_WB_STATE)Irp->AssociatedIrp.SystemBuffer;
        state->Active = ext->Active != 0;
        state->BlockedWriteCount = (ULONG)ext->BlockedWrites;
        state->BlockedControlCount = (ULONG)ext->BlockedControls;
        *Information = sizeof(CINDER_WB_STATE);
    }
    else if (code == IOCTL_CINDER_WB_ENGAGE)
    {
        if (ext->SystemUses > 0)
        {
            // Windows pages to this disk. Refusing those writes takes the computer down.
            status = STATUS_ACCESS_DENIED;
        }
        else if (!ext->Active)
        {
            ext->Active = 1;    // control requests stop here
            ExWaitForRundownProtectionRelease(&ext->Writes);
        }
    }
    else if (ext->Active)
    {
        ExReInitializeRundownProtection(&ext->Writes);
        ext->Active = 0;
    }
    ExReleaseFastMutex(&g_DisksLock);
    return status;
}

static NTSTATUS ControlDispatch(PIRP Irp, PIO_STACK_LOCATION Stack)
{
    ULONG_PTR information = 0;
    NTSTATUS status;
    switch (Stack->MajorFunction)
    {
    case IRP_MJ_CREATE:
    case IRP_MJ_CLEANUP:
    case IRP_MJ_CLOSE:
        status = STATUS_SUCCESS;
        break;
    case IRP_MJ_DEVICE_CONTROL:
        status = Control(Irp, Stack, &information);
        break;
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }
    return Complete(Irp, status, information);
}

// ---- the filter --------------------------------------------------------------------------------

static NTSTATUS PassDown(PWB_EXTENSION Ext, PIRP Irp)
{
    IoSkipCurrentIrpStackLocation(Irp);
    NTSTATUS status = IoCallDriver(Ext->Lower, Irp);
    IoReleaseRemoveLock(&Ext->RemoveLock, Irp);
    return status;
}

NTSTATUS CinderWbWriteDone(PDEVICE_OBJECT DeviceObject, PIRP Irp, PVOID Context)
{
    PWB_EXTENSION ext = (PWB_EXTENSION)Context;
    UNREFERENCED_PARAMETER(DeviceObject);
    if (Irp->PendingReturned)
    {
        IoMarkIrpPending(Irp);
    }
    ExReleaseRundownProtection(&ext->Writes);
    IoReleaseRemoveLock(&ext->RemoveLock, Irp);
    return STATUS_CONTINUE_COMPLETION;
}

static NTSTATUS Write(PWB_EXTENSION Ext, PIRP Irp)
{
    if (!ExAcquireRundownProtection(&Ext->Writes))
    {
        InterlockedIncrement(&Ext->BlockedWrites);
        IoReleaseRemoveLock(&Ext->RemoveLock, Irp);
        return Complete(Irp, STATUS_MEDIA_WRITE_PROTECTED, 0);
    }
    IoCopyCurrentIrpStackLocationToNext(Irp);
    IoSetCompletionRoutine(Irp, CinderWbWriteDone, Ext, TRUE, TRUE, TRUE);
    return IoCallDriver(Ext->Lower, Irp);
}

// Bits 14 and 15 of a control code say which access it needs.
static BOOLEAN CanChangeTheDisk(PIO_STACK_LOCATION Stack)
{
    return Stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL ||
        ((Stack->Parameters.DeviceIoControl.IoControlCode >> 14) & FILE_WRITE_ACCESS) != 0;
}

static VOID ReadDiskNumber(PWB_EXTENSION Ext)
{
    STORAGE_DEVICE_NUMBER number;
    IO_STATUS_BLOCK iosb;
    KEVENT done;
    KeInitializeEvent(&done, NotificationEvent, FALSE);
    PIRP irp = IoBuildDeviceIoControlRequest(IOCTL_STORAGE_GET_DEVICE_NUMBER, Ext->Lower,
        NULL, 0, &number, sizeof(number), FALSE, &done, &iosb);
    if (irp == NULL)
    {
        return;     // the disk stays unknown and cannot be engaged, which the caller is told
    }
    NTSTATUS status = IoCallDriver(Ext->Lower, irp);
    if (status == STATUS_PENDING)
    {
        KeWaitForSingleObject(&done, Executive, KernelMode, FALSE, NULL);
        status = iosb.Status;
    }
    if (NT_SUCCESS(status))
    {
        ExAcquireFastMutex(&g_DisksLock);
        Ext->DiskNumber = number.DeviceNumber;
        ExReleaseFastMutex(&g_DisksLock);
    }
}

static NTSTATUS UsageNotification(PDEVICE_OBJECT DeviceObject, PWB_EXTENSION Ext, PIRP Irp, PIO_STACK_LOCATION Stack)
{
    BOOLEAN starts = Stack->Parameters.UsageNotification.InPath;
    NTSTATUS status;

    // Counted before it is passed down, so that engaging cannot slip in between.
    ExAcquireFastMutex(&g_DisksLock);
    BOOLEAN refused = starts && Ext->Active;
    if (starts && !refused)
    {
        Ext->SystemUses++;
    }
    ExReleaseFastMutex(&g_DisksLock);
    if (refused)
    {
        // A page file on a disk whose writes are refused would fail later and much harder.
        status = STATUS_MEDIA_WRITE_PROTECTED;
    }
    else
    {
        status = IoForwardIrpSynchronously(Ext->Lower, Irp) ? Irp->IoStatus.Status : STATUS_UNSUCCESSFUL;
        if (starts != (BOOLEAN)NT_SUCCESS(status))
        {
            // Either a use that did not begin after all, or one that ended.
            ExAcquireFastMutex(&g_DisksLock);
            Ext->SystemUses--;
            ExReleaseFastMutex(&g_DisksLock);
        }
        if ((Ext->Lower->Flags & DO_POWER_PAGABLE) == 0)
        {
            DeviceObject->Flags &= ~DO_POWER_PAGABLE;
        }
    }
    IoReleaseRemoveLock(&Ext->RemoveLock, Irp);
    return Complete(Irp, status, Irp->IoStatus.Information);
}

static NTSTATUS Pnp(PDEVICE_OBJECT DeviceObject, PWB_EXTENSION Ext, PIRP Irp, PIO_STACK_LOCATION Stack)
{
    NTSTATUS status;
    switch (Stack->MinorFunction)
    {
    case IRP_MN_START_DEVICE:
        // The number exists only once the disk below has started.
        status = IoForwardIrpSynchronously(Ext->Lower, Irp) ? Irp->IoStatus.Status : STATUS_UNSUCCESSFUL;
        if (NT_SUCCESS(status))
        {
            if (Ext->Lower->Characteristics & FILE_REMOVABLE_MEDIA)
            {
                DeviceObject->Characteristics |= FILE_REMOVABLE_MEDIA;
            }
            ReadDiskNumber(Ext);
        }
        IoReleaseRemoveLock(&Ext->RemoveLock, Irp);
        return Complete(Irp, status, Irp->IoStatus.Information);

    case IRP_MN_DEVICE_USAGE_NOTIFICATION:
        return UsageNotification(DeviceObject, Ext, Irp, Stack);

    case IRP_MN_REMOVE_DEVICE:
        ExAcquireFastMutex(&g_DisksLock);
        RemoveEntryList(&Ext->Link);
        ExReleaseFastMutex(&g_DisksLock);
        IoReleaseRemoveLockAndWait(&Ext->RemoveLock, Irp);
        IoSkipCurrentIrpStackLocation(Irp);
        status = IoCallDriver(Ext->Lower, Irp);
        IoDetachDevice(Ext->Lower);
        IoDeleteDevice(DeviceObject);
        return status;

    default:
        return PassDown(Ext, Irp);
    }
}

NTSTATUS CinderWbDispatch(PDEVICE_OBJECT DeviceObject, PIRP Irp)
{
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(Irp);
    if (DeviceObject == g_ControlDevice)
    {
        return ControlDispatch(Irp, stack);
    }

    PWB_EXTENSION ext = (PWB_EXTENSION)DeviceObject->DeviceExtension;
    NTSTATUS status = IoAcquireRemoveLock(&ext->RemoveLock, Irp);
    if (!NT_SUCCESS(status))
    {
        return Complete(Irp, status, 0);
    }

    switch (stack->MajorFunction)
    {
    case IRP_MJ_WRITE:
        return Write(ext, Irp);

    case IRP_MJ_DEVICE_CONTROL:
    case IRP_MJ_INTERNAL_DEVICE_CONTROL:
        if (ext->Active && CanChangeTheDisk(stack))
        {
            InterlockedIncrement(&ext->BlockedControls);
            IoReleaseRemoveLock(&ext->RemoveLock, Irp);
            return Complete(Irp, STATUS_MEDIA_WRITE_PROTECTED, 0);
        }
        return PassDown(ext, Irp);

    case IRP_MJ_PNP:
        return Pnp(DeviceObject, ext, Irp, stack);

    default:
        return PassDown(ext, Irp);  // reads, power, and everything this driver has no opinion on
    }
}

NTSTATUS CinderWbAddDevice(PDRIVER_OBJECT DriverObject, PDEVICE_OBJECT PhysicalDeviceObject)
{
    PDEVICE_OBJECT filter;
    NTSTATUS status = IoCreateDevice(DriverObject, sizeof(WB_EXTENSION), NULL,
        FILE_DEVICE_DISK, FILE_DEVICE_SECURE_OPEN, FALSE, &filter);
    if (!NT_SUCCESS(status))
    {
        return status;
    }
    PWB_EXTENSION ext = (PWB_EXTENSION)filter->DeviceExtension;
    RtlZeroMemory(ext, sizeof(*ext));
    ext->DiskNumber = NO_DISK_NUMBER;
    IoInitializeRemoveLock(&ext->RemoveLock, CINDER_WB_TAG, 0, 0);
    ExInitializeRundownProtection(&ext->Writes);
    ext->Lower = IoAttachDeviceToDeviceStack(filter, PhysicalDeviceObject);
    if (ext->Lower == NULL)
    {
        IoDeleteDevice(filter);
        return STATUS_NO_SUCH_DEVICE;
    }
    // Requests arrive in the form the device below expects them.
    filter->DeviceType = ext->Lower->DeviceType;
    filter->Characteristics |= ext->Lower->Characteristics & FILE_REMOVABLE_MEDIA;
    filter->Flags |= ext->Lower->Flags & (DO_BUFFERED_IO | DO_DIRECT_IO | DO_POWER_PAGABLE);

    ExAcquireFastMutex(&g_DisksLock);
    InsertTailList(&g_Disks, &ext->Link);
    ExReleaseFastMutex(&g_DisksLock);
    filter->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}

// ---- loading -----------------------------------------------------------------------------------

NTSTATUS DriverEntry(PDRIVER_OBJECT DriverObject, PUNICODE_STRING RegistryPath)
{
    UNREFERENCED_PARAMETER(RegistryPath);
    UNICODE_STRING name = RTL_CONSTANT_STRING(CINDER_WB_DEVICE_NAME);
    UNICODE_STRING link = RTL_CONSTANT_STRING(CINDER_WB_DOS_DEVICE_NAME);

    InitializeListHead(&g_Disks);
    ExInitializeFastMutex(&g_DisksLock);

    // Administrators and the system only. Anybody who could reach this device could switch the
    // write blocker off in the middle of an acquisition.
    NTSTATUS status = IoCreateDeviceSecure(DriverObject, 0, &name, FILE_DEVICE_UNKNOWN,
        FILE_DEVICE_SECURE_OPEN, FALSE, &SDDL_DEVOBJ_SYS_ALL_ADM_ALL, NULL, &g_ControlDevice);
    if (!NT_SUCCESS(status))
    {
        return status;
    }
    status = IoCreateSymbolicLink(&link, &name);
    if (!NT_SUCCESS(status))
    {
        IoDeleteDevice(g_ControlDevice);
        g_ControlDevice = NULL;
        return status;
    }

    for (ULONG i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; i++)
    {
        DriverObject->MajorFunction[i] = CinderWbDispatch;
    }
    DriverObject->DriverExtension->AddDevice = CinderWbAddDevice;
    DriverObject->DriverUnload = CinderWbUnload;
    return STATUS_SUCCESS;
}

// Reached only if every filtered disk is gone. In practice a disk filter stays loaded until the
// computer restarts.
VOID CinderWbUnload(PDRIVER_OBJECT DriverObject)
{
    UNICODE_STRING link = RTL_CONSTANT_STRING(CINDER_WB_DOS_DEVICE_NAME);
    UNREFERENCED_PARAMETER(DriverObject);
    IoDeleteSymbolicLink(&link);
    IoDeleteDevice(g_ControlDevice);
}
