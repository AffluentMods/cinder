using Cinder.Core.Evidence;
using Cinder.Filesystems;
using DiscUtils.Ntfs;

namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// NTFS change journal viewer. Accepts an image (raw / E01 / VHD / VHDX, single volume or whole
/// disk) and reads <c>$Extend\$UsnJrnl:$J</c> from each NTFS volume in it, or an extracted
/// <c>$J</c> file straight from a triage collection.
/// </summary>
public sealed partial class UsnJournalTool : NtfsJournalTool
{
    public override string Id => "usnjrnl";
    public override string Title => "USN journal";
    public override string Icon => "📜";
    public override string Subtitle => "List every file creation, deletion, rename and write recorded in an NTFS volume's change journal, with the time of each.";
    public override string EmptyStateHint => "Pick a disk or volume image (.dd, .E01, .vhd, .vhdx), or a $J file extracted from one.";
    public override string Phase => "3";
    public override string Kind => "usnjrnl";

    public override string HelpMarkdown => """
## What this is
NTFS keeps a change journal: one record for every create, delete, rename, write and
attribute change on the volume, each stamped with the time, the file name and the
MFT record it belongs to. It survives the file being deleted, which is what makes it
the single most-used NTFS artifact in incident response — it is how you learn that
`invoice.pdf.exe` existed for eleven seconds last Tuesday.

## When you'd use it
Whenever the question is "what changed, and when". Timeline reconstruction, proving
a file was created and then removed, catching a rename that hid a tool as a DLL, or
finding what was written in the minutes around an alert.

## How to use it in Cinder
1. Pick evidence: a disk image (.dd, .E01, .vhd, .vhdx — every NTFS volume in it is
   read) or an extracted `$J` file (KAPE and most triage tools write it as
   `$Extend\$UsnJrnl$J`).
2. Each row is one record: USN, timestamp (UTC), file name, reason flags (MFTECmd /
   Plaso naming), MFT record and sequence, parent record, attributes.
3. Filter, export CSV / JSON, or bookmark a row as a finding.

## Limits
The grid shows 200,000 records at a time, oldest first. When there are more, a banner
says so and its Next rows button goes on; Export writes the page on screen. Places in the
journal that hold no readable record are counted in the same banner. The journal only
covers what NTFS still retains: a busy volume rolls it over in days. An extracted file is recognised by its name, which must end in `$J` or start with
`$UsnJrnl`. The Timeline tool ingests `$J` files from a triage folder too.
""";

    protected override string JournalName => "change journal ($UsnJrnl)";

    protected override bool IsExtracted(string fileName) =>
        fileName.EndsWith("$J", StringComparison.OrdinalIgnoreCase) || fileName.StartsWith("$UsnJrnl", StringComparison.OrdinalIgnoreCase);

    protected override Stream? OpenJournal(NtfsFileSystem volume, out int clusterSize)
    {
        clusterSize = 0;   // nothing in a change record is counted in clusters
        return UsnJournal.Open(volume);
    }

    protected override IEnumerable<object> ReadRows(Stream journal, int clusterSize, string volume, ScanCompleteness completeness, CancellationToken ct) =>
        UsnJournal.Parse(journal, completeness, ct).Select(r => new
        {
            r.Usn,
            Timestamp = r.Timestamp == DateTimeOffset.MinValue ? "" : ExactTime.Utc(r.Timestamp),
            r.FileName,
            Reason = r.ReasonText,
            Mft = $"{r.MftIndex}-{r.MftSequence}",
            Parent = $"{r.ParentMftIndex}-{r.ParentMftSequence}",
            Attributes = (r.IsDirectory ? "DIR " : "") + $"0x{r.FileAttributes:X}",
            Volume = volume,
            Note = r.Version == 3 ? "v3" : "v2",
        });
}
