using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.Core.Evidence;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class GalleryTool : ToolViewModel
{
    public override string Id => "gallery";
    public override string Title => "Image gallery";
    public override string Icon => "🖼";
    public override string Subtitle => "Browse the pictures in a folder as thumbnails and read each one's camera details and GPS position.";
    public override string Phase => "1";
    public override string Kind => "gallery";

    public ObservableCollection<GalleryItem> Items { get; } = new();
    public ObservableCollection<ExifRow> ExifRows { get; } = new();

    [ObservableProperty] private string? _folderPath;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _statusLine;

    [ObservableProperty] private GalleryItem? _selectedItem;
    [ObservableProperty] private Bitmap? _previewBitmap;
    [ObservableProperty] private string? _previewPath;
    [ObservableProperty] private string? _previewSize;
    [ObservableProperty] private string? _previewModified;
    [ObservableProperty] private string? _previewDimensions;
    [ObservableProperty] private string? _previewGps;

    private static readonly string[] Extensions =
    [
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".avif", ".tiff", ".tif", ".ico",
    ];

    /// <summary>Thumbnails shown for one folder. Reaching it is stated in the status line.</summary>
    internal const int MaxImages = 500;

    /// <summary>Identifies the newest preview request, so a slow earlier image cannot land on a later one.</summary>
    private int _previewSerial;

    partial void OnSelectedItemChanged(GalleryItem? value)
    {
        _ = LoadPreviewAsync(value);
    }

    [RelayCommand]
    private async Task PickFolderAsync(CancellationToken ct)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Pick a folder of images",
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        FolderPath = path;
        await LoadAsync(path, ct);
    }

    [RelayCommand]
    private void ClosePreview()
    {
        SelectedItem = null;
    }

    internal async Task LoadAsync(string folder, CancellationToken ct)
    {
        // The run belongs to the case it started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        IsLoading = true;
        StatusLine = "Looking for images…";
        var previous = Items.ToList();
        Items.Clear();
        SelectedItem = null;
        foreach (var item in previous)
        {
            // Pixels live outside the garbage collector's view, so 500 of them are let go now.
            item.Thumbnail?.Dispose();
        }
        ReleaseResults();
        SetCoverage(null);
        var skips = new ScanCompleteness();
        try
        {
            var (paths, more) = await Task.Run(() => FindImages(folder, MaxImages, ct, skips), ct);

            // Decoding is the slow part and runs on the thread pool, a few images at a time, so
            // the window stays responsive and thumbnails appear as they are ready.
            const int Batch = 16;
            for (var i = 0; i < paths.Count; i += Batch)
            {
                ct.ThrowIfCancellationRequested();
                var slice = paths.GetRange(i, Math.Min(Batch, paths.Count - i));
                var items = await Task.Run(() => slice.ConvertAll(MakeItem), ct);
                foreach (var item in items)
                {
                    Items.Add(item);
                }
                StatusLine = $"Loading thumbnails… {Items.Count:N0} of {paths.Count:N0}";
            }
            if (more)
            {
                skips.Add(ScanGapKind.LimitReached, folder, $"only the first {MaxImages:N0} images are shown. Pick a subfolder to see the others");
            }
            TieResultsTo(custodyCase);
            SetCoverage(skips);
            StatusLine = DescribeLoad(Items.Count, more);
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, folder, "completed", rows: Items.Count,
                truncated: !skips.IsComplete, coverage: skips);
        }
        catch (OperationCanceledException)
        {
            TieResultsTo(custodyCase);
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, folder, "stopped", rows: Items.Count, truncated: true, coverage: skips);
            StatusLine = $"Stopped. {Items.Count:N0} image{(Items.Count == 1 ? "" : "s")} loaded before stopping.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not read {folder}: {ex.Message}";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, folder, "failed", rows: 0, reason: ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// The first <paramref name="max"/> image files under <paramref name="folder"/>, and whether
    /// there are more than that. Hidden files are included. A subfolder that cannot be opened is
    /// counted in <paramref name="skips"/> rather than ending the search.
    /// </summary>
    internal static (List<string> Paths, bool More) FindImages(
        string folder, int max, CancellationToken ct, ScanCompleteness? skips = null)
    {
        var found = new List<string>();
        foreach (var f in EvidenceFolder.Files(folder, skips ?? new ScanCompleteness(), ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            if (found.Count >= max)
            {
                return (found, true);
            }
            found.Add(f);
        }
        return (found, false);
    }

    /// <summary>The status line after a load. When the cap was reached it says so, and what to do about it.</summary>
    internal static string DescribeLoad(int shown, bool more, int skippedFolders = 0)
    {
        var text = more
            ? $"Showing the first {shown:N0} images. This folder holds more than that; pick a subfolder to see the others."
            : shown == 0
                ? "No images were found in this folder or its subfolders."
                : $"{shown:N0} image{(shown == 1 ? "" : "s")}.";
        return FolderScan.SkippedNote(skippedFolders) is { } skipped ? $"{text} {skipped}" : text;
    }

    /// <summary>
    /// The most pixels Cinder decodes. Drawn, a pixel takes four bytes whatever the file's own
    /// size: a 60 KB PNG can declare 30,000 by 30,000 and ask for 3.6 GB. This is above the
    /// largest phone cameras (200 megapixels).
    /// </summary>
    internal const long MaxPixels = 210_000_000;

    /// <summary>Reads the picture's declared size from its header, decoding nothing, and refuses one that is too large.</summary>
    internal static void ThrowIfTooLargeToDraw(Stream image)
    {
        // Through a wrapper, because the codec closes the stream it is given.
        using var data = new SkiaSharp.SKManagedStream(image, disposeManagedStream: false);
        using var codec = SkiaSharp.SKCodec.Create(data);
        image.Position = 0;
        if (codec is not null && (long)codec.Info.Width * codec.Info.Height > MaxPixels)
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                $"The picture is {codec.Info.Width:N0} by {codec.Info.Height:N0} pixels, too large to draw. Its file is not affected."));
        }
    }

    private static GalleryItem MakeItem(string path)
    {
        Bitmap? thumb = null;
        try
        {
            using var fs = File.OpenRead(path);
            ThrowIfTooLargeToDraw(fs);
            thumb = Bitmap.DecodeToWidth(fs, 160);
        }
        catch
        {
            // Not an image Cinder can draw (HEIC, AVIF, damaged file): listed without a thumbnail.
        }
        var info = new FileInfo(path);
        return new GalleryItem(path, info.Name, info.Length, info.LastWriteTimeUtc, thumb);
    }

    private async Task LoadPreviewAsync(GalleryItem? item)
    {
        var serial = ++_previewSerial;
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
        ExifRows.Clear();

        if (item is null)
        {
            PreviewPath = null;
            PreviewSize = null;
            PreviewModified = null;
            PreviewDimensions = null;
            PreviewGps = null;
            return;
        }

        PreviewPath = item.Path;
        PreviewSize = $"{item.SizeBytes:N0} bytes";
        PreviewModified = item.Modified.ToString("u", CultureInfo.InvariantCulture);

        try
        {
            var (bmp, exif, dims, gps) = await Task.Run(() => LoadFullSize(item.Path));
            if (serial != _previewSerial)
            {
                // Another image was selected while this one was loading. Its details must not
                // appear under the other image's name.
                bmp?.Dispose();
                return;
            }
            PreviewBitmap = bmp;
            PreviewDimensions = dims;
            PreviewGps = gps;
            foreach (var row in exif)
            {
                ExifRows.Add(row);
            }
        }
        catch (Exception ex)
        {
            if (serial == _previewSerial)
            {
                ExifRows.Add(new ExifRow("Preview", $"Could not load this image: {ex.Message}"));
            }
        }
    }

    private static (Bitmap? bmp, List<ExifRow> exif, string dims, string? gps) LoadFullSize(string path)
    {
        Bitmap? bmp = null;
        var exif = new List<ExifRow>();
        try
        {
            using var fs = File.OpenRead(path);
            ThrowIfTooLargeToDraw(fs);
            bmp = new Bitmap(fs);
        }
        catch (Exception ex)
        {
            // The panel says there is no preview; the list below it says why.
            exif.Add(new ExifRow("Preview", ex.Message));
        }

        string dims = bmp is null ? "" : $"{bmp.PixelSize.Width} × {bmp.PixelSize.Height}";
        string? gps = null;

        try
        {
            var directories = ImageMetadataReader.ReadMetadata(path);
            foreach (var dir in directories)
            {
                // Pull the obviously-useful fields from the common directories.
                if (dir is ExifSubIfdDirectory sub)
                {
                    AddIfPresent(sub, ExifDirectoryBase.TagDateTimeOriginal, "EXIF · DateTimeOriginal", exif);
                    AddIfPresent(sub, ExifDirectoryBase.TagDateTimeDigitized, "EXIF · DateTimeDigitized", exif);
                    AddIfPresent(sub, ExifDirectoryBase.TagExposureTime, "EXIF · ExposureTime", exif);
                    AddIfPresent(sub, ExifDirectoryBase.TagFNumber, "EXIF · F-number", exif);
                    AddIfPresent(sub, ExifDirectoryBase.TagIsoEquivalent, "EXIF · ISO", exif);
                    AddIfPresent(sub, ExifDirectoryBase.TagFocalLength, "EXIF · FocalLength", exif);
                    AddIfPresent(sub, ExifDirectoryBase.TagLensModel, "EXIF · LensModel", exif);
                }
                if (dir is ExifIfd0Directory ifd0)
                {
                    AddIfPresent(ifd0, ExifDirectoryBase.TagMake, "Camera · Make", exif);
                    AddIfPresent(ifd0, ExifDirectoryBase.TagModel, "Camera · Model", exif);
                    AddIfPresent(ifd0, ExifDirectoryBase.TagSoftware, "Camera · Software", exif);
                    AddIfPresent(ifd0, ExifDirectoryBase.TagOrientation, "Camera · Orientation", exif);
                }
                if (dir is GpsDirectory g)
                {
                    var loc = g.GetGeoLocation();
                    if (loc is not null)
                    {
                        var lat = loc.Value.Latitude;
                        var lon = loc.Value.Longitude;
                        gps = string.Create(CultureInfo.InvariantCulture, $"{lat:F6}, {lon:F6}");
                        exif.Add(new ExifRow("GPS · Latitude", lat.ToString("F6", CultureInfo.InvariantCulture)));
                        exif.Add(new ExifRow("GPS · Longitude", lon.ToString("F6", CultureInfo.InvariantCulture)));
                    }
                    AddIfPresent(g, GpsDirectory.TagAltitude, "GPS · Altitude", exif);
                    AddIfPresent(g, GpsDirectory.TagSpeed, "GPS · Speed", exif);
                    AddIfPresent(g, GpsDirectory.TagDateStamp, "GPS · DateStamp", exif);
                }
            }
        }
        catch (Exception ex)
        {
            exif.Add(new ExifRow("EXIF", $"Could not read the image's metadata: {ex.Message}"));
        }

        return (bmp, exif, dims, gps);
    }

    private static void AddIfPresent(MetadataExtractor.Directory dir, int tag, string label, List<ExifRow> rows)
    {
        var s = dir.GetDescription(tag);
        if (!string.IsNullOrWhiteSpace(s))
        {
            rows.Add(new ExifRow(label, s));
        }
    }
}

public sealed record GalleryItem(string Path, string Name, long SizeBytes, DateTimeOffset Modified, Bitmap? Thumbnail);

public sealed record ExifRow(string Label, string Value);
