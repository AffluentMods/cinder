using System.Collections.ObjectModel;
using System.Text;
using Cinder.App.Services;
using Cinder.Core.Custody;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// STRINGS — extract printable ASCII / UTF-16 strings from a file.
// =====================================================================================

public sealed partial class StringsTool
{
    /// <summary>Full result set from the last scan. Filtered into <see cref="Hits"/> by the UI.</summary>
    private readonly List<StringHit> _all = new();

    /// <summary>What's actually shown in the DataGrid — already filtered by search + gibberish toggles.</summary>
    public ObservableCollection<StringHit> Hits { get; } = new();

    [ObservableProperty] private string? _path;
    [ObservableProperty] private int _minLength = 6;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _statusLine;

    /// <summary>Live filter — re-applies as the user types. Meaning depends on <see cref="FilterMode"/>.</summary>
    [ObservableProperty] private string? _filter;

    /// <summary>Hide strings that look like compressed-byte coincidence — no letters, mostly punctuation.</summary>
    [ObservableProperty] private bool _hideGibberish = true;

    /// <summary>One-line callout above the result grid if the file looks like a container (ZIP, gzip, etc).</summary>
    [ObservableProperty] private string? _containerHint;

    /// <summary>
    /// How <see cref="Filter"/> is applied: a plain substring, a .NET regex, or one of the
    /// <see cref="Cinder.Core.Analysis.FeatureExtractor"/> presets (emails, URLs, IPs, card
    /// numbers, wallet addresses, credential-shaped tokens). The presets are the
    /// bulk_extractor-style "what identifiers are in this blob" pass every triage starts with.
    /// </summary>
    [ObservableProperty] private FilterModeOption _filterMode = FilterModeOption.Substring;

    public IReadOnlyList<FilterModeOption> FilterModes { get; } =
    [
        FilterModeOption.Substring,
        FilterModeOption.Regex,
        .. Cinder.Core.Analysis.FeatureExtractor.Presets.Select(p => new FilterModeOption(p.Id, p.Name, p.Description)),
    ];

    /// <summary>Set when the current regex fails to compile; shown instead of a silent empty grid.</summary>
    [ObservableProperty] private string? _filterError;

    partial void OnFilterChanged(string? value) => Reproject();
    partial void OnHideGibberishChanged(bool value) => Reproject();
    partial void OnFilterModeChanged(FilterModeOption value) => Reproject();

    /// <summary>Writes the currently shown hits (after filter + gibberish toggle) to CSV or JSON.</summary>
    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        if (Hits.Count == 0) return;
        var ext = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ? "json" : "csv";
        var path = await ToolDialog.SaveFileAsync($"Export strings as {ext.ToUpperInvariant()}", $"strings-export.{ext}", ext);
        if (string.IsNullOrEmpty(path)) return;

