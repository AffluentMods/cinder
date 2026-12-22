using Cinder.Core.Evidence;
using Cinder.Filesystems;
using Cinder.Imaging;
using DiscUtils.Ntfs;

namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// What the USN journal and $LogFile tools have in common: take an image or the journal file
/// itself, go through every NTFS volume, and show the rows a page at a time.
/// </summary>
public abstract class NtfsJournalTool : SidecarToolViewModel
{
    protected NtfsJournalTool() => Pager = new RowPager(() => LoadEvidenceCommand.ExecuteAsync(EvidencePath));

    public override RowPager Pager { get; }

    /// <summary>Rows per page. Tests set a small one.</summary>
    internal int PageRows { get; init; } = 200_000;

    /// <summary>What the tool reads, for messages: "change journal ($UsnJrnl)".</summary>
    protected abstract string JournalName { get; }

    /// <summary>True when the picked file is the journal itself and not an image.</summary>
    protected abstract bool IsExtracted(string fileName);

    /// <summary>Opens the journal on a volume, or null when the volume has none.</summary>
    protected abstract Stream? OpenJournal(NtfsFileSystem volume, out int clusterSize);

    protected abstract IEnumerable<object> ReadRows(Stream journal, int clusterSize, string volume, ScanCompleteness completeness, CancellationToken ct);

    protected override async Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct)
    {
        var page = Pager.Begin();
        var completeness = new ScanCompleteness();
        var (rows, more) = await Task.Run(() => Read(evidencePath, page, completeness, ct), ct);
        ct.ThrowIfCancellationRequested();
        Pager.Finish(page, more);
        var cut = RowPager.Describe(page, (long)page * PageRows, rows.Count, more);
        return new ParseResult(rows, cut is not null, TruncationReason: cut, Completeness: completeness,
            Note: rows.Count == 0 ? "This journal file holds no records." : null);
    }

    private (List<object> Rows, bool More) Read(string path, int page, ScanCompleteness completeness, CancellationToken ct)
    {
        var rows = new List<object>();
        var skip = (long)page * PageRows;
        var more = false;

        if (IsExtracted(Path.GetFileName(path)))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            Take(ReadRows(file, 4096, "", completeness, ct));
            return (rows, more);
        }

        // Raw, E01, AFF4, VHD and VHDX all come out of the one opener as the disk they hold.
        using var image = EvidenceOpener.OpenDisk(path);
        EvidenceVolumes.Visit(image, ReadVolume, completeness, onlyNtfs: true, keepGoing: () => !more, ct);

        if (rows.Count == 0)
        {
            throw new InvalidOperationException(completeness.IsComplete
                ? $"No NTFS volume with a {JournalName} was found. Pick a disk or volume image, or the extracted file."
                : $"No {JournalName} could be read from this evidence. " +
                  string.Join(" ", completeness.Examples.Select(g => $"{g.What}: {g.Reason}.")));
        }
        return (rows, more);

#pragma warning disable CA1416 // read-only NTFS access; see DiscUtilsWalker
        bool ReadVolume(Stream s, string label)
        {
            s.Position = 0;
            if (s.Length < 512 || !NtfsFileSystem.Detect(s))
            {
                return false;
            }
            try
            {
                using var volume = new NtfsFileSystem(s);
                using var journal = OpenJournal(volume, out var clusterSize);
                if (journal is not null)
                {
                    Take(ReadRows(journal, clusterSize, label, completeness, ct));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Rows read before the failure are kept, and the banner says they are not all.
                completeness.Add(ScanGapKind.Damaged, $"{JournalName}{(label.Length > 0 ? " on " + label : "")}", ex.Message);
            }
            return true;
        }
#pragma warning restore CA1416

        void Take(IEnumerable<object> source)
        {
            foreach (var row in source)
            {
                ct.ThrowIfCancellationRequested();
                if (skip > 0)
                {
                    skip--;
                    continue;
                }
                if (rows.Count >= PageRows)
                {
                    more = true;
                    return;
                }
                rows.Add(row);
            }
        }
    }
}
