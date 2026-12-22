using System.Globalization;
using System.Text;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class LinuxArtifactsTool
{
    private const int RowBudget = 50_000;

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
        if (File.Exists(root))
        {
            // A single file: a failure to read it is the result, so it is thrown.
            ParseFile(root, Path.GetFileName(root), rows, ct);
            return ParseResult.WithBudget(rows, RowBudget);
        }

        // A mounted root or triage folder: walk the well-known artifact locations.
        var candidates = new List<string>
        {
            Path.Combine(root, "var", "log", "auth.log"),
            Path.Combine(root, "var", "log", "secure"),
            Path.Combine(root, "var", "log", "syslog"),
            Path.Combine(root, "var", "log", "messages"),
            Path.Combine(root, "var", "log", "wtmp"),
            Path.Combine(root, "var", "log", "btmp"),
            Path.Combine(root, "etc", "crontab"),
            Path.Combine(root, "etc", "passwd"),
            Path.Combine(root, "etc", "shadow"),
            Path.Combine(root, "etc", "ssh", "ssh_known_hosts"),
        };
        // Per-user shell history, root's included.
        var homes = new List<string>();
        var homeRoot = Path.Combine(root, "home");
        if (Directory.Exists(homeRoot))
        {
            homes.AddRange(Directory.EnumerateDirectories(homeRoot, "*", FolderScan.TopLevel));
        }
        homes.Add(Path.Combine(root, "root"));
        foreach (var home in homes)
        {
            foreach (var name in new[] { ".bash_history", ".zsh_history", ".fish_history", ".python_history" })
            {
                candidates.Add(Path.Combine(home, name));
            }
        }

        int files = 0, failed = 0;
        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= RowBudget) break;
            if (!File.Exists(file)) continue;
            files++;
            var display = FolderScan.Display(root, file);
            try
            {
                ParseFile(file, display, rows, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                rows.Add(Row(display, "error", "", "", "", $"Could not read: {ex.Message}"));
            }
        }
        if (files == 0)
        {
            throw new InvalidOperationException(
                "None of the Linux files this tool reads were found in this folder. Pick the root of a mounted " +
                "Linux filesystem or a triage folder that contains var/log, etc and home.");
        }
        var note = failed == 0 ? null : $"Read {files - failed:N0} of {files:N0} files. {failed:N0} could not be read; each has an \"error\" row with the reason.";
        return ParseResult.WithBudget(rows, RowBudget, note);
    }

    private static void ParseFile(string path, string display, List<object> rows, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        var baseName = name.Split('.')[0].Length == 0 ? name : name.Split('.')[0];

        // Login accounting files are fixed-size binary records, not text.
        if (baseName is "wtmp" or "btmp" or "utmp")
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var category = baseName == "btmp" ? "failed login" : "login";
            foreach (var r in ReadUtmp(fs))
            {
                ct.ThrowIfCancellationRequested();
                if (rows.Count >= RowBudget) return;
                rows.Add(Row(display, category,
                    r.TimeUtc.ToString("u", CultureInfo.InvariantCulture), BasisUtc, r.User,
                    $"{r.Type} · terminal {(r.Line.Length > 0 ? r.Line : "-")} · from {(r.Host.Length > 0 ? r.Host : "-")} · pid {r.Pid}"));
            }
            return;
        }

        var cat = name switch
        {
            "auth.log" or "secure" => "auth",
            "syslog" or "messages" => "syslog",
            "crontab" => "cron",
            "passwd" => "passwd",
            "shadow" => "shadow",
            "ssh_known_hosts" => "ssh",
            ".bash_history" or ".zsh_history" or ".fish_history" or ".python_history" => "shell",
            _ => "other",
        };
        // Only log files carry a timestamp at the start of each line.
        var timestamped = cat is "auth" or "syslog" or "other";
        var who = cat == "shell" ? Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "") ?? "" : "";

        using var sr = new StreamReader(path);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= RowBudget) return;
            if (string.IsNullOrWhiteSpace(line)) continue;
            var (time, basis) = timestamped ? ParseLogTimestamp(line) : ("", "");
            rows.Add(Row(display, cat, time, basis, who, line.Length > 512 ? line[..512] + "…" : line));
        }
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
    /// from a different architecture and is refused rather than misread.
    /// </summary>
    internal static List<UtmpRecord> ReadUtmp(Stream stream)
    {
        const int RecordSize = 384;
        var records = new List<UtmpRecord>();
        if (stream.Length % RecordSize != 0)
        {
            throw new InvalidOperationException(
                $"This login record file is {stream.Length:N0} bytes, which is not a whole number of 384-byte records. " +
                "It is from a system with a different record layout, which Cinder does not read.");
        }
        var buffer = new byte[RecordSize];
        while (stream.ReadAtLeast(buffer, RecordSize, throwOnEndOfStream: false) == RecordSize)
        {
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

        static string Text(byte[] b, int offset, int length)
        {
            var end = Array.IndexOf(b, (byte)0, offset, length);
            return Encoding.UTF8.GetString(b, offset, (end < 0 ? offset + length : end) - offset);
        }
    }
}
