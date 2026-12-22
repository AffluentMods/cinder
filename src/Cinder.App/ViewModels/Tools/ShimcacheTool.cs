using System.Globalization;
using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class ShimcacheTool
{
    private const int RowBudget = 25_000;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var opened = HiveReader.Load(path);
        return opened.Finish(Parse(opened.Hive, path, ct));
    }

    private static ParseResult Parse(global::Registry.RegistryHive hive, string path, CancellationToken ct)
    {
        var sets = HiveReader.ControlSets(hive);
        if (sets.Count == 0)
        {
            throw new InvalidOperationException(
                $"{Path.GetFileName(path)} has no ControlSet keys, so it is not a SYSTEM hive. " +
                "ShimCache reads Windows\\System32\\config\\SYSTEM.");
        }

        var rows = new List<object>();
        int found = 0, undecoded = 0;
        var truncated = false;
        var coverage = new ScanCompleteness();
        foreach (var set in sets)
        {
            ct.ThrowIfCancellationRequested();
            var key = hive.GetKey($@"{set.KeyName}\Control\Session Manager\AppCompatCache");
            if (key is null || HiveReader.RawValue(key, "AppCompatCache") is not { } blob)
            {
                continue;
            }
            found++;
            var entries = DecodeAppCompatCache(blob, RowBudget + 1, out var unread);
            if (unread > 0)
            {
                coverage.Add(ScanGapKind.Damaged, $@"{set.KeyName}\...\AppCompatCache",
                    $"decoding stopped after {entries.Count:N0} entries at a damaged one; the last {unread:N0} bytes were not decoded");
            }
            if (entries.Count == 0)
            {
                undecoded++;
                coverage.Add(ScanGapKind.Damaged, $@"{set.KeyName}\...\AppCompatCache", "a layout Cinder does not decode");
                continue;
            }
            truncated |= entries.Count > RowBudget - rows.Count;
            for (var i = 0; i < entries.Count && rows.Count < RowBudget; i++)
            {
                rows.Add(new
                {
                    ControlSet = set.KeyName,
                    // Entries are stored most recently inserted first.
                    Position = i,
                    Path = entries[i].Path,
                    FileModified = entries[i].FileModifiedUtc?.ToString("u", CultureInfo.InvariantCulture) ?? "",
                });
            }
        }

        if (found > 0 && rows.Count == 0)
        {
            throw new InvalidOperationException(
                "The ShimCache value is present but could not be decoded. Cinder reads the Windows 8, 8.1, 10 and 11 layouts; " +
                "older Windows versions store it differently. The raw value is at ControlSet001\\Control\\Session Manager\\AppCompatCache.");
        }
        var note = found == 0
            ? "This SYSTEM hive has no AppCompatCache value."
            : undecoded > 0 ? $"{undecoded} control set(s) hold a ShimCache value in a layout Cinder does not decode; they are not shown." : null;
        return new ParseResult(rows, truncated, Note: note, Completeness: coverage);
    }

    /// <summary>
    /// Decodes the AppCompatCache value written by Windows 8, 8.1, 10 and 11.
    ///
    /// <para>Windows 10 and 11: the first DWORD is the header length (0x30 or 0x34) and entries
    /// follow it. Each entry is: signature <c>10ts</c> (4), unknown (4), entry data size (4),
    /// path length in bytes (2), UTF-16 path, FILETIME last modified (8), data size (4), data.</para>
    ///
    /// <para>Windows 8 and 8.1: a 0x80-byte header, signature <c>00ts</c> (8.0) or <c>10ts</c>
    /// (8.1), then the same first four fields, followed by a package name (2-byte length plus
    /// bytes), insert flags (4), shim flags (4), and then the FILETIME.</para>
    ///
    /// <para>The entry data size counts from the end of the 12-byte prefix, so the next entry
    /// starts at <c>entry + 12 + size</c>. Returns an empty list for a value in any other layout
    /// rather than guessing.</para>
    /// </summary>
    internal static List<ShimEntry> DecodeAppCompatCache(byte[] blob, int max = RowBudget) => DecodeAppCompatCache(blob, max, out _);

    /// <summary>As above. <paramref name="unread"/> is how many bytes were left when an entry could not be followed; 0 when the value was read to its end.</summary>
    internal static List<ShimEntry> DecodeAppCompatCache(byte[] blob, int max, out long unread)
    {
        unread = 0;
        var entries = new List<ShimEntry>();
        if (blob is null || blob.Length < 0x34 + 14)
        {
            return entries;
        }

        var headerSize = BitConverter.ToInt32(blob, 0);
        int start;
        bool windows8;
        if (headerSize is 0x30 or 0x34 && IsEntrySignature(blob, headerSize))
        {
            start = headerSize;
            windows8 = false;
        }
        else if (IsEntrySignature(blob, 0x80))
        {
            start = 0x80;
            windows8 = true;
        }
        else
        {
            return entries;
        }

        long i = start;
        while (i + 14 <= blob.Length && entries.Count < max && IsEntrySignature(blob, (int)i))
        {
            var dataSize = BitConverter.ToInt32(blob, (int)i + 8);
            var next = i + 12 + dataSize;
            if (dataSize < 2 || next > blob.Length)
            {
                break;
            }

            var p = (int)i + 12;
            int pathLength = BitConverter.ToUInt16(blob, p);
            p += 2;
            if (p + pathLength > next)
            {
                break;
            }
            var path = System.Text.Encoding.Unicode.GetString(blob, p, pathLength);
            p += pathLength;

            if (windows8 && p + 2 <= next)
            {
                int packageLength = BitConverter.ToUInt16(blob, p);
                p += 2 + packageLength + 8;
            }

            DateTimeOffset? modified = null;
            if (p + 8 <= next)
            {
                modified = Cinder.App.Services.TimelineIngester.FromFileTime(BitConverter.ToInt64(blob, p));
            }
            entries.Add(new ShimEntry(path, modified));
            i = next;
        }
        // Zero padding after the last entry is normal; anything else is entries that were lost.
        if (entries.Count < max && i < blob.Length && blob.AsSpan((int)i).ContainsAnyExcept((byte)0))
        {
            unread = blob.Length - i;
        }
        return entries;
    }

    private static bool IsEntrySignature(byte[] blob, int offset) =>
        offset >= 0 && offset + 4 <= blob.Length
        && (blob[offset] == (byte)'1' || blob[offset] == (byte)'0')
        && blob[offset + 1] == (byte)'0' && blob[offset + 2] == (byte)'t' && blob[offset + 3] == (byte)'s';
}
