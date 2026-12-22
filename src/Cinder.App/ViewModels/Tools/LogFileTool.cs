using System.Globalization;
using Cinder.Core.Evidence;
using Cinder.Filesystems;
using DiscUtils.Ntfs;

namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// NTFS transaction-log viewer. Accepts an image (raw / E01 / VHD / VHDX, single volume or whole
/// disk) and reads <c>$LogFile</c> from each NTFS volume in it, or an extracted <c>$LogFile</c>
/// straight from a triage collection.
/// </summary>
public sealed partial class LogFileTool : NtfsJournalTool
{
    public override string Id => "logfile";
    public override string Title => "$LogFile";
    public override string Icon => "🧾";
    public override string Subtitle => "List the recent file creations, deletions and renames recorded in an NTFS volume's transaction log, with the file names it still holds.";
    public override string EmptyStateHint => "Pick a disk or volume image (.dd, .E01, .vhd, .vhdx), or a $LogFile extracted from one.";
    public override string Phase => "3";
    public override string Kind => "logfile";

    public override string HelpMarkdown => """
## What this is
`$LogFile` is NTFS's transaction journal: before the filesystem changes an MFT record
or a directory index it writes what it is about to do (redo) and how to reverse it
(undo). Every file creation, deletion and rename passes through it, and the payloads
carry a full `$FILE_NAME` - so the log still holds a deleted file's name and parent
after the MFT record has been reused and the USN journal has rolled over.

## When you'd use it
- The USN journal has rolled past the window you care about (it usually covers days;
  `$LogFile` is 64 MB by default and covers the last hours to days of metadata churn).
- You need the *order* of operations inside one transaction, or to see that a rename
  and a delete were the same transaction.
- To recover names from slack: the log is circular, and pages keep records from
  earlier cycles past their current end. Those rows are flagged **stale**.

## How to use it in Cinder
1. Pick evidence: a disk image (every NTFS volume in it is read) or an extracted
   `$LogFile` (KAPE and most triage tools collect it).
2. Each row is one log record: LSN, transaction, redo and undo operation (the names
   Microsoft uses - `InitializeFileRecordSegment`, `AddIndexEntryAllocation`,
   `DeleteIndexEntryAllocation`, …), the MFT record it is about, and, when the payload
   carried one, the file name, its parent record and the timestamps in the name
   attribute. When the write went to another record (the folder a name was added to),
   the Note column names that one.
3. Filter on an operation or a name, export, or bookmark a row as a finding.

## Reading it
- **InitializeFileRecordSegment** with a name: a file record was created (new file, or
  a reused record).
- **AddIndexEntryAllocation / Root** with a name: the name was added to its parent
  directory - creation or the new side of a rename.
- **DeleteIndexEntryAllocation / Root** with a name: removed from the directory -
  deletion or the old side of a rename. The name comes from the undo payload.
- **DeallocateFileRecordSegment**: the MFT record was freed.
- Records in the same **transaction** happened together.
- A **torn** row comes from a page whose sectors were not all written together, so part
  of it may belong to a different moment.

## Limits
Timestamps are only those inside `$FILE_NAME` payloads (creation and last-modified of
the file at that moment); the log itself does not stamp records. The MFT record number
is derived from the target VCN assuming the volume's cluster size (read from the
volume when an image is opened; 4 KiB assumed for an extracted file). The grid shows
200,000 rows at a time; when there are more, a banner says so and its Next rows button
goes on. Export writes the page on screen. An extracted file is recognised by its name, which must
start with `$LogFile`.
""";

    protected override string JournalName => "$LogFile";

    protected override bool IsExtracted(string fileName) => fileName.StartsWith("$LogFile", StringComparison.OrdinalIgnoreCase);

    protected override Stream? OpenJournal(NtfsFileSystem volume, out int clusterSize) => NtfsLogFile.Open(volume, out clusterSize);

    protected override IEnumerable<object> ReadRows(Stream journal, int clusterSize, string volume, ScanCompleteness completeness, CancellationToken ct) =>
        NtfsLogFile.Parse(journal, clusterSize, completeness, ct).Select(r => new
        {
            r.Lsn,
            Transaction = r.TransactionId,
            Redo = r.IsCheckpoint ? "Checkpoint" : r.RedoText,
            Undo = r.IsCheckpoint ? "" : r.UndoText,
            Mft = r.MftRecordNumber?.ToString(CultureInfo.InvariantCulture) ?? "",
            FileName = r.FileName ?? "",
            Parent = r.ParentMftRecord?.ToString(CultureInfo.InvariantCulture) ?? "",
            Created = ExactTime.Utc(r.Created),
            Modified = ExactTime.Utc(r.Modified),
            Flags = Flags(r),
            Volume = volume,
            Note = $"vcn {r.TargetVcn} blk {r.ClusterBlockOffset} attr 0x{r.TargetAttribute:X} prev {r.PreviousLsn}" +
                   (r.TargetRecordNumber is { } t && t != r.MftRecordNumber ? $" written to MFT record {t}" : ""),
        });

    private static string Flags(LogFileRecord r) => string.Join(' ', new[]
    {
        r.IsStale ? "stale" : null,
        r.IsTruncated ? "truncated" : null,
        r.IsTorn ? "torn" : null,
        r.IsCheckpoint ? "checkpoint" : null,
    }.Where(f => f is not null));
}
