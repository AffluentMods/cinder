using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cinder.Core.Analysis;
using Cinder.Core.Evidence;
using Cinder.Search;

namespace Cinder.App.Services;

/// <summary>One indicator hit, shaped for the IOC tool's grid.</summary>
public sealed record IocMatchRow(string Indicator, string Type, string Where, string Location, string At, string Context);

public sealed class IocScanStats
{
    public int Files { get; set; }
    public int FilesHashed { get; set; }
    public int FilesScanned { get; set; }
    public int TimelineEvents { get; set; }
    public int Errors { get; set; }

    /// <summary>
    /// Chunks of forensic containers (E01, AFF4) that could not be decoded during the content
    /// scan and were read as zeros, across all files. When this is not zero the scan is not a
    /// clean negative for those files: an indicator that lay in a damaged chunk cannot have
    /// been found.
    /// </summary>
    public int DamagedChunks { get; set; }

    /// <summary>How many of the scanned files had at least one damaged chunk.</summary>
    public int DamagedFiles { get; set; }

    /// <summary>The files counted in <see cref="DamagedFiles"/> (the first hundred), so a tool can name them.</summary>
    public List<string> DamagedFilePaths { get; } = [];

    /// <summary>
    /// Everything the scan did not look at: unread folders and files, damage, files over a size
    /// limit, and whatever the timeline part passed over. Any of them can hide a match.
    /// </summary>
    public ScanCompleteness Completeness { get; } = new();

    public override string ToString()
    {
        var text = $"{Files:N0} files · {FilesHashed:N0} hashed · {FilesScanned:N0} content-scanned · {TimelineEvents:N0} timeline events · {Errors} errors";
        if (DamagedChunks > 0)
        {
            text += $" · WARNING: {DamagedChunks:N0} damaged chunk{(DamagedChunks == 1 ? "" : "s")} in {DamagedFiles:N0} container{(DamagedFiles == 1 ? "" : "s")} " +
                    "read as zeros — no match there is not proof of absence";
        }
        return text;
    }
}

/// <summary>
/// Runs an IOC list against a folder of evidence four ways at once:
/// <list type="number">
/// <item><b>Hashes</b> — MD5 / SHA-1 / SHA-256 of every file up to the size cap, compared to
/// hash indicators.</item>
/// <item><b>Paths</b>: every text/domain/email/URL indicator matched against the path of each
/// file inside the folder. The folder's own path is not evidence and is never matched.</item>
/// <item><b>Content</b> — the same indicators compiled into a YARA-lite ruleset (ASCII and
/// UTF-16LE forms) and run over file bytes through the Aho-Corasick scanner.</item>
/// <item><b>Timeline</b> — the folder ingested through <see cref="TimelineIngester"/> and each
/// event's summary and user searched, which is where an IP in an event log or a domain in
/// browser history turns up.</item>
/// </list>
/// Everything is bounded: file count, per-file size, rows returned. Reaching a bound, and every
/// file or folder that could not be read, is recorded in <see cref="IocScanStats.Completeness"/>
/// and never thrown, because one unreadable file must not stop a scan of ten thousand.
/// </summary>
public static class IocScanner
{
    /// <summary>The bounds of one scan. Tests use small ones.</summary>
    internal sealed record Limits(
        long HashBytes = 256L * 1024 * 1024, long ContentBytes = 512L * 1024 * 1024, int Files = 200_000);

    /// <summary>
    /// Runs the scan on the thread pool. Enumerating a large tree, building the automaton and
    /// matching file bytes are all CPU- or disk-bound, and the callers are view-model commands
    /// on the UI thread — none of that work may run there.
    /// </summary>
    public static Task<(List<IocMatchRow> Rows, IocScanStats Stats)> ScanAsync(
        IReadOnlyList<Indicator> indicators,
        string folder,
        IProgress<string>? progress,
        int maxRows,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(indicators);
        return Task.Run(() => ScanCoreAsync(indicators, folder, progress, maxRows, Cinder.Imaging.EvidenceOpener.Open, ct), ct);
    }

