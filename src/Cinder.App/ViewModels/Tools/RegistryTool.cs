namespace Cinder.App.ViewModels.Tools;

// ===================== Registry =====================

public sealed partial class RegistryTool
{
    /// <summary>Rows the grid will materialize before it stops.</summary>
    private const int RowBudget = 25_000;

    /// <summary>Key nesting depth walked. Deeper keys exist but are not enumerated.</summary>
    private const int DepthBudget = 8;

    protected override async Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct)
    {
        // Registry parsing is CPU-bound on big hives (50–500 MB SOFTWARE), so it runs on the pool.
        var (rows, truncated) = await Task.Run(() => Parse(evidencePath, ct), ct);
        return new ParseResult(rows, truncated);
    }

    private static (List<object> Rows, bool Truncated) Parse(string path, CancellationToken ct)
    {
        var hive = HiveReader.Open(path);
        var rows = new List<object>(capacity: 4096);
        var truncated = false;
        Walk(hive.Root, rows, ct, DepthBudget, RowBudget, ref truncated);
        return (rows, truncated);
    }

    private static void Walk(global::Registry.Abstractions.RegistryKey? key,
                             List<object> rows, CancellationToken ct,
                             int depthBudget, int rowBudget, ref bool truncated)
    {
        if (key is null)
        {
            return;
        }
        if (depthBudget < 0)
        {
            // Keys below the depth limit exist but were not walked — still a partial view.
            truncated = true;
            return;
        }
        if (rows.Count >= rowBudget)
        {
            truncated = true;
            return;
        }
        ct.ThrowIfCancellationRequested();

        // Emit a row per value at this key.
        foreach (var v in key.Values)
        {
            if (rows.Count >= rowBudget)
            {
                truncated = true;
                return;
            }
            rows.Add(new
            {
                Key = key.KeyPath,
                Name = string.IsNullOrEmpty(v.ValueName) ? "(default)" : v.ValueName,
                Type = v.ValueType,
                Value = TruncateValue(v.ValueData),
                KeyLastWrite = HiveReader.LastWrite(key),
            });
        }

        foreach (var child in key.SubKeys)
        {
            Walk(child, rows, ct, depthBudget - 1, rowBudget, ref truncated);
        }
    }

    private static string TruncateValue(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= 256 ? s : s[..256] + "…";
    }
}
