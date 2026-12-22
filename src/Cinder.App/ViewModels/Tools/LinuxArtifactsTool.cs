using System.Globalization;
using System.Text;
using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class LinuxArtifactsTool
{
    /// <summary>Rows per file, so one busy log cannot use up the room for the files after it.</summary>
    internal const int RowBudget = 50_000;

    /// <summary>Rows for a whole folder.</summary>
    private const int TotalBudget = 500_000;

    /// <summary>Longest line kept in full, in characters.</summary>
    internal const int MaxLine = 16 * 1024;

    /// <summary>The timestamp carried a UTC offset and has been converted to UTC.</summary>
    internal const string BasisUtc = "UTC";

    /// <summary>A full date and time with no zone: the log host's local clock.</summary>
    internal const string BasisLocal = "log's local time (zone not recorded)";

    /// <summary>Classic syslog: month, day and time only. The year is not in the log and is not guessed.</summary>
    internal const string BasisNoYear = "no year in log; log's local time";

    public override bool AcceptsFolder => true;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string root, CancellationToken ct)
    {
        var rows = new List<object>();
        var skips = new ScanCompleteness();
        if (File.Exists(root))
        {
            // A single file: a failure to read it is the result, so it is thrown.
            ParseFile(root, Path.GetFileName(root), rows, skips, ct);
            return new ParseResult(rows, Completeness: skips);
        }

        int files = 0, failed = 0, links = 0;
        foreach (var file in Candidates(root, skips, ct))
        {
            ct.ThrowIfCancellationRequested();
            var display = FolderScan.Display(root, file);
            // A link leads out of the evidence, on a mounted image onto the examiner's own disk.
            // Where a history or log file is a link, that is itself worth seeing: pointing one
            // at /dev/null is the usual way to stop it being written.
            if (LinkOnTheWay(root, file) is { } link)
            {
                links++;
                skips.Add(ScanGapKind.LinkNotFollowed, link.Path, $"symbolic link to {link.Target}");
                rows.Add(Row(display, "link", "", "", "",
                    $"Not read: {FolderScan.Display(root, link.Path)} is a symbolic link to {link.Target}, which was not followed."));
                continue;
            }
            if (!File.Exists(file)) continue;
            files++;
            if (rows.Count >= TotalBudget)
            {
                skips.Add(ScanGapKind.LimitReached, display, $"not read, because {TotalBudget:N0} rows had already been loaded. Open it on its own to see it");
                continue;
            }
            try
            {
                ParseFile(file, display, rows, skips, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                skips.Add(ScanGapKind.UnreadFile, file, ex.Message);
                rows.Add(Row(display, "error", "", "", "", $"Could not read: {ex.Message}"));
            }
        }
        if (files == 0 && links == 0)
        {
            throw new InvalidOperationException(
                "None of the Linux files this tool reads were found in this folder. Pick the root of a mounted " +
                "Linux filesystem or a triage folder that contains var/log, etc and home." +
                (skips.IsComplete ? "" : " " + skips.Describe()));
        }
        var note = failed == 0 ? null : $"Read {files - failed:N0} of {files:N0} files. {failed:N0} could not be read; each has an \"error\" row with the reason.";
        return new ParseResult(rows, Note: note, Completeness: skips);
    }

    /// <summary>The well-known places to look, in a mounted root or a triage folder. Not all of them exist.</summary>
    private static IEnumerable<string> Candidates(string root, ScanCompleteness skips, CancellationToken ct)
    {
        // The logs, with the older ones logrotate keeps beside them (auth.log.1, auth.log.2.gz,
        // secure-20240101): the week before the newest log is often the one that matters.
        var logs = Path.Combine(root, "var", "log");
        if (Directory.Exists(logs) && LinkOnTheWay(root, logs) is null)
        {
            var found = List(logs, folders: false, skips)
                .Select(f => (Path: f, Name: LogName(Path.GetFileName(f))))
                .Where(f => f.Name is not null)
                .OrderBy(f => Array.IndexOf(LogNames, f.Name))
                .ThenBy(f => Path.GetFileName(f.Path).Length)      // .2 before .10
                .ThenBy(f => f.Path, StringComparer.Ordinal);
            foreach (var f in found) yield return f.Path;
        }
        else
        {
            foreach (var name in LogNames) yield return Path.Combine(logs, name);
        }
        ct.ThrowIfCancellationRequested();

        yield return Path.Combine(root, "etc", "crontab");
        yield return Path.Combine(root, "etc", "passwd");
        yield return Path.Combine(root, "etc", "shadow");
        yield return Path.Combine(root, "etc", "ssh", "ssh_known_hosts");

        // Per-user shell history, root's included.
        var homeRoot = Path.Combine(root, "home");
        List<string> homes = Directory.Exists(homeRoot) && LinkOnTheWay(root, homeRoot) is null
            ? List(homeRoot, folders: true, skips)
            : [];
        homes.Add(Path.Combine(root, "root"));
        foreach (var home in homes)
        {
            foreach (var name in Histories)
            {
                yield return Path.Combine(home, name);
            }
        }
    }

    private static readonly string[] LogNames = ["auth.log", "secure", "syslog", "messages", "wtmp", "btmp"];

    private static readonly string[] Histories =
        [".bash_history", ".zsh_history", ".fish_history", ".python_history", Path.Combine(".local", "share", "fish", "fish_history")];

    /// <summary>
    /// Which log a file name is a copy of (<c>auth.log.2.gz</c> and <c>auth.log-20240101</c> are
    /// both <c>auth.log</c>), or null when it is none of the ones this tool reads.
    /// </summary>
    internal static string? LogName(string fileName) =>
        LogNames.FirstOrDefault(n => fileName.StartsWith(n, StringComparison.Ordinal)
                                     && (fileName.Length == n.Length || fileName[n.Length] is '.' or '-'));

    /// <summary>One folder's own files or folders, hidden ones and links included. A folder that cannot be opened is recorded.</summary>
    private static List<string> List(string dir, bool folders, ScanCompleteness skips)
    {
        try
        {
            var all = new EnumerationOptions { AttributesToSkip = default, IgnoreInaccessible = false };
            return [.. (folders ? Directory.EnumerateDirectories(dir, "*", all) : Directory.EnumerateFiles(dir, "*", all)).Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skips.Add(ScanGapKind.UnreadFolder, dir, ex.Message);
            return [];
        }
    }

    /// <summary>The first link between <paramref name="root"/> (which may be one itself: it was picked) and <paramref name="path"/>.</summary>
    private static (string Path, string Target)? LinkOnTheWay(string root, string path)
    {
        var at = root;
        foreach (var part in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar))
        {
            at = Path.Combine(at, part);
            // LinkTarget is set even when the target does not exist, which File.Exists would call "no such file".
            if (new FileInfo(at).LinkTarget is { } target)
            {
                return (at, target);
            }
        }
        return null;
    }

    /// <summary>Reads one file. A file compressed with gzip is unpacked on the way.</summary>
    private static void ParseFile(string path, string display, List<object> rows, ScanCompleteness skips, CancellationToken ct)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[6];
        var got = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        file.Position = 0;
        if (Unsupported(head.AsSpan(0, got)) is { } format)
        {
            throw new InvalidOperationException($"This file is compressed with {format}, which Cinder does not unpack. Unpack it, then open the result.");
        }

        var name = Path.GetFileName(path);
        if (got < 2 || head[0] != 0x1F || head[1] != 0x8B)
        {
            ReadContent(file, path, name, display, rows, skips, ct);
            return;
        }
        if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        var before = rows.Count;
        try
        {
            using var unpacked = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true);
            var tracked = new TrackedStream(unpacked);
            ReadContent(tracked, path, name, display, rows, skips, ct);
            // A gzip file ends with the length of what it holds. The framework does not check it,
            // so a file cut in half would otherwise pass for a whole one.
            if (tracked.HitEnd && (uint)tracked.Total != StatedLength(file))
            {
                skips.Add(ScanGapKind.Damaged, display, "the compressed file does not end the way it should, so it is probably cut short and later entries are missing");
            }
        }
        catch (InvalidDataException ex) when (rows.Count > before)
        {
            // What came out before the damage is still evidence.
            skips.Add(ScanGapKind.Damaged, display, $"the compressed data is damaged after {rows.Count - before:N0} entries, and nothing after that could be read: {ex.Message}");
        }
    }

    /// <summary>The unpacked length (modulo 4 GB) a gzip file gives in its last four bytes.</summary>
    private static uint StatedLength(FileStream file)
    {
        Span<byte> last = stackalloc byte[4];
        file.Seek(-4, SeekOrigin.End);
        file.ReadExactly(last);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(last);
    }

    private static string? Unsupported(ReadOnlySpan<byte> head) =>
        head.StartsWith((ReadOnlySpan<byte>)[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]) ? "xz"
        : head.StartsWith("BZh"u8) ? "bzip2"
        : head.StartsWith((ReadOnlySpan<byte>)[0x28, 0xB5, 0x2F, 0xFD]) ? "zstd"
        : null;

    private static void ReadContent(
        Stream content, string path, string name, string display, List<object> rows, ScanCompleteness skips, CancellationToken ct)
    {
        var log = LogName(name) ?? (name.StartsWith("utmp", StringComparison.Ordinal) ? "utmp" : null);

        // Login accounting files are fixed-size binary records, not text.
        if (log is "wtmp" or "btmp" or "utmp")
        {
            var category = log == "btmp" ? "failed login" : "login";
            if (RowBudgets.Take(ReadUtmp(content, RowBudget + 1, ct), RowBudget, rows, r => Row(display, category,
                    r.TimeUtc.ToString("u", CultureInfo.InvariantCulture), BasisUtc, r.User,
                    $"{r.Type} · terminal {(r.Line.Length > 0 ? r.Line : "-")} · from {(r.Host.Length > 0 ? r.Host : "-")} · pid {r.Pid}")))
            {
                skips.Add(ScanGapKind.LimitReached, display, $"only the first {RowBudget:N0} records are shown");
            }
            return;
        }

        var cat = log switch
        {
            "auth.log" or "secure" => "auth",
            "syslog" or "messages" => "syslog",
            _ => name switch
            {
                "crontab" => "cron",
                "passwd" => "passwd",
                "shadow" => "shadow",
                "ssh_known_hosts" => "ssh",
                ".bash_history" or ".zsh_history" or ".fish_history" or "fish_history" or ".python_history" => "shell",
                _ => "other",
            },
        };
        // Only log files carry a timestamp at the start of each line.
        var timestamped = cat is "auth" or "syslog" or "other";
        var who = cat == "shell" ? HistoryOwner(path) : "";

        using var reader = new StreamReader(content, Encoding.UTF8);
        var cut = 0;
        var lines = ReadLines(reader, () => cut++, ct).Where(l => !string.IsNullOrWhiteSpace(l));
        var more = name.EndsWith("fish_history", StringComparison.Ordinal)
            ? RowBudgets.Take(ReadFishHistory(lines), RowBudget, rows, c =>
                Row(display, cat, c.When?.ToString("u", CultureInfo.InvariantCulture) ?? "", c.When is null ? "" : BasisUtc, who, c.Command))
            : RowBudgets.Take(lines, RowBudget, rows, line =>
            {
                var (time, basis) = timestamped ? ParseLogTimestamp(line) : ("", "");
                return Row(display, cat, time, basis, who, line);
            });
        if (more)
        {
            skips.Add(ScanGapKind.LimitReached, display, $"only the first {RowBudget:N0} entries are shown");
        }
        if (cut > 0)
        {
            skips.Add(ScanGapKind.LimitReached, display,
                $"{(cut == 1 ? "1 line is" : $"{cut:N0} lines are")} longer than {MaxLine:N0} characters and shown cut at that length, with \"…\" at the end");
        }
    }

    /// <summary>The user a history file belongs to: the name of the home folder it is in.</summary>
    private static string HistoryOwner(string path)
    {
        var home = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
        var fish = Path.Combine(".local", "share", "fish");
        if (home.EndsWith(Path.DirectorySeparatorChar + fish, StringComparison.Ordinal))
        {
            home = home[..^(fish.Length + 1)];
        }
        return Path.GetFileName(home);
    }

    /// <summary>
    /// Lines of text, none longer than <see cref="MaxLine"/>. A small gzip file can unpack to one
    /// line of many gigabytes, which the framework's own reader would try to hold in memory.
    /// </summary>
    internal static IEnumerable<string> ReadLines(TextReader reader, Action onCut, CancellationToken ct)
    {
        var line = new StringBuilder();
        var dropped = false;
        var buffer = new char[16 * 1024];
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var i = 0;
            while (i < n)
            {
                var end = Array.IndexOf(buffer, '\n', i, n - i);
                var take = (end < 0 ? n : end) - i;
                var room = Math.Min(take, MaxLine - line.Length);
                line.Append(buffer, i, room);
                dropped |= room < take;
                if (end < 0) break;
                yield return Finish();
                i = end + 1;
            }
        }
        if (line.Length > 0) yield return Finish();

        string Finish()
        {
            if (dropped)
            {
                line.Append('…');
                onCut();
            }
            else if (line.Length > 0 && line[^1] == '\r')
            {
                line.Length--;
            }
            var text = line.ToString();
            line.Clear();
            dropped = false;
            return text;
        }
    }

    /// <summary>
    /// fish keeps its history as <c>- cmd: ...</c> followed by an indented <c>when: seconds</c>
    /// (UTC) and sometimes the paths the command named. One entry per command.
    /// </summary>
    internal static IEnumerable<(string Command, DateTimeOffset? When)> ReadFishHistory(IEnumerable<string> lines)
    {
        string? command = null;
        DateTimeOffset? when = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("- cmd: ", StringComparison.Ordinal))
            {
                if (command is not null) yield return (command, when);
                (command, when) = (line[7..], null);
            }
            else if (command is null)
            {
                yield return (line, null);   // not the layout expected: shown rather than dropped
            }
            else if (line.StartsWith("  when: ", StringComparison.Ordinal)
                     && long.TryParse(line.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                     && seconds <= uint.MaxValue)
            {
                when = DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
        }
        if (command is not null) yield return (command, when);
    }

    private static object Row(string source, string category, string time, string timeBasis, string who, string what) => new
    {
        Source = source,
        Category = category,
        Time = time,
        TimeBasis = timeBasis,
        Who = who,
        What = what,
    };

    private static readonly string[] Months =
        ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    /// <summary>
    /// Reads the timestamp at the start of a log line and says what kind of time it is.
    ///
    /// <para>An ISO 8601 stamp with an offset (<c>2024-05-01T12:34:56.123+02:00</c>) is converted
    /// to UTC. An ISO stamp without an offset is kept as written and labelled as the host's local
    /// time. A classic syslog stamp (<c>Nov  2 10:00:00</c>) has no year and no zone: it is shown
    /// as <c>11-02 10:00:00</c> and labelled as such. The year is never invented and the time is
    /// never shifted by this workstation's time zone.</para>
    /// </summary>
    internal static (string Time, string Basis) ParseLogTimestamp(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return ("", "");
        }

        // ISO 8601 at the start: take the token up to the first space.
        var space = line.IndexOf(' ');
        var token = space < 0 ? line : line[..space];
        if (token.Length >= 19 && char.IsAsciiDigit(token[0]) && token[4] == '-' && token[7] == '-' && token[10] == 'T')
        {
            if (HasUtcOffset(token))
            {
                if (DateTimeOffset.TryParse(token, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset))
                {
                    return (withOffset.UtcDateTime.ToString("u", CultureInfo.InvariantCulture), BasisUtc);
                }
            }
            else if (DateTime.TryParse(token, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            {
                return (local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), BasisLocal);
            }
        }

        // Classic syslog: "Mmm dd HH:MM:SS" with the day space-padded ("Nov  2").
        if (line.Length >= 15 && line[3] == ' ' && line[6] == ' ')
        {
            var month = Array.FindIndex(Months, m => line.AsSpan(0, 3).Equals(m, StringComparison.Ordinal)) + 1;
            if (month > 0
                && int.TryParse(line.AsSpan(4, 2).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var day)
                && day is >= 1 and <= 31
                && TimeOnly.TryParseExact(line.AsSpan(7, 8), "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                return (string.Create(CultureInfo.InvariantCulture, $"{month:00}-{day:00} ") + time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), BasisNoYear);
            }
        }
        return ("", "");
    }

    private static bool HasUtcOffset(string token)
    {
        if (token[^1] is 'Z' or 'z')
        {
            return true;
        }
        // The date part has hyphens of its own, so only a sign after the "T" is an offset.
        return token.AsSpan(11).IndexOfAny('+', '-') >= 0;
    }

    /// <summary>
    /// Reads Linux utmp-format records: 384 bytes each on x86-64 and most 64-bit systems
    /// (type, pid, terminal, id, user, host, exit status, session, seconds, microseconds,
    /// address). Empty slots are skipped. A file whose size is not a whole number of records is
    /// from a different architecture and is refused rather than misread. Reading stops at
    /// <paramref name="max"/> records.
    /// </summary>
    internal static List<UtmpRecord> ReadUtmp(Stream stream, int max = int.MaxValue, CancellationToken ct = default)
    {
        const int RecordSize = 384;
        var records = new List<UtmpRecord>();
        if (stream.CanSeek && stream.Length % RecordSize != 0)
        {
            throw NotWhole(stream.Length);
        }
        var buffer = new byte[RecordSize];
        long total = 0;
        while (records.Count < max)
        {
            ct.ThrowIfCancellationRequested();
            var got = stream.ReadAtLeast(buffer, RecordSize, throwOnEndOfStream: false);
            total += got;
            if (got == 0)
            {
                break;
            }
            if (got < RecordSize)
            {
                throw NotWhole(total);   // compressed: the length is only known at the end
            }
            var type = BitConverter.ToInt16(buffer, 0);
            var seconds = BitConverter.ToInt32(buffer, 340);
            if (type == 0 && seconds == 0)
            {
                continue; // empty slot
            }
            records.Add(new UtmpRecord(
                type switch
                {
                    1 => "run level",
                    2 => "boot",
                    3 => "clock changed (new time)",
                    4 => "clock changed (old time)",
                    5 => "init process",
                    6 => "login prompt",
                    7 => "session start",
                    8 => "session end",
                    _ => $"type {type}",
                },
                BitConverter.ToInt32(buffer, 4),
                Text(buffer, 8, 32),
                Text(buffer, 44, 32),
                Text(buffer, 76, 256),
                DateTimeOffset.FromUnixTimeSeconds((uint)seconds)));
        }
        return records;

        static InvalidOperationException NotWhole(long bytes) => new(
            $"This login record file is {bytes:N0} bytes, which is not a whole number of 384-byte records. " +
            "It is from a system with a different record layout, which Cinder does not read.");

        static string Text(byte[] b, int offset, int length)
        {
            var end = Array.IndexOf(b, (byte)0, offset, length);
            return Encoding.UTF8.GetString(b, offset, (end < 0 ? offset + length : end) - offset);
        }
    }
}
