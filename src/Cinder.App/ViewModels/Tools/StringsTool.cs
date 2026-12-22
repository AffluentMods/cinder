using System.Collections.ObjectModel;
using System.Text;
using Cinder.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// STRINGS: extract printable ASCII / UTF-16 strings from a file.
// =====================================================================================

public sealed partial class StringsTool
{
    /// <summary>Every string from the last scan. Replaced, never changed in place, so a filter running in the background can read it.</summary>
    private IReadOnlyList<StringHit> _all = [];

    private readonly BulkCollection<StringHit> _hits = new();

    /// <summary>What the grid shows: the strings that pass the filter.</summary>
    public ObservableCollection<StringHit> Hits => _hits;

    [ObservableProperty] private string? _path;
    [ObservableProperty] private int _minLength = 6;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _statusLine;

    /// <summary>Live filter, applied as the user types. Meaning depends on <see cref="FilterMode"/>.</summary>
    [ObservableProperty] private string? _filter;

    /// <summary>
    /// Hide strings that look like chance: no letters, mostly punctuation. Applies only while no
    /// filter is set. A card number, a date or an address has no letters either, and an examiner
    /// who asks for those must not have them taken away by a tidiness setting.
    /// </summary>
    [ObservableProperty] private bool _hideGibberish = true;

    /// <summary>One-line callout above the result grid if the file looks like a container (ZIP, gzip, etc).</summary>
    [ObservableProperty] private string? _containerHint;

    /// <summary>
    /// How <see cref="Filter"/> is applied: a plain substring, a .NET regex, or one of the
    /// <see cref="Cinder.Core.Analysis.FeatureExtractor"/> presets (emails, URLs, IPs, card
    /// numbers, wallet addresses, credential-shaped tokens).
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

    partial void OnFilterChanged(string? value) => StartFilter();
    partial void OnHideGibberishChanged(bool value) => StartFilter();
    partial void OnFilterModeChanged(FilterModeOption value) => StartFilter();