    /// <summary>The scan itself. <paramref name="open"/> is how a file's content is opened; tests substitute it.</summary>
    internal static async Task<(List<IocMatchRow> Rows, IocScanStats Stats)> ScanCoreAsync(
        IReadOnlyList<Indicator> indicators,
        string folder,
        IProgress<string>? progress,
        int maxRows,
        Func<string, Stream> open,
        CancellationToken ct,
        Limits? limits = null)
    {
        limits ??= new Limits();
        var rows = new List<IocMatchRow>();
        var stats = new IocScanStats();
        if (indicators.Count == 0 || !Directory.Exists(folder))
        {
            return (rows, stats);
        }

        // TryAdd, not ToDictionary: the same digest listed twice must not abort the scan.
        var hashIocs = new Dictionary<string, Indicator>(StringComparer.OrdinalIgnoreCase);
        foreach (var hash in indicators.Where(i => i.IsHash))
        {
            hashIocs.TryAdd(hash.Value, hash);
        }
        var textIocs = indicators.Where(i => !i.IsHash).ToList();

        // ---- files: paths, hashes, content ----
        var ruleset = textIocs.Count > 0 ? BuildRuleset(textIocs) : null;
        var files = EvidenceFolder.Files(folder, stats.Completeness, ct).Take(limits.Files + 1).ToList();
        if (files.Count > limits.Files)
        {
            files.RemoveAt(limits.Files);
            stats.Completeness.Add(ScanGapKind.LimitReached, folder,
                $"holds more than {limits.Files:N0} files; only the first {limits.Files:N0} were checked. Scan its subfolders one at a time to reach the rest");
        }
        stats.Files = files.Count;
        var pathIocs = textIocs.ConvertAll(i => (Ioc: i, Needle: PathNeedle(i.Value)));
        var unread = new HashSet<string>(StringComparer.Ordinal);
        void Unread(string file, Exception ex)
        {
            // Hashing and searching the same file can both fail; it is still one file.
            if (unread.Add(file))
            {
                stats.Errors++;
                stats.Completeness.Add(ScanGapKind.UnreadFile, file, ex.Message);
            }
        }
        var (tooBigToHash, tooBigToSearch) = (0, 0);

        var n = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= maxRows) break;
            if ((++n & 63) == 0) progress?.Report($"files {n:N0}/{files.Count:N0} · {rows.Count:N0} hits");

            var inside = "/" + Path.GetRelativePath(folder, file).Replace('\\', '/');
            foreach (var (ioc, needle) in pathIocs)
            {
                if (inside.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    rows.Add(new IocMatchRow(ioc.Value, ioc.Type.ToString(), "path", file, "", Path.GetFileName(file)));
                }
            }

            long size;
            try { size = new FileInfo(file).Length; }
            catch (Exception ex) { Unread(file, ex); continue; }

