using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.Core.Evidence;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// MAP: list of geo points, from photos or added by hand.
// =====================================================================================

public sealed partial class MapTool
{
    /// <summary>Hard stop for one ingest, so a huge photo share cannot grow the list without bound.</summary>
    internal const int MaxPointsPerIngest = 25_000;

    private readonly BulkCollection<MapRow> _points = new();

    /// <summary>The photos already in the list, so adding the same folder again cannot count one twice.</summary>
    private readonly HashSet<string> _photos = new(StringComparer.Ordinal);

    /// <summary>Counts the times the list was cleared, so a read that began before does not fill the new one.</summary>
    private int _generation;

    /// <summary>The folders added so far: the evidence named on exports.</summary>
    private readonly List<string> _folders = [];

    public GeoIndex Index { get; } = new();
    public ObservableCollection<MapRow> Points => _points;

    [ObservableProperty] private double _latitude;
    [ObservableProperty] private double _longitude;
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _source = "manual";
    [ObservableProperty] private string? _statusLine;

    [RelayCommand]
    private void AddPoint()
    {
        if (Latitude is < -90 or > 90 || Longitude is < -180 or > 180 || double.IsNaN(Latitude) || double.IsNaN(Longitude))
        {
            StatusLine = "Not added: latitude must be between -90 and 90, longitude between -180 and 180.";
            return;
        }
        if (RefuseToMixCases() is { } refused)
        {
            StatusLine = refused;
            return;
        }
        // A hand-entered point has no event time. Recording "now" would put the moment the
        // examiner typed it into a column that otherwise holds evidence timestamps.
        Add([new MapRow(Latitude, Longitude, null, "", "not recorded",
            Label.Trim(), string.IsNullOrWhiteSpace(Source) ? "manual" : Source.Trim())]);
        TieResultsTo(ActiveCaseContext.Current);
        Latitude = 0; Longitude = 0; Label = "";
        StatusLine = "Point added.";
    }

    [RelayCommand]
    private void Clear()
    {
        _points.ReplaceAll([]);
        Index.Clear();
        _photos.Clear();
        _generation++;
        _folders.Clear();
        SetCoverage(null);
        ReleaseResults();
        StatusLine = "List cleared.";
    }

    private void Add(IReadOnlyList<MapRow> rows)
    {
        foreach (var row in rows)
        {
            Index.Add(new GeoPoint(row.Latitude, row.Longitude, row.Timestamp, row.Label, row.Source, null));
            if (row.File is not null)
            {
                _photos.Add(row.File);
            }
        }
        List<MapRow> all = [.. _points, .. rows];
        _points.ReplaceAll(all);
    }

