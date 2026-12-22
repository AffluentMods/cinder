using System.Buffers.Binary;

namespace Cinder.App.Services;

/// <summary>
/// Brings a registry hive up to date from its transaction logs, in memory.
///
/// <para>Windows writes a change to <c>.LOG1</c> or <c>.LOG2</c> first and to the hive later,
/// so a hive copied from a running or crashed computer is usually missing the newest changes.
/// Its header says so: the primary sequence number has moved on and the secondary has not.
/// Each log entry carries the whole pages that changed, a sequence number and two hashes.
/// Entries are applied in sequence, starting at the hive's secondary number, and the first
/// gap or damaged entry ends it: applying what follows a hole would mix states that never
/// existed together.</para>
///
/// <para>Done here because the registry library's own <c>ProcessTransactionLogs</c> returned a
/// hive written by Windows unchanged when given the matching log, with no error.</para>
/// </summary>
internal static class HiveLogs
{
    private const int BaseBlock = 4096;
    private const int EntryHeader = 40;
    private const uint EntrySignature = 0x454C7648;   // "HvLE"

    private readonly record struct Entry(byte[] Log, int Start, int Length, uint Sequence, int HiveBinsSize);

    /// <summary>True when the hive's header says changes were still waiting to be written to it.</summary>
    public static bool IsDirty(ReadOnlySpan<byte> hive) =>
        hive.Length >= BaseBlock &&
        BinaryPrimitives.ReadUInt32LittleEndian(hive[4..]) != BinaryPrimitives.ReadUInt32LittleEndian(hive[8..]);

    /// <summary>The <c>.LOG1</c> and <c>.LOG2</c> files beside a hive, whatever case their names are in.</summary>
    public static List<string> Beside(string hivePath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(hivePath));
        var name = Path.GetFileName(hivePath);
        if (folder is null)
        {
            return [];
        }
        return [.. Directory.EnumerateFiles(folder, "*", new EnumerationOptions { AttributesToSkip = default, IgnoreInaccessible = true })
            .Where(f => Path.GetFileName(f) is { } n &&
                        (n.Equals(name + ".LOG1", StringComparison.OrdinalIgnoreCase) || n.Equals(name + ".LOG2", StringComparison.OrdinalIgnoreCase)) &&
                        new FileInfo(f).Length > 0)
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Returns the hive with every usable log entry applied, and how many that was. With none,
    /// the hive comes back as it went in.
    /// </summary>
    public static (byte[] Hive, int Applied) Apply(byte[] hive, IEnumerable<byte[]> logs)
    {
        var next = BinaryPrimitives.ReadUInt32LittleEndian(hive.AsSpan(8));
        var bySequence = new Dictionary<uint, Entry>();
        foreach (var log in logs)
        {
            foreach (var entry in Entries(log))
            {
                bySequence.TryAdd(entry.Sequence, entry);
            }
        }

        var result = hive;
        var applied = 0;
        while (bySequence.TryGetValue(next, out var entry))
        {
            if (Written(result, entry, copied: applied > 0) is not { } updated)
            {
                break;
            }
            result = updated;
            applied++;
            next++;
        }
        if (applied > 0)
        {
            var header = result.AsSpan(0, BaseBlock);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], next);
            BinaryPrimitives.WriteUInt32LittleEndian(header[8..], next);
            uint checksum = 0;
            for (var i = 0; i < 508; i += 4)
            {
                checksum ^= BinaryPrimitives.ReadUInt32LittleEndian(header[i..]);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(header[508..], checksum is 0 ? 1 : checksum is uint.MaxValue ? uint.MaxValue - 1 : checksum);
        }
        return (result, applied);
    }

    private static IEnumerable<Entry> Entries(byte[] log)
    {
        // The log starts with a copy of the hive header; entries follow it on 512-byte sectors.
        for (long at = 512; at + EntryHeader <= log.Length;)
        {
            var start = (int)at;
            if (BinaryPrimitives.ReadUInt32LittleEndian(log.AsSpan(start)) != EntrySignature)
            {
                yield break;
            }
            var size = BinaryPrimitives.ReadUInt32LittleEndian(log.AsSpan(start + 4));
            if (size < EntryHeader || size % 512 != 0 || at + size > log.Length)
            {
                yield break;
            }
            if (!HashesMatch(log.AsSpan(start, (int)size)))
            {
                yield break;
            }
            yield return new Entry(log, start, (int)size,
                BinaryPrimitives.ReadUInt32LittleEndian(log.AsSpan(start + 12)),
                BinaryPrimitives.ReadInt32LittleEndian(log.AsSpan(start + 16)));
            at += size;
        }
    }

    private static bool HashesMatch(ReadOnlySpan<byte> entry)
    {
        try
        {
            return new global::Registry.TransactionLogEntry(entry.ToArray()).HasValidHashes();
        }
        catch (Exception)
        {
            return false;   // the library throws on an entry it cannot make sense of
        }
    }

    /// <summary>The hive with one entry's pages in place, or null when the entry does not fit together.</summary>
    private static byte[]? Written(byte[] hive, Entry entry, bool copied)
    {
        var log = entry.Log.AsSpan(entry.Start, entry.Length);
        var pages = BinaryPrimitives.ReadUInt32LittleEndian(log[20..]);
        if (entry.HiveBinsSize <= 0 || EntryHeader + (long)pages * 8 > log.Length)
        {
            return null;
        }

        long data = EntryHeader + (long)pages * 8;
        long end = BaseBlock + (long)entry.HiveBinsSize;
        for (var i = 0; i < pages; i++)
        {
            var (offset, size) = PageAt(log, i);
            data += size;
            end = Math.Max(end, BaseBlock + (long)offset + size);
        }
        // A page must come from inside the entry, and a hive cannot pass the format's own 2 GB.
        if (data > log.Length || end > Array.MaxLength)
        {
            return null;
        }

        var target = copied && hive.Length >= end ? hive : new byte[Math.Max(end, hive.Length)];
        if (!ReferenceEquals(target, hive))
        {
            hive.CopyTo(target, 0);
        }
        var from = EntryHeader + (int)pages * 8;
        for (var i = 0; i < pages; i++)
        {
            var (offset, size) = PageAt(log, i);
            log.Slice(from, (int)size).CopyTo(target.AsSpan((int)(BaseBlock + (long)offset)));
            from += (int)size;
        }
        BinaryPrimitives.WriteInt32LittleEndian(target.AsSpan(40), entry.HiveBinsSize);
        return target;
    }

    private static (uint Offset, uint Size) PageAt(ReadOnlySpan<byte> log, int index)
    {
        var at = EntryHeader + index * 8;
        return (BinaryPrimitives.ReadUInt32LittleEndian(log[at..]), BinaryPrimitives.ReadUInt32LittleEndian(log[(at + 4)..]));
    }
}