        var snapshot = Hits.Cast<object>().ToList();
        try
        {
            var written = await Task.Run(() =>
            {
                if (ext == "json")
                {
                    using var fs = File.Create(path);
                    return Cinder.Core.Export.TabularExporter.WriteJson(snapshot, fs);
                }
                using var w = new StreamWriter(path, append: false, Encoding.UTF8);
                return Cinder.Core.Export.TabularExporter.WriteCsv(snapshot, w);
            }, ct);
            StatusLine = $"Exported {written:N0} strings → {path}";
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.DataExported, new
            {
                Tool = "strings",
                Format = ext,
                Path = path,
                Rows = written,
                Evidence = Path,
                Mode = FilterMode.Id,
                Filter,
            }, ct);
        }
        catch (Exception ex)
        {
            StatusLine = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PickAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Pick a file to extract strings from");
        if (string.IsNullOrEmpty(path)) return;
        Path = path;
        await RunAsync(ct);
    }

    /// <summary>Strings kept per scan. Reaching it is reported with how far into the file the scan got.</summary>
    private const int MaxStrings = 50_000;

    /// <summary>Incremented per scan, so a slower earlier scan cannot add its strings to a newer file.</summary>
    private int _scanSerial;

    /// <summary>Set when the last scan stopped at <see cref="MaxStrings"/>: (offset reached, file length).</summary>
    private (long Offset, long Length)? _stoppedAt;

    [RelayCommand]
    private async Task RunAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(Path)) return;
        var serial = ++_scanSerial;
        var path = Path;
        _all.Clear();
        Hits.Clear();
        ContainerHint = null;
        _stoppedAt = null;
        IsLoading = true;
        StatusLine = "Scanning…";
        try
        {
            var hint = await Task.Run(() => DetectContainer(path), ct);
            var minLen = Math.Max(3, MinLength);
            var (hits, stoppedAt) = await Task.Run(() => Extract(path, minLen, ct), ct);
            if (serial != _scanSerial)
            {
                // Another file was picked (or a re-scan started) while this one ran.
                return;
            }
            ContainerHint = hint;
            _stoppedAt = stoppedAt;
            _all.AddRange(hits);
            Reproject();
        }
        catch (OperationCanceledException)
        {
            if (serial == _scanSerial) StatusLine = "Stopped.";
        }
        catch (Exception ex)
        {
            if (serial == _scanSerial) StatusLine = $"Could not read {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
        finally
        {
            if (serial == _scanSerial) IsLoading = false;
        }
    }

    /// <summary>Rebuild <see cref="Hits"/> from <see cref="_all"/> using the current filter/gibberish toggle.</summary>
    private void Reproject()
    {
        Hits.Clear();
        FilterError = null;
        var needle = (Filter ?? "").Trim();
        var hideJunk = HideGibberish;

        // Build one predicate up front so the per-row loop stays a single call.
        Func<string, bool> accept;
        if (FilterMode == FilterModeOption.Regex)
        {
            if (needle.Length == 0)
            {
                accept = static _ => true;
            }
            else
            {
                try
                {
                    var rx = new System.Text.RegularExpressions.Regex(
                        needle,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(250));
                    accept = v =>
                    {
                        try { return rx.IsMatch(v); }
                        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
                    };
                }
                catch (ArgumentException ex)
                {
                    FilterError = $"Invalid regex: {ex.Message}";
                    StatusLine = BuildStatus();
                    return;
                }
            }
        }
        else if (FilterMode == FilterModeOption.Substring)
        {
            accept = needle.Length == 0
                ? static _ => true
                : v => v.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }
        else
        {
            var preset = Cinder.Core.Analysis.FeatureExtractor.Find(FilterMode.Id);
            if (preset is null)
            {
                accept = static _ => true;
            }
            else if (needle.Length == 0)
            {
                accept = preset.IsMatch;
            }
            else
            {
                // Preset AND substring: "emails containing example.com".
                accept = v => preset.IsMatch(v) && v.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        var shown = 0;
        foreach (var h in _all)
        {
            if (hideJunk && IsGibberish(h.Value))
            {
                continue;
            }
            if (!accept(h.Value))
            {
                continue;
            }
            Hits.Add(h);
            if (++shown >= MaxStrings) break;
        }
        StatusLine = BuildStatus();
    }

    private string BuildStatus()
    {
        if (_all.Count == 0)
        {
            return "No readable text of that length in this file. Try a smaller minimum length.";
        }
        var counts = Hits.Count == _all.Count
            ? $"{_all.Count:N0} string{(_all.Count == 1 ? "" : "s")} found."
            : $"{Hits.Count:N0} of {_all.Count:N0} strings match the filter.";
        if (_stoppedAt is { } stop)
        {
            // Said every time: an unqualified "50,000 strings" reads as "that is all there is".
            var percent = stop.Length > 0 ? 100.0 * stop.Offset / stop.Length : 0;
            counts += $" The scan stopped at the {MaxStrings:N0}-string limit, at offset 0x{stop.Offset:X} ({percent:0.#}% of the file); the rest was not scanned. Raise the minimum length to reach further.";
        }
        return counts;
    }

    /// <summary>
    /// A string looks like "gibberish" — i.e. compressed-byte coincidence — when it contains no
    /// ASCII letter, OR when more than two-thirds of its characters are punctuation/symbol. Plain
    /// English words like "Hello" pass; random four-byte ASCII runs like ":*eJ" or "y'Hn-" fail.
    /// </summary>
    internal static bool IsGibberish(string s)
    {
        int letters = 0, punctuationOrSymbol = 0;
        foreach (var c in s)
        {
            if (char.IsLetter(c)) letters++;
            else if (char.IsPunctuation(c) || char.IsSymbol(c)) punctuationOrSymbol++;
        }
        if (letters == 0) return true;
        // 7+ chars: looser threshold (compressed runs of that length are rare anyway).
        var punctRatio = (double)punctuationOrSymbol / s.Length;
        if (s.Length <= 6)
        {
            return letters < 3 || punctRatio > 0.4;
        }
        return punctRatio > 0.55;
    }

    /// <summary>
    /// Sniffs the first few bytes to identify common container formats. Returns null if the file
    /// doesn't look like a known container. The caller surfaces this as a banner so users opening
    /// a .docx / .zip / .tar.gz aren't confused when they see only metadata strings.
    /// </summary>
    internal static string? DetectContainer(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> head = stackalloc byte[8];
            var n = fs.Read(head);
            if (n < 4) return null;

            // ZIP — also covers .docx / .xlsx / .pptx / .jar / .apk / .epub / .odt.
            if (head[0] == 0x50 && head[1] == 0x4B && (head[2] == 0x03 || head[2] == 0x05 || head[2] == 0x07))
            {
                var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
                return ext switch
                {
                    ".docx" or ".docm" => "This is a Word document (a ZIP container). The strings shown are the container's internal filenames — the actual body text lives inside compressed streams. Try the Documents tool to read the content.",
                    ".xlsx" or ".xlsm" => "This is an Excel workbook (a ZIP container). Cell text lives inside compressed streams. Try a dedicated XLSX viewer for the cell data.",
                    ".pptx" => "This is a PowerPoint file (a ZIP container). Slide text lives inside compressed streams.",
                    ".jar" or ".apk" => "This is a JAR/APK (ZIP). Strings shown are container metadata — extract first to read class/code strings.",
                    ".epub" or ".odt" or ".ods" or ".odp" => "This is an OpenDocument / EPUB (ZIP container). Use a dedicated viewer for the document body.",
                    _ => "This file is a ZIP container. The strings shown are filenames + central-directory metadata, not the compressed contents.",
                };
            }
            // gzip
            if (head[0] == 0x1F && head[1] == 0x8B)
            {
                return "This file is gzip-compressed. Strings shown are gzip headers; the body is compressed.";
            }
            // bzip2
            if (head[0] == 0x42 && head[1] == 0x5A && head[2] == 0x68)
            {
                return "This file is bzip2-compressed. Strings shown are bzip2 headers; the body is compressed.";
            }
            // xz
            if (head[0] == 0xFD && head[1] == 0x37 && head[2] == 0x7A && head[3] == 0x58 && head[4] == 0x5A)
            {
                return "This file is xz-compressed. Strings shown are xz headers; the body is compressed.";
            }
            // 7-Zip
            if (head[0] == 0x37 && head[1] == 0x7A && head[2] == 0xBC && head[3] == 0xAF && head[4] == 0x27 && head[5] == 0x1C)
            {
                return "This file is a 7z archive. Strings shown are archive metadata; entries are compressed.";
            }
            // RAR
            if (head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21)
            {
                return "This file is a RAR archive. Strings shown are archive metadata; entries are compressed.";
            }
            // PDF (not compressed end-to-end but content is largely DEFLATE-streamed)
            if (head[0] == 0x25 && head[1] == 0x50 && head[2] == 0x44 && head[3] == 0x46)
            {
                return "This is a PDF. Most body text is wrapped in compressed streams — strings shown include object dictionaries and uncompressed metadata only.";
            }
            // ELF / Mach-O / PE — informational, not blocking.
            if (head[0] == 0x7F && head[1] == 0x45 && head[2] == 0x4C && head[3] == 0x46)
            {
                return "This is a Linux ELF binary. Look for hardcoded URLs, debug symbols, and API names in the strings below.";
            }
            if (head[0] == 0x4D && head[1] == 0x5A)
            {
                return "This is a Windows PE executable. Look for hardcoded URLs, imports, and embedded resources in the strings below.";
            }
        }
        catch
        {
            // Unreadable file — let the main scan surface the error.
        }
        return null;
    }

    private static (List<StringHit> Hits, (long Offset, long Length)? StoppedAt) Extract(string path, int minLen, CancellationToken ct)
    {
        var results = new List<StringHit>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        Span<byte> buf = stackalloc byte[1 << 16];
        long pos = 0;
        var asciiSb = new StringBuilder();
        long asciiStart = 0;
        var utf16Sb = new StringBuilder();
        long utf16Start = 0;
        bool utf16High = false;

        int read;
        while ((read = fs.Read(buf)) > 0 && results.Count < MaxStrings)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < read; i++)
            {
                var b = buf[i];
                // ASCII printable
                if (b is >= 0x20 and < 0x7F)
                {
                    if (asciiSb.Length == 0) asciiStart = pos + i;
                    asciiSb.Append((char)b);
                }
                else
                {
                    if (asciiSb.Length >= minLen)
                    {
                        results.Add(new StringHit(asciiStart, "ASCII", asciiSb.ToString()));
                    }
                    asciiSb.Clear();
                }

                // UTF-16LE: simple heuristic — printable ASCII followed by 0x00.
                if (utf16High)
                {
                    if (b == 0)
                    {
                        // valid 16-bit char already consumed
                    }
                    else
                    {
                        if (utf16Sb.Length >= minLen)
                        {
                            results.Add(new StringHit(utf16Start, "UTF-16LE", utf16Sb.ToString()));
                        }
                        utf16Sb.Clear();
                    }
                    utf16High = false;
                }
                else
                {
                    if (b is >= 0x20 and < 0x7F)
                    {
                        if (utf16Sb.Length == 0) utf16Start = pos + i;
                        utf16Sb.Append((char)b);
                        utf16High = true;
                    }
                    else
                    {
                        if (utf16Sb.Length >= minLen)
                        {
                            results.Add(new StringHit(utf16Start, "UTF-16LE", utf16Sb.ToString()));
                        }
                        utf16Sb.Clear();
                    }
                }
            }
            pos += read;
        }
        if (asciiSb.Length >= minLen) results.Add(new StringHit(asciiStart, "ASCII", asciiSb.ToString()));
        if (utf16Sb.Length >= minLen) results.Add(new StringHit(utf16Start, "UTF-16LE", utf16Sb.ToString()));
        // Stopped early only if the limit was hit with file still unread.
        (long, long)? stoppedAt = results.Count >= MaxStrings && pos < fs.Length ? (pos, fs.Length) : null;
        return (results, stoppedAt);
    }
}

public sealed record StringHit(long Offset, string Encoding, string Value);

/// <summary>One entry in the Strings tool's filter-mode picker.</summary>
public sealed record FilterModeOption(string Id, string Label, string Description)
{
    public static readonly FilterModeOption Substring = new("substring", "Contains text", "Case-insensitive substring");
    public static readonly FilterModeOption Regex = new("regex", "Regex", ".NET regular expression, case-insensitive");
    public override string ToString() => Label;
}
