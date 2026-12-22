using System.Globalization;

namespace Cinder.Core.Evidence;

/// <summary>Why part of the evidence is missing from a result.</summary>
public enum ScanGapKind
{
    /// <summary>A folder that could not be opened, so nothing under it was looked at.</summary>
    UnreadFolder,

    /// <summary>A file that could not be opened or parsed.</summary>
    UnreadFile,

    /// <summary>A partition or volume that could not be read.</summary>
    UnreadVolume,

    /// <summary>Bytes or records that were damaged and were skipped or read as zeros.</summary>
    Damaged,

    /// <summary>A limit of Cinder's own stopped the run before the evidence ended.</summary>
    LimitReached,

    /// <summary>
    /// A symbolic link or junction that was not followed. Not a gap in the evidence itself:
    /// the target is either visited in its own right or lies outside what was picked.
    /// </summary>
    LinkNotFollowed,
}

/// <summary>One place where a result does not cover the evidence, and why.</summary>
public sealed record ScanGap(ScanGapKind Kind, string What, string Reason);

/// <summary>
/// What a scan did not cover. Every walker and parser that can pass over part of the evidence
/// records it here, and the same record feeds the banner, the export notes, the custody entry
/// and the report, so none of them can describe a partial result as a whole one.
///
/// <para>Counts are exact. The named examples stop at <see cref="MaxExamples"/> per kind so a
/// disk with a million unreadable files cannot fill memory. Safe to use from several threads.</para>
/// </summary>
public sealed class ScanCompleteness
{
    /// <summary>Named examples kept per kind. The counts keep going past this.</summary>
    public const int MaxExamples = 25;

    private readonly Lock _sync = new();
    private readonly SortedDictionary<ScanGapKind, long> _counts = [];
    private readonly SortedDictionary<ScanGapKind, List<ScanGap>> _examples = [];

    /// <summary>True when nothing was passed over. Links that were not followed do not count against it.</summary>
    public bool IsComplete
    {
        get
        {
            lock (_sync)
            {
                return _counts.Keys.All(k => k == ScanGapKind.LinkNotFollowed);
            }
        }
    }

    /// <summary>True when there is anything at all to tell the examiner, links included.</summary>
    public bool HasNotes
    {
        get
        {
            lock (_sync)
            {
                return _counts.Count > 0;
            }
        }
    }

    public IReadOnlyList<ScanGap> Examples
    {
        get
        {
            lock (_sync)
            {
                return [.. _examples.Values.SelectMany(v => v)];
            }
        }
    }

    public long Count(ScanGapKind kind)
    {
        lock (_sync)
        {
            return _counts.GetValueOrDefault(kind);
        }
    }

    /// <summary>Records <paramref name="count"/> gaps of one kind, with one named example.</summary>
    public void Add(ScanGapKind kind, string what, string reason, long count = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        lock (_sync)
        {
            _counts[kind] = _counts.GetValueOrDefault(kind) + count;
            if (!_examples.TryGetValue(kind, out var list))
            {
                _examples[kind] = list = [];
            }
            if (list.Count < MaxExamples)
            {
                list.Add(new ScanGap(kind, what, reason));
            }
        }
    }

    /// <summary>Adds everything <paramref name="other"/> recorded to this record.</summary>
    public void Merge(ScanCompleteness other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other))
        {
            return;
        }
        List<KeyValuePair<ScanGapKind, long>> counts;
        List<ScanGap> examples;
        lock (other._sync)
        {
            counts = [.. other._counts];
            examples = [.. other._examples.Values.SelectMany(v => v)];
        }
        lock (_sync)
        {
            foreach (var (kind, n) in counts)
            {
                _counts[kind] = _counts.GetValueOrDefault(kind) + n;
            }
            foreach (var gap in examples)
            {
                if (!_examples.TryGetValue(gap.Kind, out var list))
                {
                    _examples[gap.Kind] = list = [];
                }
                if (list.Count < MaxExamples)
                {
                    list.Add(gap);
                }
            }
        }
    }

    /// <summary>
    /// One or more plain sentences for the examiner, or null when there is nothing to say.
    /// A limit is quoted in its own words, since "a limit was reached" helps nobody.
    /// </summary>
    public string? Describe()
    {
        lock (_sync)
        {
            if (_counts.Count == 0)
            {
                return null;
            }
            var parts = new List<string>(_counts.Count);
            foreach (var (kind, n) in _counts)
            {
                switch (kind)
                {
                    case ScanGapKind.UnreadFolder:
                        parts.Add(Plural(n, "folder could not be opened, so nothing in it is included.",
                            "folders could not be opened, so nothing in them is included."));
                        break;
                    case ScanGapKind.UnreadFile:
                        parts.Add(Plural(n, "file could not be read.", "files could not be read."));
                        break;
                    case ScanGapKind.UnreadVolume:
                        parts.Add(Plural(n, "volume could not be read, so nothing on it is included.",
                            "volumes could not be read, so nothing on them is included."));
                        break;
                    case ScanGapKind.Damaged:
                        parts.Add(Plural(n, "damaged part was skipped.", "damaged parts were skipped."));
                        break;
                    case ScanGapKind.LimitReached:
                        var reasons = _examples[kind].Select(g => $"{g.What}: {g.Reason}").Distinct().ToList();
                        parts.AddRange(reasons.Take(5).Select(EndSentence));
                        if (reasons.Count > 5 || n > MaxExamples)
                        {
                            parts.Add($"{n.ToString("N0", CultureInfo.InvariantCulture)} limits were reached in all.");
                        }
                        break;
                    case ScanGapKind.LinkNotFollowed:
                        parts.Add(Plural(n, "link or junction was not followed.", "links or junctions were not followed."));
                        break;
                }
            }
            return string.Join(" ", parts);
        }
    }

    /// <summary>The counts and named examples as a plain object for a custody entry or a report.</summary>
    public object ToDetail()
    {
        lock (_sync)
        {
            return new
            {
                Complete = _counts.Keys.All(k => k == ScanGapKind.LinkNotFollowed),
                Counts = _counts.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
                Examples = _examples.Values.SelectMany(v => v)
                    .Select(g => new { Kind = g.Kind.ToString(), g.What, g.Reason }).ToList(),
            };
        }
    }

    private static string EndSentence(string s) => s.EndsWith('.') ? s : s + ".";

    private static string Plural(long n, string one, string many) =>
        n.ToString("N0", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);
}
