using System.Text;
using System.Text.RegularExpressions;

namespace Cinder.Core.Analysis;

public enum IndicatorType { Md5, Sha1, Sha256, Ipv4, Ipv6, Domain, Url, Email, Text }

/// <summary>One indicator of compromise: the value as written, and what kind it was recognised as.</summary>
public sealed record Indicator(string Value, IndicatorType Type, int Line)
{
    public bool IsHash => Type is IndicatorType.Md5 or IndicatorType.Sha1 or IndicatorType.Sha256;
}

/// <summary>
/// Parses a plain IOC list (<c>#</c> or <c>//</c> comments, blank lines ignored) and classifies
/// each value by shape, so the scanner knows whether to compare it against file hashes, look
/// for it in bytes, or both. Anything unrecognised is a literal string to search for, which is
/// the right default for a filename, a mutex name or a user.
///
/// <para>A line may also be a CSV or tab-separated row. Every value in it that is recognisably
/// an indicator is taken, so a row listing an address and the hashes seen there loses none of
/// them. If the first row is a header, only the columns it names as indicators are read.</para>
/// </summary>
public static class IocList
{
    private static readonly Regex Hex32 = new("^[0-9a-fA-F]{32}$", RegexOptions.CultureInvariant);
    private static readonly Regex Hex40 = new("^[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant);
    private static readonly Regex Hex64 = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);

    /// <summary>Header names of columns that hold indicators, as threat feeds and exports write them.</summary>
    private static readonly HashSet<string> IndicatorColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "indicator", "indicators", "ioc", "iocs", "value", "ioc_value", "indicator_value", "observable",
        "hash", "file_hash", "md5", "md5_hash", "sha1", "sha-1", "sha1_hash", "sha256", "sha-256", "sha256_hash",
        "ip", "ipv4", "ipv6", "ip_address", "src_ip", "dst_ip", "domain", "hostname", "host", "fqdn", "url", "uri",
        "email", "email_address", "filename", "file_name", "mutex",
    };

    /// <summary>Header names of columns that describe an indicator without being one.</summary>
    private static readonly HashSet<string> OtherColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "type", "ioc_type", "indicator_type", "description", "comment", "comments", "note", "notes", "source",
        "reference", "date", "first_seen", "last_seen", "first seen", "last seen", "tags", "tag", "malware",
        "family", "threat", "category", "confidence", "severity", "id", "name", "title",
    };

    public static IReadOnlyList<Indicator> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = new List<Indicator>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lineNo = 0;
        var first = true;
        List<int>? columns = null;

        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            // A URL can have commas of its own, so a line that is one indicator is not split.
            var candidate = StripTrailingComment(line);
            var fields = Classify(candidate) == IndicatorType.Text ? SplitFields(candidate) : [candidate];
            if (first)
            {
                first = false;
                if (IsHeader(fields))
                {
                    if (fields.Count > 1)
                    {
                        columns = [.. Enumerable.Range(0, fields.Count).Where(i => IndicatorColumns.Contains(fields[i]))];
                    }
                    continue;
                }
            }

            foreach (var value in columns is null ? PickValues(fields) : columns.Where(i => i < fields.Count).Select(i => fields[i]))
            {
                if (value.Length > 0 && seen.Add(value))
                {
                    result.Add(new Indicator(value, Classify(value), lineNo));
                }
            }
        }
        return result;
    }

    private static bool IsHeader(List<string> fields) =>
        fields.Any(IndicatorColumns.Contains)
        && fields.All(f => f.Length == 0 || IndicatorColumns.Contains(f) || OtherColumns.Contains(f));

    /// <summary>Every recognised value in the row, or the first field when none is recognised.</summary>
    private static IEnumerable<string> PickValues(List<string> fields)
    {
        var known = fields.Where(f => f.Length > 0 && Classify(f) != IndicatorType.Text).ToList();
        return known.Count > 0 ? known : fields.Where(f => f.Length > 0).Take(1);
    }

    /// <summary>Splits on commas and tabs outside double quotes, and unquotes. One field when there are none.</summary>
    private static List<string> SplitFields(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"' && (quoted || string.IsNullOrWhiteSpace(field.ToString())))
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (!quoted && c is ',' or '\t')
            {
                fields.Add(field.ToString().Trim());
                field.Clear();
            }
            else
            {
                field.Append(c);
            }
        }
        fields.Add(field.ToString().Trim());
        return fields;
    }

    public static IndicatorType Classify(string value)
    {
        if (Hex32.IsMatch(value)) return IndicatorType.Md5;
        if (Hex40.IsMatch(value)) return IndicatorType.Sha1;
        if (Hex64.IsMatch(value)) return IndicatorType.Sha256;

        if (Whole("ipv4", value)) return IndicatorType.Ipv4;
        if (Whole("ipv6", value)) return IndicatorType.Ipv6;
        if (Whole("url", value)) return IndicatorType.Url;
        if (Whole("email", value)) return IndicatorType.Email;
        if (Whole("domain", value)) return IndicatorType.Domain;
        return IndicatorType.Text;
    }

    /// <summary>True when the preset matches the entire value, not a substring of it.</summary>
    private static bool Whole(string presetId, string value)
    {
        var preset = FeatureExtractor.Find(presetId);
        if (preset is null)
        {
            return false;
        }
        try
        {
            var m = preset.Pattern.Match(value);
            return m.Success && m.Index == 0 && m.Length == value.Length
                && (preset.Validate is null || preset.Validate(value));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string StripTrailingComment(string line)
    {
        var hash = line.IndexOf(" #", StringComparison.Ordinal);
        return hash > 0 ? line[..hash].Trim() : line;
    }
}
