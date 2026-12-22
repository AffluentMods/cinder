using System.Globalization;
using System.Text;

namespace Cinder.Imaging;

/// <summary>
/// Which parts of a source have been read, which could not be, and which were not tried yet.
/// Kept beside an unfinished raw image so the acquisition can go on where it stopped.
///
/// <para>The file is a GNU ddrescue map file, so ddrescue can read what Cinder left, and a map
/// from ddrescue can be continued here. Facts about the source are in comment lines, which
/// ddrescue ignores.</para>
/// </summary>
public sealed class AcquisitionMap
{
    public const char Done = '+';
    public const char Bad = '-';
    public const char Untried = '?';
    private const string Fact = "# cinder-";

    private readonly List<(long Start, char Status)> _runs;

    public AcquisitionMap(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        Size = size;
        _runs = [(0, Untried)];
    }

    /// <summary>Size of the source in bytes.</summary>
    public long Size { get; }

    /// <summary>What was being read, as text: path, model, serial.</summary>
    public Dictionary<string, string> Facts { get; } = new(StringComparer.Ordinal);

    /// <summary>Every run in order. Together they cover the source without gaps.</summary>
    public IEnumerable<(long Offset, long Length, char Status)> Runs()
    {
        for (int i = 0; i < _runs.Count; i++)
        {
            yield return (_runs[i].Start, EndOf(i) - _runs[i].Start, _runs[i].Status);
        }
    }

    /// <summary>The runs with one status, as ranges.</summary>
    public List<UnreadableRange> Ranges(char status) =>
        [.. Runs().Where(r => r.Status == status).Select(r => new UnreadableRange(r.Offset, r.Length))];

    public void Set(long offset, long length, char status)
    {
        var end = Math.Min(Size, offset + length);
        if (offset < 0 || offset >= end)
        {
            return;
        }
        var i = IndexAt(offset);
        var last = IndexAt(end - 1);
        var replacement = new List<(long, char)>(3);
        if (_runs[i].Start < offset)
        {
            replacement.Add(_runs[i]);
        }
        replacement.Add((offset, status));
        if (end < EndOf(last))
        {
            replacement.Add((end, _runs[last].Status));
        }
        _runs.RemoveRange(i, last - i + 1);
        _runs.InsertRange(i, replacement);

        // Neighbours that now say the same become one run.
        for (int k = Math.Min(i + replacement.Count, _runs.Count - 1); k >= Math.Max(1, i); k--)
        {
            if (_runs[k].Status == _runs[k - 1].Status)
            {
                _runs.RemoveAt(k);
            }
        }
    }

    private long EndOf(int i) => i + 1 < _runs.Count ? _runs[i + 1].Start : Size;

    private int IndexAt(long offset)
    {
        int lo = 0, hi = _runs.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (_runs[mid].Start <= offset)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return lo;
    }

    public string ToText()
    {
        var sb = new StringBuilder("# Mapfile. Created by Cinder\n");
        foreach (var (key, value) in Facts)
        {
            sb.Append(Fact).Append(key).Append(": ").Append(value.ReplaceLineEndings(" ")).Append('\n');
        }
        var untried = Runs().Where(r => r.Status == Untried).Select(r => (long?)r.Offset).FirstOrDefault();
        sb.Append("# current_pos  current_status  current_pass\n");
        sb.Append(CultureInfo.InvariantCulture, $"0x{untried ?? Size:X8}     {(untried is null ? Done : Untried)}               1\n");
        sb.Append("#      pos        size  status\n");
        foreach (var (offset, length, status) in Runs())
        {
            sb.Append(CultureInfo.InvariantCulture, $"0x{offset:X8}  0x{length:X8}  {status}\n");
        }
        return sb.ToString();
    }

    /// <summary>Reads a map. Areas ddrescue has not finished with (<c>*</c>, <c>/</c>) count as bad, to be read again.</summary>
    /// <exception cref="InvalidDataException">The text is not a map, or its runs do not cover the source without gaps.</exception>
    public static AcquisitionMap Parse(string text)
    {
        var facts = new List<(string Key, string Value)>();
        var runs = new List<(long Start, long Length, char Status)>();
        long next = 0;
        var seenPosition = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(Fact, StringComparison.Ordinal) && line.IndexOf(": ", StringComparison.Ordinal) is > 0 and var colon)
            {
                facts.Add((line[Fact.Length..colon], line[(colon + 2)..]));
            }
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }
            if (!seenPosition)
            {
                seenPosition = true;   // where ddrescue was; the runs say everything needed
                continue;
            }
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 3 || Number(f[0]) is not { } start || Number(f[1]) is not { } length || f[2].Length != 1 ||
                start != next || length <= 0 || length > long.MaxValue - start)
            {
                throw new InvalidDataException($"The map file is damaged at the line \"{(line.Length > 80 ? line[..80] : line)}\".");
            }
            runs.Add((start, length, f[2][0] switch { Done => Done, Untried => Untried, _ => Bad }));
            next = start + length;
        }
        if (runs.Count == 0)
        {
            throw new InvalidDataException("The map file lists no areas.");
        }
        var map = new AcquisitionMap(next);
        foreach (var (start, length, status) in runs)
        {
            map.Set(start, length, status);
        }
        foreach (var (key, value) in facts)
        {
            map.Facts[key] = value;
        }
        return map;
    }

    private static long? Number(string s) =>
        s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) && hex >= 0 ? hex : null
            : long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var dec) ? dec : null;

    public static AcquisitionMap Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Writes the map in one step, so a crash never leaves half of one.</summary>
    public void Save(string path) => Durable.WriteText(path, ToText());
}