            if (hashIocs.Count > 0 && size > limits.HashBytes)
            {
                tooBigToHash++;
            }
            else if (hashIocs.Count > 0)
            {
                try
                {
                    var (md5, sha1, sha256) = await HashAsync(file, ct);
                    stats.FilesHashed++;
                    foreach (var h in new[] { md5, sha1, sha256 })
                    {
                        if (hashIocs.TryGetValue(h, out var ioc))
                        {
                            rows.Add(new IocMatchRow(ioc.Value, ioc.Type.ToString(), "hash", file, "", $"{ioc.Type} matches file digest"));
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Unread(file, ex); }
            }

            if (ruleset is not null && size > limits.ContentBytes)
            {
                tooBigToSearch++;
            }
            else if (ruleset is not null && size > 0)
            {
                // Kept outside the try: damage met before a read error is still damage.
                var info = new YaraLiteScanInfo();
                try
                {
                    // Opened through the evidence opener, so an E01 / AFF4 / VHD is scanned as
                    // the media inside it — and reports the chunks it could not decode.
                    await using var content = open(file);
                    await foreach (var m in ruleset.ScanAsync(content, file, YaraLiteRuleset.DefaultBufferSize, info, ct))
                    {
                        if (rows.Count >= maxRows) break;
                        var ioc = textIocs[int.Parse(m.RuleName["ioc_".Length..], CultureInfo.InvariantCulture)];
                        rows.Add(new IocMatchRow(ioc.Value, ioc.Type.ToString(), "content", file,
                            "0x" + m.Offset.ToString("X", CultureInfo.InvariantCulture),
                            m.Identifier == "$w" ? "UTF-16LE" : "ASCII"));
                    }
                    stats.FilesScanned++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Unread(file, ex); }

                if (info.DamagedChunks > 0)
                {
                    stats.DamagedChunks += info.DamagedChunks;
                    stats.DamagedFiles++;
                    stats.Completeness.Add(ScanGapKind.Damaged, file, "part of this image could not be decoded and was read as zeros", info.DamagedChunks);
                    if (stats.DamagedFilePaths.Count < 100)
                    {
                        stats.DamagedFilePaths.Add(file);
                    }
                }
            }
        }

        void NoteTooBig(int count, long limit, string what)
        {
            if (count > 0)
            {
                stats.Completeness.Add(ScanGapKind.LimitReached, count == 1 ? "1 file" : $"{count:N0} files",
                    $"larger than {limit / (1024 * 1024):N0} MB and not {what}");
            }
        }
        NoteTooBig(tooBigToHash, limits.HashBytes, "hashed");
        NoteTooBig(tooBigToSearch, limits.ContentBytes, "searched for text");

        // ---- timeline ----
        if (textIocs.Count > 0 && rows.Count < maxRows)
        {
            progress?.Report("ingesting timeline…");
            var timeline = new SuperTimeline();
            var ingest = new IngestStats { KnownUnread = unread };
            await TimelineIngester.IngestFilesAsync(timeline, files, ingest, null, ct);
            stats.Errors += (int)ingest.Completeness.Count(ScanGapKind.UnreadFile);
            stats.Completeness.Merge(ingest.Completeness);

            stats.TimelineEvents = timeline.Count;
            foreach (var e in timeline.Range(DateTimeOffset.MinValue, DateTimeOffset.MaxValue))
            {
                if (rows.Count >= maxRows) break;
                foreach (var ioc in textIocs)
                {
                    if (e.Summary.Contains(ioc.Value, StringComparison.OrdinalIgnoreCase) ||
                        (e.User?.Contains(ioc.Value, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        rows.Add(new IocMatchRow(ioc.Value, ioc.Type.ToString(), "timeline", e.Source,
                            e.Timestamp.ToString("u", CultureInfo.InvariantCulture), e.Summary));
                    }
                }
            }
        }

        return (rows, stats);
    }

    /// <summary>
    /// How an indicator is looked for in a path: either slash matches either slash, and a drive
    /// letter is dropped, because the evidence is mounted or collected somewhere else than on
    /// the drive it came from (<c>C:\Users\x</c> is <c>C\Users\x</c> in a triage folder).
    /// </summary>
    private static string PathNeedle(string value)
    {
        var s = value.Replace('\\', '/');
        return s.Length > 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] == '/' ? s[2..] : s;
    }

    /// <summary>One rule per indicator, ASCII and UTF-16LE forms, so both a log line and a registry value hit.</summary>
    private static YaraLiteRuleset BuildRuleset(IReadOnlyList<Indicator> textIocs)
    {
        var rules = new List<YaraLiteRule>(textIocs.Count);
        for (int i = 0; i < textIocs.Count; i++)
        {
            var v = textIocs[i].Value;
            rules.Add(new YaraLiteRule
            {
                Name = "ioc_" + i.ToString(CultureInfo.InvariantCulture),
                Strings =
                [
                    // Both forms are case-insensitive at any length: "Evil.Example" in a log
                    // and "EVIL.EXAMPLE" in a registry value are the same indicator.
                    new YaraLiteString { Identifier = "$a", Pattern = Encoding.UTF8.GetBytes(v), NoCase = true, Text = v },
                    new YaraLiteString { Identifier = "$w", Pattern = Encoding.Unicode.GetBytes(v), NoCase = true, Text = v },
                ],
                Condition = "any of them",
            });
        }
        return YaraLiteRuleset.Compile(rules);
    }

    private static async Task<(string Md5, string Sha1, string Sha256)> HashAsync(string path, CancellationToken ct)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        var buffer = new byte[1 << 16];
        while (true)
        {
            var n = await fs.ReadAsync(buffer, ct);
            if (n == 0) break;
            md5.AppendData(buffer, 0, n);
            sha1.AppendData(buffer, 0, n);
            sha256.AppendData(buffer, 0, n);
        }
        return (Convert.ToHexStringLower(md5.GetHashAndReset()),
                Convert.ToHexStringLower(sha1.GetHashAndReset()),
                Convert.ToHexStringLower(sha256.GetHashAndReset()));
    }
}