    /// <summary>Writes the currently shown hits (after the filter) to CSV or JSON.</summary>
    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        await FilterTask;   // export what the filter box says, not what it said a moment ago
        if (Hits.Count == 0) return;
        var rows = Hits.Cast<object>().ToList();
        if (await ToolExport.SaveRowsAsync(Id, "strings-export", format, rows, ct, ExportSource(), ExportCase) is { } status)
        {
            StatusLine = status;
        }
    }

    internal ToolExport.Source ExportSource()
    {
        var notice = string.Join(" ", new[] { CoverageNotice, _filterGap }.Where(s => s is not null));
        return new ToolExport.Source(Title, Path, notice.Length == 0 ? null : notice, Coverage,
            new { Mode = FilterMode.Id, Filter, HideGibberish, MinLength });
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
    internal const int MaxStrings = 50_000;

    /// <summary>
    /// Longest single string kept. A longer run is shown as several, end to end, so a file that
    /// is one endless line cannot fill memory.
    /// </summary>
    internal const int MaxRun = 65_536;

    /// <summary>Incremented per scan, so a slower earlier scan cannot add its strings to a newer file.</summary>
    private int _scanSerial;

    private CancellationTokenSource? _scan;

    /// <summary>Stops the scan that is running, whichever button started it.</summary>
    [RelayCommand]
    private void Stop() => _scan?.Cancel();

    [RelayCommand]
    private async Task RunAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(Path)) return;
        // The scan belongs to the case it started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        var serial = ++_scanSerial;
        _scan?.Cancel();
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _scan = scan;
        var path = Path;
        var minLen = Math.Max(3, MinLength);
        _all = [];
        _hits.ReplaceAll([]);
        _filterGap = null;
        ReleaseResults();
        SetCoverage(null);
        ContainerHint = null;
        IsLoading = true;
        StatusLine = "Scanning…";
        var detail = new { MinLength = minLen };
        try
        {
            var (hint, found) = await Task.Run(() =>
            {
                using var source = Cinder.Imaging.EvidenceOpener.Open(path);
                return (source is FileStream ? DetectContainer(path) : InsideImage, Extract(source, minLen, scan.Token));
            }, scan.Token);
            if (serial != _scanSerial)
            {
                // Another file was picked (or a re-scan started) while this one ran.
                await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, "superseded", rows: 0, detail: detail);
                return;
            }
            var coverage = found.Coverage(path);
            ContainerHint = hint;
            _all = found.Hits;
            TieResultsTo(custodyCase);
            SetCoverage(coverage);
            IsLoading = false;
            StartFilter();
            await FilterTask;
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, "completed", rows: found.Hits.Count,
                truncated: !coverage.IsComplete, detail: detail, coverage: coverage);
        }
        catch (OperationCanceledException)
        {
            if (serial == _scanSerial) StatusLine = "Stopped. The scan did not finish, so no strings are shown.";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, serial == _scanSerial ? "stopped" : "superseded", rows: 0, detail: detail);
        }
        catch (Exception ex)
        {
            if (serial == _scanSerial) StatusLine = $"Could not read {System.IO.Path.GetFileName(path)}: {ex.Message}";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, "failed", rows: 0, reason: ex.Message, detail: detail);
        }
        finally
        {
            if (serial == _scanSerial)
            {
                IsLoading = false;
                _scan = null;
            }
        }
    }

    internal const string InsideImage =
        "This is a disk image, so the strings are the ones on the disk inside it, and offsets count from the start of that disk rather than of this file.";

    /// <summary>
    /// Whether an offset in the results is an offset in the file itself, which is what the Hex
    /// Viewer shows. When it is not, the status line says so and nothing is opened.
    /// </summary>
    internal bool CanShowInHex()
    {
        if (ContainerHint != InsideImage)
        {
            return true;
        }
        StatusLine = "That offset is inside the disk image, and the Hex Viewer shows the image file itself, so there is no matching place to jump to.";
        return false;
    }

    // ---- filtering -------------------------------------------------------------------------

    /// <summary>Up to this many strings a plain filter is applied at once; above it, off the UI thread after a short pause.</summary>
    private const int ImmediateFilterRows = 2_000;

    /// <summary>A pattern that has been too slow for this many strings is given up on.</summary>
    internal const int MaxSlowStrings = 20;

    private CancellationTokenSource? _filterRun;

    /// <summary>What the last filter could not decide, or null when it tested every string.</summary>
    private string? _filterGap;

    /// <summary>The filter that is being applied, or a finished task. Export and the tests wait for it.</summary>
    internal Task FilterTask { get; private set; } = Task.CompletedTask;

    private void StartFilter()
    {
        _filterRun?.Cancel();
        var all = _all;
        var needle = (Filter ?? "").Trim();
        var mode = FilterMode;
        if (BuildTest(mode, needle, out var error) is not { } test)
        {
            FilterError = error;
            _filterGap = null;
            _hits.ReplaceAll([]);
            StatusLine = "The pattern is not valid, so nothing is shown.";
            FilterTask = Task.CompletedTask;
            return;
        }
        FilterError = null;
        var filtering = needle.Length > 0 || (mode != FilterModeOption.Regex && mode != FilterModeOption.Substring);
        var hideNoise = HideGibberish && !filtering;
        if (all.Count <= ImmediateFilterRows && mode != FilterModeOption.Regex)
        {
            Show(Apply(all, test, hideNoise, CancellationToken.None), all.Count, filtering);
            FilterTask = Task.CompletedTask;
            return;
        }
        var run = _filterRun = new CancellationTokenSource();
        FilterTask = FilterAsync();

        async Task FilterAsync()
        {
            try
            {
                await Task.Delay(180, run.Token);
                var result = await Task.Run(() => Apply(all, test, hideNoise, run.Token), run.Token);
                if (!run.IsCancellationRequested)
                {
                    Show(result, all.Count, filtering);
                }
            }
            catch (OperationCanceledException)
            {
                // The filter changed again; the newer one shows its own result.
            }
        }
    }

    private void Show(FilterResult result, int total, bool filtering)
    {
        _hits.ReplaceAll(result.Shown);
        _filterGap = result.DescribeGap();
        if (!IsLoading)
        {
            StatusLine = Describe(result, total, filtering);
        }
    }

    /// <summary>The test for one string, or null with the reason when the pattern is not a valid one. The test may time out.</summary>
    internal static Func<string, bool>? BuildTest(FilterModeOption mode, string needle, out string? error)
    {
        error = null;
        if (mode == FilterModeOption.Regex)
        {
            if (needle.Length == 0)
            {
                return static _ => true;
            }
            try
            {
                return CompilePattern(needle).IsMatch;
            }
            catch (ArgumentException ex)
            {
                error = $"Invalid regex: {ex.Message}";
                return null;
            }
        }
        Func<string, bool> contains = needle.Length == 0
            ? static _ => true
            : v => v.Contains(needle, StringComparison.OrdinalIgnoreCase);
        if (mode == FilterModeOption.Substring || Cinder.Core.Analysis.FeatureExtractor.Find(mode.Id) is not { } preset)
        {
            return contains;
        }
        // Preset AND substring: "emails containing example.com". The pattern is used directly, so
        // a string it takes too long over is counted instead of being called "no match".
        return v =>
        {
            if (!contains(v))
            {
                return false;
            }
            foreach (System.Text.RegularExpressions.Match m in preset.Pattern.Matches(v))
            {
                if (preset.Validate is null || preset.Validate(m.Value))
                {
                    return true;
                }
            }
            return false;
        };
    }

    /// <summary>
    /// The examiner's pattern. The engine that cannot backtrack is used when the pattern allows
    /// it, because no input can make it slow; lookarounds and back references need the other one.
    /// </summary>
    private static System.Text.RegularExpressions.Regex CompilePattern(string pattern)
    {
        const System.Text.RegularExpressions.RegexOptions Options =
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant;
        var limit = TimeSpan.FromMilliseconds(250);
        try
        {
            return new(pattern, Options | System.Text.RegularExpressions.RegexOptions.NonBacktracking, limit);
        }
        catch (NotSupportedException)
        {
            return new(pattern, Options, limit);
        }
    }

    /// <summary>The strings to show, and what is not among them and why.</summary>
    internal sealed record FilterResult(List<StringHit> Shown, int Noise, int TooSlow, int Untested)
    {
        public string? DescribeGap() => (TooSlow, Untested) switch
        {
            (0, 0) => null,
            (_, 0) => $"{TooSlow:N0} string{(TooSlow == 1 ? "" : "s")} took too long to test against this pattern and may or may not match.",
            _ => $"This pattern is too slow: it was given up on after {TooSlow:N0} strings it could not decide, and {Untested:N0} strings were not tested. Use a simpler pattern.",
        };
    }

    internal static FilterResult Apply(IReadOnlyList<StringHit> all, Func<string, bool> test, bool hideNoise, CancellationToken ct)
    {
        var shown = new List<StringHit>();
        var (noise, slow) = (0, 0);
        for (var i = 0; i < all.Count; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }
            var hit = all[i];
            if (hideNoise && IsGibberish(hit.Value))
            {
                noise++;
                continue;
            }
            try
            {
                if (test(hit.Value))
                {
                    shown.Add(hit);
                }
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                ct.ThrowIfCancellationRequested();
                if (++slow >= MaxSlowStrings)
                {
                    return new FilterResult(shown, noise, slow, all.Count - i - 1);
                }
            }
        }
        return new FilterResult(shown, noise, slow, 0);
    }

    internal static string Describe(FilterResult result, int total, bool filtering)
    {
        if (total == 0)
        {
            return "No readable text of that length in this file. Try a smaller minimum length.";
        }
        var text = filtering ? $"{result.Shown.Count:N0} of {total:N0} strings match the filter."
            : result.Noise > 0 ? $"{result.Shown.Count:N0} of {total:N0} strings shown; {result.Noise:N0} that look like chance are hidden by \"Hide gibberish\"."
            : $"{total:N0} string{(total == 1 ? "" : "s")} found.";
        return result.DescribeGap() is { } gap ? $"{text} {gap}" : text;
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

    /// <summary>What one scan found, and how much of the source it covers.</summary>
    internal sealed record Extraction(List<StringHit> Hits, long Reached, long Length, bool Stopped, int Split, int DamagedChunks)
    {
        public Cinder.Core.Evidence.ScanCompleteness Coverage(string path)
        {
            var coverage = new Cinder.Core.Evidence.ScanCompleteness();
            var name = System.IO.Path.GetFileName(path);
            if (DamagedChunks > 0)
            {
                coverage.Add(Cinder.Core.Evidence.ScanGapKind.Damaged, path, "part of this image could not be decoded and was read as zeros", DamagedChunks);
            }
            if (Stopped)
            {
                var percent = Length > 0 ? 100.0 * Reached / Length : 0;
                coverage.Add(Cinder.Core.Evidence.ScanGapKind.LimitReached, name,
                    $"the scan stopped at the {MaxStrings:N0}-string limit, at offset 0x{Reached:X} ({percent:0.#}% of the file); the rest was not scanned. Raise the minimum length to reach further");
            }
            if (Split > 0)
            {
                coverage.Add(Cinder.Core.Evidence.ScanGapKind.LimitReached, name,
                    $"{Split:N0} string{(Split == 1 ? "" : "s")} longer than {MaxRun:N0} characters {(Split == 1 ? "is" : "are")} shown in pieces, so a filter cannot match across two pieces");
            }
            return coverage;
        }
    }

    /// <summary>One run of readable characters being collected.</summary>
    private sealed class Run(string encoding, int minLen, int maxRun, List<StringHit> results)
    {
        private readonly StringBuilder _text = new();
        private long _start;
        private bool _continued;

        public int Split { get; private set; }

        public void Add(byte c, long at)
        {
            if (_text.Length == 0) _start = at;
            _text.Append((char)c);
            if (_text.Length >= maxRun)
            {
                if (!_continued) Split++;
                _continued = true;
                Emit();
            }
        }

        public void End()
        {
            if (_text.Length >= minLen || (_continued && _text.Length > 0))
            {
                Emit();
            }
            _text.Clear();
            _continued = false;
        }

        private void Emit()
        {
            results.Add(new StringHit(_start, encoding, _text.ToString()));
            _text.Clear();
        }
    }

    private static bool IsReadable(byte b) => b is >= 0x20 and < 0x7F;

    /// <summary>
    /// Every run of readable ASCII, and of ASCII stored as UTF-16LE (each character followed by
    /// a zero byte), at least <paramref name="minLen"/> long. UTF-16 text can start at an even
    /// or an odd offset, and the byte before it can itself be readable, so the two alignments
    /// are followed separately: a pair of bytes only ever ends or extends the run it lines up with.
    /// </summary>
    internal static Extraction Extract(Stream source, int minLen, CancellationToken ct, int maxStrings = MaxStrings, int maxRun = MaxRun)
    {
        var results = new List<StringHit>();
        var ascii = new Run("ASCII", minLen, maxRun, results);
        Run[] wide = [new Run("UTF-16LE", minLen, maxRun, results), new Run("UTF-16LE", minLen, maxRun, results)];
        var buffer = new byte[1 << 16];
        long pos = 0;
        byte previous = 0;
        int read;
        while (results.Count < maxStrings && (read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++, pos++)
            {
                var b = buffer[i];
                if (IsReadable(b))
                {
                    ascii.Add(b, pos);
                }
                else
                {
                    ascii.End();
                }
                if (pos > 0)
                {
                    var run = wide[(pos - 1) & 1];
                    if (b == 0 && IsReadable(previous))
                    {
                        run.Add(previous, pos - 1);
                    }
                    else
                    {
                        run.End();
                    }
                }
                previous = b;
            }
        }
        ascii.End();
        wide[0].End();
        wide[1].End();
        // Stopped early only if the limit was hit with part of the source still unread.
        var stopped = results.Count >= maxStrings && pos < source.Length;
        return new Extraction(results, pos, source.Length, stopped, ascii.Split + wide[0].Split + wide[1].Split,
            (source as Cinder.Imaging.IEvidenceDamageSource)?.DamagedChunks.Count ?? 0);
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
