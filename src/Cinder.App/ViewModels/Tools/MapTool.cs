using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// MAP — list of geo points, manual add.
// =====================================================================================

public sealed partial class MapTool
{
    /// <summary>Hard stop for one ingest, so a huge photo share cannot grow the list without bound.</summary>
    private const int MaxPointsPerIngest = 25_000;

    public GeoIndex Index { get; } = new();
    public ObservableCollection<MapRow> Points { get; } = new();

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
        // A hand-entered point has no event time. Recording "now" would put the moment the
        // examiner typed it into a column that otherwise holds evidence timestamps.
        Add(new MapRow(Latitude, Longitude, null, "", "not recorded",
            Label.Trim(), string.IsNullOrWhiteSpace(Source) ? "manual" : Source.Trim()));
        Latitude = 0; Longitude = 0; Label = "";
        StatusLine = "Point added.";
    }

    [RelayCommand]
    private void Clear()
    {
        Points.Clear();
        Index.Clear();
        StatusLine = "List cleared.";
    }

    private void Add(MapRow row)
    {
        Index.Add(new GeoPoint(row.Latitude, row.Longitude, row.Timestamp, row.Label, row.Source, null));
        Points.Add(row);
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

        StatusLine = "Reading photos…";
        var progress = new Progress<(int Scanned, int Found)>(p =>
            StatusLine = $"Reading photos… {p.Scanned:N0} read, {p.Found:N0} with a GPS position");
        try
        {
            var (rows, scanned, capped) = await Task.Run(() => ScanFolderForExifGps(root, progress, ct), ct);
            foreach (var row in rows)
            {
                Add(row);
            }
            StatusLine = rows.Count == 0
                ? $"None of the {scanned:N0} photos under {root} carries a GPS position."
                : $"Added {rows.Count:N0} of {scanned:N0} photos from {root}."
                  + (capped ? $" Stopped at the {MaxPointsPerIngest:N0}-point limit; ingest subfolders separately for the rest." : "");
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped. Nothing from this folder was added.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not read {root}: {ex.Message}";
        }
    }

    private static readonly string[] PhotoExtensions = [".jpg", ".jpeg", ".heic", ".heif", ".tiff", ".tif", ".png", ".webp", ".dng"];

    private static (List<MapRow> Rows, int Scanned, bool Capped) ScanFolderForExifGps(
        string root, IProgress<(int, int)> progress, CancellationToken ct)
    {
        var rows = new List<MapRow>();
        var scanned = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
        }))
        {
            ct.ThrowIfCancellationRequested();
            if (!PhotoExtensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
            if (rows.Count >= MaxPointsPerIngest)
            {
                return (rows, scanned, true);
            }
            scanned++;
            if (scanned % 50 == 0)
            {
                progress.Report((scanned, rows.Count));
            }
            try
            {
                var dirs = MetadataExtractor.ImageMetadataReader.ReadMetadata(path);
                var gps = dirs.OfType<MetadataExtractor.Formats.Exif.GpsDirectory>().FirstOrDefault();
                if (gps?.GetGeoLocation() is not { IsZero: false } loc) continue;
                var (ts, display, origin) = PhotoTime(path, dirs, gps);
                rows.Add(new MapRow(loc.Latitude, loc.Longitude, ts, display, origin, System.IO.Path.GetFileName(path), "photo EXIF"));
            }
            catch
            {
                // Unreadable or truncated image: it simply contributes no point.
            }
        }
        return (rows, scanned, false);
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
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        if (Points.Count == 0) return;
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
            }).ToList();
            if (await ToolExport.SaveRowsAsync(Id, "locations", format, rows, ct) is { } status) StatusLine = status;
            return;
        }

        var path = await ToolDialog.SaveFileAsync("Export as KML", "locations.kml", "kml");
        if (string.IsNullOrEmpty(path)) return;
        var snapshot = Points.ToList();
        try
        {
            await Task.Run(() => WriteKml(path, snapshot), ct);
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.DataExported, new { Tool = Id, Format = "kml", Path = path, Rows = snapshot.Count }, ct);
            StatusLine = $"Exported {snapshot.Count:N0} point{(snapshot.Count == 1 ? "" : "s")} to {path}";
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
/// which clock it came from.
/// </summary>
public sealed record MapRow(
    double Latitude, double Longitude, DateTimeOffset? Timestamp, string TimeDisplay, string TimeSource, string Label, string Source);
