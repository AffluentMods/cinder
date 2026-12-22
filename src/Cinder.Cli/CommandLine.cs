namespace Cinder.Cli;

/// <summary>Where a command reads and writes. Tests pass their own; the program passes the console.</summary>
public sealed record CliContext(TextReader In, TextWriter Out, TextWriter Error, CancellationToken Cancel)
{
    /// <summary>Asks for a passphrase with the given prompt.</summary>
    public Func<string, string?> ReadPassphrase { get; init; } = CaseCommand.ReadPassphrase;

    /// <summary>Asks the system for its drives.</summary>
    public Func<IReadOnlyList<Cinder.Imaging.BlockDevice>> ListDrives { get; init; } = Cinder.Imaging.BlockDevices.List;

    /// <summary>Another place for the examiner's signing key, for tests. Null is the user's own.</summary>
    public string? KeyPath { get; init; }
}

/// <summary>The command line itself is wrong: nothing was run. Shown with the command's usage line.</summary>
public sealed class CliUsageException(string message) : Exception(message);

/// <summary>One verb of the command line. Everything the parser and the help text need is in here.</summary>
/// <param name="Verb">One or two words, such as <c>hash</c> or <c>case create</c>.</param>
/// <param name="Usage">What follows the verb, as shown in the help.</param>
/// <param name="Summary">One plain line for the help.</param>
/// <param name="Run">Does the work and returns the exit code.</param>
public sealed record CliCommand(string Verb, string Usage, string Summary, Func<CliArguments, CliContext, Task<int>> Run)
{
    /// <summary>Options that stand alone, such as <c>--md5</c>.</summary>
    public string[] Flags { get; init; } = [];

    /// <summary>Options that take a value, such as <c>--name N</c>.</summary>
    public string[] Options { get; init; } = [];

    /// <summary>The <see cref="Options"/> that may be given more than once.</summary>
    public string[] Repeatable { get; init; } = [];

    /// <summary>The <see cref="Options"/> the command cannot do without.</summary>
    public string[] Required { get; init; } = [];

    /// <summary>How many paths or names the command needs.</summary>
    public int Positionals { get; init; }
}

/// <summary>
/// The arguments after a verb. Options may come before or after the paths, <c>--name=value</c>
/// and <c>--name value</c> are the same, and everything after a lone <c>--</c> is a path even if
/// it starts with a dash. Anything not declared by the command is an error: a misspelled option
/// that is ignored is a wrong answer that looks right.
/// </summary>
public sealed class CliArguments
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);
    private readonly List<string> _positionals = [];

    /// <summary>The arguments exactly as typed, for a command that does its own reading.</summary>
    public IReadOnlyList<string> Raw { get; }

    private CliArguments(IReadOnlyList<string> raw) => Raw = raw;

    public string this[int index] => _positionals[index];

    public bool Has(string flag) => _flags.Contains(flag);

    public string? Value(string option) => _values.TryGetValue(option, out var given) ? given[^1] : null;

    /// <summary>Every value given for a repeatable option, in order.</summary>
    public IReadOnlyList<string> Values(string option) => _values.TryGetValue(option, out var given) ? given : [];

    public static CliArguments Parse(CliCommand command, IReadOnlyList<string> args)
    {
        var parsed = new CliArguments(args);
        var onlyPaths = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (onlyPaths || arg.Length < 2 || arg[0] != '-')
            {
                parsed._positionals.Add(arg);
                continue;
            }
            if (arg == "--")
            {
                onlyPaths = true;
                continue;
            }
            var equals = arg.IndexOf('=');
            var name = equals < 0 ? arg : arg[..equals];
            if (command.Flags.Contains(name, StringComparer.Ordinal) && equals < 0)
            {
                parsed._flags.Add(name);
                continue;
            }
            if (!command.Options.Contains(name, StringComparer.Ordinal))
            {
                throw new CliUsageException($"unknown option '{arg}'");
            }
            string value;
            if (equals >= 0)
            {
                value = arg[(equals + 1)..];
            }
            else if (i + 1 < args.Count && !IsDeclared(command, args[i + 1]))
            {
                value = args[++i];
            }
            else
            {
                throw new CliUsageException($"option '{name}' needs a value");
            }
            if (value.Length == 0)
            {
                throw new CliUsageException($"option '{name}' needs a value");
            }
            if (!parsed._values.TryGetValue(name, out var given))
            {
                parsed._values[name] = [value];
            }
            else if (command.Repeatable.Contains(name, StringComparer.Ordinal))
            {
                given.Add(value);
            }
            else
            {
                throw new CliUsageException($"option '{name}' was given twice");
            }
        }
        if (parsed._positionals.Count < command.Positionals)
        {
            throw new CliUsageException("something is missing");
        }
        if (parsed._positionals.Count > command.Positionals)
        {
            throw new CliUsageException($"unexpected argument '{parsed._positionals[command.Positionals]}'");
        }
        if (parsed._positionals.Exists(string.IsNullOrWhiteSpace))
        {
            throw new CliUsageException("a path is empty");
        }
        if (command.Required.FirstOrDefault(o => !parsed._values.ContainsKey(o)) is { } absent)
        {
            throw new CliUsageException($"{absent} is needed");
        }
        return parsed;
    }

    private static bool IsDeclared(CliCommand command, string arg) =>
        arg == "--" || command.Flags.Contains(arg, StringComparer.Ordinal) || command.Options.Contains(arg, StringComparer.Ordinal);
}
