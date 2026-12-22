namespace Cinder.Cli;

/// <summary>A mistake in how a command was typed. The caller prints it with the usage and exits 1.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>
/// Splits a verb's arguments into paths and options. An option nobody asked for is an error, so
/// a misspelt "--requre-signature" cannot pass silently for a check that was never made.
/// </summary>
internal sealed class CommandArgs
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    public List<string> Paths { get; } = [];

    public CommandArgs(IEnumerable<string> args, string[] valued, string[] flags)
    {
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            var arg = e.Current;
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                Paths.Add(arg);
            }
            else if (flags.Contains(arg))
            {
                _flags.Add(arg);
            }
            else if (!valued.Contains(arg))
            {
                throw new UsageException($"unknown option {arg}");
            }
            else if (!e.MoveNext() || e.Current.StartsWith("--", StringComparison.Ordinal))
            {
                throw new UsageException($"{arg} needs a value");
            }
            else
            {
                if (!_values.TryGetValue(arg, out var list))
                {
                    _values[arg] = list = [];
                }
                list.Add(e.Current);
            }
        }
    }

    public bool Has(string flag) => _flags.Contains(flag);
    public string? Value(string name) => _values.TryGetValue(name, out var v) ? v[^1] : null;
    public IReadOnlyList<string> Values(string name) => _values.TryGetValue(name, out var v) ? v : [];

    /// <summary>The paths, when there are exactly <paramref name="count"/> of them.</summary>
    public string[] ExactPaths(int count, string what) =>
        Paths.Count == count && Paths.All(p => !string.IsNullOrWhiteSpace(p)) ? [.. Paths] : throw new UsageException($"expected {what}");
}