    /// <summary>
    /// Walk a folder of images, read the GPS position from EXIF, and add every geo-tagged photo
    /// as a point. Pure C# via MetadataExtractor: no Python, no shell-outs.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task IngestPhotosAsync(CancellationToken ct)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Pick a folder of photos",
        });
        var root = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(root)) return;

        await IngestPathAsync(root, ct);
    }

    /// <summary>Reads the photos under <paramref name="root"/> into the list, as the command does after the folder picker.</summary>
    internal async Task IngestPathAsync(string root, CancellationToken ct, int maxPoints = MaxPointsPerIngest)
    {
        if (RefuseToMixCases() is { } refused)
        {
            StatusLine = refused;
            return;
        }
        // The run belongs to the case it started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        StatusLine = "Reading photos…";
        var running = true;
        var generation = _generation;
        var progress = new Progress<(int Scanned, int Found)>(p =>
        {
            if (running)
            {
                StatusLine = $"Reading photos… {p.Scanned:N0} read, {p.Found:N0} with a GPS position";
            }
        });
        try
        {
            var known = _photos.ToHashSet(StringComparer.Ordinal);
            var scan = await Task.Run(() => ScanFolderForExifGps(root, known, maxPoints, progress, ct), ct);
            ct.ThrowIfCancellationRequested();
            running = false;
            if (generation != _generation)
            {
                StatusLine = "Nothing added: the list was cleared while the folder was being read.";
                await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "superseded", rows: 0);
                return;
            }
            if (custodyCase is null ? ActiveCaseContext.Current is not null : !custodyCase.IsSameCase(ActiveCaseContext.Current))
            {
                StatusLine = "Nothing added: another case was opened while the photos were being read. Add the folder again in the case it belongs to.";
                await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "superseded", rows: 0);
                return;
            }
            Add(scan.Rows);
            _folders.Add(root);
            TieResultsTo(custodyCase);
            var coverage = new ScanCompleteness();
            coverage.Merge(Coverage);
            coverage.Merge(scan.Completeness);
            SetCoverage(coverage);
            StatusLine = scan.Describe(root);
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "completed", rows: scan.Rows.Count,
                truncated: !scan.Completeness.IsComplete,
                detail: new { PhotosRead = scan.Scanned, AlreadyListed = scan.Known, ZeroPositions = scan.Zero }, coverage: scan.Completeness);
        }
        catch (OperationCanceledException)
        {
            running = false;
            StatusLine = "Stopped. Nothing from this folder was added.";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "stopped", rows: 0);
        }
        catch (Exception ex)
        {
            running = false;
            StatusLine = $"Could not read {root}: {ex.Message}";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "failed", rows: 0, reason: ex.Message);
        }
    }

    private static readonly string[] PhotoExtensions = [".jpg", ".jpeg", ".heic", ".heif", ".tiff", ".tif", ".png", ".webp", ".dng"];

    /// <summary>What one folder gave: the points, and how many photos they came from.</summary>
    private sealed class PhotoScan
    {
        public List<MapRow> Rows { get; } = [];
        public ScanCompleteness Completeness { get; } = new();
        public int Scanned { get; set; }
        public int Known { get; set; }
        public int Zero { get; set; }

        public string Describe(string root)
        {
            var text = Rows.Count == 0
                ? Scanned == 0 ? $"No new photos were found under {root}." : $"None of the {Scanned:N0} photos read under {root} carries a GPS position."
                : $"Added {Rows.Count:N0} of {Scanned:N0} photos from {root}.";
            if (Known > 0)
            {
                text += $" {Known:N0} {(Known == 1 ? "was" : "were")} already in the list and not added again.";
            }
            if (Zero > 0)
            {
                text += $" {Zero:N0} {(Zero == 1 ? "gives" : "give")} the position 0, 0, which a camera writes when it has none, and {(Zero == 1 ? "was" : "were")} not added.";
            }
            return text;
        }
    }

    private static PhotoScan ScanFolderForExifGps(
        string root, HashSet<string> known, int maxPoints, IProgress<(int, int)> progress, CancellationToken ct)
    {
        var scan = new PhotoScan();
        foreach (var path in EvidenceFolder.Files(root, scan.Completeness, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!PhotoExtensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
            if (known.Contains(path))
            {
                scan.Known++;
                continue;
            }
            if (scan.Rows.Count >= maxPoints)
            {
                scan.Completeness.Add(ScanGapKind.LimitReached, root,
                    $"stopped after {maxPoints:N0} points with photos still unread. Add the same folder again to continue from there");
                break;
            }
            scan.Scanned++;
            if (scan.Scanned % 50 == 0)
            {
                progress.Report((scan.Scanned, scan.Rows.Count));
            }
            try
            {
                var dirs = MetadataExtractor.ImageMetadataReader.ReadMetadata(path);
                var gps = dirs.OfType<MetadataExtractor.Formats.Exif.GpsDirectory>().FirstOrDefault();
                if (gps?.GetGeoLocation() is not { } loc) continue;
                if (loc.IsZero)
                {
                    scan.Zero++;
                    continue;
                }
                var (ts, display, origin) = PhotoTime(path, dirs, gps);
                scan.Rows.Add(new MapRow(loc.Latitude, loc.Longitude, ts, display, origin, System.IO.Path.GetFileName(path), "photo EXIF", path));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // It may have held a position, so the examiner is told which photos these are.
                scan.Completeness.Add(ScanGapKind.UnreadFile, path, ex.Message);
            }
        }
        return scan;
    }

    /// <summary>
    /// The best available time for a photo, and where it came from. The GPS fix is UTC by
    /// definition. The camera clock has no time zone unless the camera wrote an offset, so it is
    /// shown as recorded rather than passed off as UTC. File modified time is the last resort
    /// and is labelled as such, because copying a file can change it.
    /// </summary>
    private static (DateTimeOffset? Utc, string Display, string Origin) PhotoTime(
        string path, IReadOnlyList<MetadataExtractor.Directory> dirs, MetadataExtractor.Formats.Exif.GpsDirectory gps)
    {
        const string Format = "yyyy-MM-dd HH:mm:ss";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (gps.TryGetGpsDate(out var gpsUtc))
        {
            var t = new DateTimeOffset(DateTime.SpecifyKind(gpsUtc, DateTimeKind.Utc));
            return (t, t.ToString(Format, inv) + " UTC", "GPS fix");
        }
        var exif = dirs.OfType<MetadataExtractor.Formats.Exif.ExifSubIfdDirectory>().FirstOrDefault();
        if (exif is not null && MetadataExtractor.DirectoryExtensions.TryGetDateTime(
                exif, MetadataExtractor.Formats.Exif.ExifDirectoryBase.TagDateTimeOriginal, out var taken))
        {
            return (null, taken.ToString(Format, inv) + " (no time zone)", "camera clock");
        }
        var modified = new DateTimeOffset(new FileInfo(path).LastWriteTimeUtc, TimeSpan.Zero);
        return (modified, modified.ToString(Format, inv) + " UTC", "file modified time");
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        if (Points.Count == 0) return;
        // Taken before the save dialog: the list, its gaps and its case belong together.
        var custodyCase = ExportCase;
        var source = ExportSource();
        if (!string.Equals(format, "kml", StringComparison.OrdinalIgnoreCase))
        {
            var rows = Points.Select(p => (object)new
            {
                p.Latitude,
                p.Longitude,
                Time = p.TimeDisplay,
                p.TimeSource,
                p.Source,
                p.Label,
                p.File,
            }).ToList();
            if (await ToolExport.SaveRowsAsync(Id, "locations", format, rows, ct, source, custodyCase) is { } status) StatusLine = status;
            return;
        }

        var snapshot = Points.ToList();
        var path = await ToolDialog.SaveFileAsync("Export as KML", "locations.kml", "kml");
        if (string.IsNullOrEmpty(path)) return;
        await ExportKmlAsync(path, snapshot, source, custodyCase);
    }

    internal ToolExport.Source ExportSource() =>
        new(Title, _folders.Count == 0 ? null : string.Join("; ", _folders), CoverageNotice, Coverage);

    internal async Task ExportKmlAsync(string path, IReadOnlyList<MapRow> snapshot, ToolExport.Source source, CaseSession? custodyCase)
    {
        try
        {
            await Task.Run(() => WriteKml(path, snapshot));
            var notes = await ToolExport.WriteCoverageNotesAsync(path, Title, source.Evidence, source.Notice, source.Completeness, CancellationToken.None);
            await ToolExport.LogExportAsync(custodyCase, Id, "kml", path, snapshot.Count, source, notes);
            StatusLine = $"Exported {snapshot.Count:N0} point{(snapshot.Count == 1 ? "" : "s")} to {path}" + ToolExport.Aftermath(notes, custodyCase);
        }
        catch (Exception ex)
        {
            StatusLine = $"Export failed: {ex.Message}";
        }
    }

    /// <summary>KML 2.2, one Placemark per point. XmlWriter does the escaping: labels are evidence-controlled.</summary>
    internal static void WriteKml(string path, IReadOnlyList<MapRow> points)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        using var xml = System.Xml.XmlWriter.Create(path, new System.Xml.XmlWriterSettings { Indent = true, Encoding = new System.Text.UTF8Encoding(false) });
        xml.WriteStartDocument();
        xml.WriteStartElement("kml", "http://www.opengis.net/kml/2.2");
        xml.WriteStartElement("Document");
        xml.WriteElementString("name", "Cinder locations");
        foreach (var p in points)
        {
            xml.WriteStartElement("Placemark");
            xml.WriteElementString("name", string.IsNullOrEmpty(p.Label) ? p.Source : p.Label);
            xml.WriteElementString("description", $"{p.TimeDisplay} ({p.TimeSource}); source: {p.Source}".Trim());
            if (p.Timestamp is { } t)
            {
                xml.WriteStartElement("TimeStamp");
                xml.WriteElementString("when", t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", inv));
                xml.WriteEndElement();
            }
            xml.WriteStartElement("Point");
            // KML order is longitude,latitude.
            xml.WriteElementString("coordinates", $"{p.Longitude.ToString("R", inv)},{p.Latitude.ToString("R", inv)},0");
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndDocument();
    }
}

/// <summary>
/// One row of the location list. <see cref="Timestamp"/> is set only when the time is known in
/// UTC; <see cref="TimeDisplay"/> is what the examiner reads and <see cref="TimeSource"/> says
/// which clock it came from. <see cref="File"/> is the photo's full path, for points read from one.
/// </summary>
public sealed record MapRow(
    double Latitude, double Longitude, DateTimeOffset? Timestamp, string TimeDisplay, string TimeSource, string Label, string Source,
    string? File = null);
