using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cinder.Core.Diagnostics;
using Cinder.Native;

namespace Cinder.Imaging;

/// <summary>
/// Cross-platform shadow-copy / snapshot enumeration. Delegates to <see cref="VssEnumerator"/> on
/// Windows and <see cref="LinuxSnapshotEnumerator"/> on Linux (btrfs / LVM / ZFS).
/// </summary>
public static class ShadowCopyService
{
    public static IShadowCopyEnumerator ForCurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return new VssEnumerator();
        }
        if (OperatingSystem.IsLinux())
        {
            return new LinuxSnapshotEnumerator();
        }
        return new NullShadowCopyEnumerator();
    }

    /// <summary>Fallback for platforms with no snapshot story yet (e.g. macOS).</summary>
    private sealed class NullShadowCopyEnumerator : IShadowCopyEnumerator
    {
        public IReadOnlyList<ShadowCopy> Enumerate() => throw new PlatformNotSupportedException("Listing snapshots is not available on this system.");
    }
}

/// <summary>
/// Volume Shadow Copies, asked from the system's own records (<c>Win32_ShadowCopy</c>). The
/// text <c>vssadmin</c> prints is translated on every non-English Windows and does not name its
/// fields in a stable order, so it is not used.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VssEnumerator : IShadowCopyEnumerator
{
    /// <summary>One JSON object per line. Times are turned into text here because PowerShell writes dates in a form of its own.</summary>
    internal const string Script =
        "$ErrorActionPreference = 'Stop'; [Console]::OutputEncoding = [Text.Encoding]::UTF8; $names = @{}; " +
        "Get-CimInstance Win32_Volume | ForEach-Object { $names[$_.DeviceID] = $_.Name }; " +
        "Get-CimInstance Win32_ShadowCopy | ForEach-Object { " +
        "$created = if ($_.InstallDate) { $_.InstallDate.ToUniversalTime().ToString('o', [Globalization.CultureInfo]::InvariantCulture) } else { $null }; " +
        "[pscustomobject]@{ id = $_.ID; volume = $_.VolumeName; name = $names[$_.VolumeName]; device = $_.DeviceObject; created = $created; machine = $_.OriginatingMachine } " +
        "| ConvertTo-Json -Compress }";

    private readonly Func<string> _run;
    private readonly Func<bool> _elevated;

    public VssEnumerator()
        : this(() => WindowsImageMounter.RunPowerShellAsync(Script, "", CancellationToken.None).GetAwaiter().GetResult(),
            () => Environment.IsPrivilegedProcess)
    {
    }

    /// <summary>Test seam: <paramref name="run"/> returns what the script would print.</summary>
    internal VssEnumerator(Func<string> run, Func<bool> elevated)
    {
        _run = run;
        _elevated = elevated;
    }

    public IReadOnlyList<ShadowCopy> Enumerate()
    {
        const string NeedsRights = "Windows shows snapshots to administrators only. Start Cinder as Administrator to list them.";
        IReadOnlyList<ShadowCopy> found;
        try
        {
            found = Parse(_run());
        }
        catch (InvalidOperationException) when (!_elevated())
        {
            throw new UnauthorizedAccessException(NeedsRights);
        }
        if (found.Count == 0 && !_elevated())
        {
            // An empty list is also what Windows can answer when it withholds the real one.
            throw new UnauthorizedAccessException(NeedsRights);
        }
        return found;
    }

    internal static IReadOnlyList<ShadowCopy> Parse(string lines)
    {
        var list = new List<ShadowCopy>();
        foreach (var line in lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonNode? o;
            try
            {
                o = JsonNode.Parse(line.TrimStart('\uFEFF'));
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Windows answered with something that is not a list of snapshots.", ex);
            }
            string? Text(string name) => o?[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
            var id = Text("id") ?? throw new InvalidDataException("Windows listed a snapshot without an identifier.");
            list.Add(new ShadowCopy(id,
                Text("name") ?? Text("volume") ?? "unknown volume",
                DateTimeOffset.TryParse(Text("created"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created) ? created : null,
                Text("machine") is { } machine ? "Made on " + machine : null,
                // \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN, which the imager accepts as a source.
                Text("device")));
        }
        return [.. list.OrderBy(s => s.CreatedUtc ?? DateTimeOffset.MaxValue)];
    }
}

/// <summary>
/// Snapshots of the three Linux systems that have them, asked from their own tools. A tool that
/// is not installed means the system does not use that kind; one that is installed and fails is
/// reported in <see cref="Problems"/>.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed partial class LinuxSnapshotEnumerator : IShadowCopyEnumerator
{
    /// <summary>Runs a tool. Null when it is not installed.</summary>
    internal delegate (int ExitCode, string Output, string Error)? CommandRunner(string file, IReadOnlyList<string> args);

    private readonly CommandRunner _run;
    private readonly Func<string> _mounts;
    private readonly List<string> _problems = [];

    public LinuxSnapshotEnumerator()
        : this(RunProcess, () => File.ReadAllText("/proc/self/mountinfo"))
    {
    }

    /// <summary>Test seam: tools go to <paramref name="run"/>, and <paramref name="mounts"/> is the text of mountinfo.</summary>
    internal LinuxSnapshotEnumerator(CommandRunner run, Func<string> mounts)
    {
        _run = run;
        _mounts = mounts;
    }

    public IReadOnlyList<string> Problems => _problems;

    public IReadOnlyList<ShadowCopy> Enumerate()
    {
        _problems.Clear();
        return [.. Btrfs(), .. Lvm(), .. Zfs()];
    }

    private string? Ask(string file, params string[] args)
    {
        try
        {
            if (_run(file, args) is not { } r)
            {
                return null;
            }
            if (r.ExitCode == 0)
            {
                return r.Output;
            }
            var why = r.Error.Trim().Split('\n')[0];
            _problems.Add($"{file} could not list snapshots: {(why.Length == 0 ? "exit code " + r.ExitCode : why)}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            _problems.Add($"{file} could not list snapshots: {ex.Message}");
        }
        return null;
    }

    private List<ShadowCopy> Btrfs()
    {
        var found = new List<ShadowCopy>();
        // One file system can be mounted in several places; its snapshots are the same everywhere.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in _mounts().Split('\n'))
        {
            var f = line.Split(' ');
            var dash = Array.IndexOf(f, "-");
            if (f.Length < 7 || dash < 0 || dash + 2 >= f.Length || f[dash + 1] != "btrfs" || !seen.Add(f[dash + 2]))
            {
                continue;
            }
            var mount = LinuxDisks.Unescape(f[4]);
            foreach (var entry in (Ask("btrfs", "subvolume", "list", "-s", mount) ?? "").Split('\n'))
            {
                // ID 258 gen 12 cgen 12 top level 5 otime 2024-05-01 10:20:30 path snapshots/daily
                var m = BtrfsLine().Match(entry);
                if (m.Success)
                {
                    found.Add(new ShadowCopy(m.Groups["path"].Value, "btrfs " + mount, LocalTime(m.Groups["time"].Value), "Subvolume " + m.Groups["id"].Value));
                }
            }
        }
        return found;
    }

    [GeneratedRegex(@"^ID (?<id>\d+) .*?\botime (?<time>\S+ \S+) path (?<path>.+)$")]
    private static partial Regex BtrfsLine();

    private List<ShadowCopy> Lvm()
    {
        var found = new List<ShadowCopy>();
        if (Ask("lvs", "--reportformat", "json", "-o", "vg_name,lv_name,lv_path,origin,lv_attr,lv_time") is not { } text)
        {
            return found;
        }
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            _problems.Add("lvs answered with something that is not a list of volumes.");
            return found;
        }
        foreach (var lv in (root?["report"] as JsonArray ?? []).SelectMany(r => r?["lv"] as JsonArray ?? []))
        {
            string Text(string name) => lv?[name]?.ToString() ?? "";
            // s and S are classic snapshots, V a thin volume, which is a snapshot when it has an
            // origin. Cached and moved volumes have an origin too and are none.
            if (Text("lv_attr") is not ['s' or 'S' or 'V', ..] || Text("origin").Length == 0)
            {
                continue;
            }
            found.Add(new ShadowCopy($"{Text("vg_name")}/{Text("lv_name")}", $"lvm {Text("vg_name")}/{Text("origin")}",
                DateTimeOffset.TryParseExact(Text("lv_time"), "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var created) ? created : null,
                Text("lv_attr")[0] == 'V' ? "Thin snapshot" : null,
                Text("lv_path") is { Length: > 0 } path ? path : null));
        }
        return found;
    }

    private List<ShadowCopy> Zfs()
    {
        var found = new List<ShadowCopy>();
        // -p gives the time in seconds rather than in the words of the local language.
        foreach (var line in (Ask("zfs", "list", "-t", "snapshot", "-H", "-p", "-o", "name,creation") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\t');
            var at = f[0].IndexOf('@', StringComparison.Ordinal);
            found.Add(new ShadowCopy(f[0], "zfs " + (at > 0 ? f[0][..at] : f[0]),
                f.Length > 1 && long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(s) : null,
                null));
        }
        return found;
    }

    private static DateTimeOffset? LocalTime(string text) =>
        DateTimeOffset.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    private static (int, string, string)? RunProcess(string file, IReadOnlyList<string> args)
    {
        if (ExecutableResolver.Resolve(file) is not { } program)
        {
            return null;
        }
        var psi = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        psi.Environment["LC_ALL"] = "C";
        using var p = new Process { StartInfo = psi };
        p.Start();
        // Both pipes are drained together; reading only one can block the child on the other.
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(30_000))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException("it did not answer within 30 seconds");
        }
        return (p.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
