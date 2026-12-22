using System.Reflection;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Core.Hashing;
using Cinder.Core.Signatures;

namespace Cinder.Cli;

/// <summary>
/// The Cinder command line. <see cref="Commands"/> is the whole surface: the dispatcher, the
/// argument checks and the help text are all made from it, so a verb cannot be listed without
/// existing. To add one, add a line there.
/// </summary>
public static class Program
{
    /// <summary>
    /// The command line was wrong and nothing was run. Kept apart from the codes commands
    /// return: <c>custody verify</c> uses 1 for "the chain is broken", and a script must not
    /// read a typing mistake as that.
    /// </summary>
    public const int ExitUsage = 64;

    /// <summary>The command started and failed.</summary>
    public const int ExitError = 2;

    public static IReadOnlyList<CliCommand> Commands { get; } =
    [
        new("case create", "<path> [--name N] [--examiner E]", "create a new case file", CaseCreateAsync)
            { Positionals = 1, Options = ["--name", "--examiner"] },
        new("case migrate", "<path>", "bring a case file made by an older Cinder up to date", CaseMigrateAsync)
            { Positionals = 1 },
        new("custody verify", "<case-path>", "check the custody log: exit 0 = intact, 1 = broken, 2 = could not be read", (a, c) => CustodyVerifyCommand.RunAsync(a[0], c.Out, c.Error, c.Cancel))
            { Positionals = 1 },
        new("hash", "<file> [--md5] [--sha1] [--sha256] [--blake3]", "hash a file (SHA-256 unless told otherwise)", HashAsync)
            { Positionals = 1, Flags = ["--md5", "--sha1", "--sha256", "--blake3"] },
        new("sig identify", "<file>", "name a file's type from its first bytes", SigIdentifyAsync)
            { Positionals = 1 },
        new("mcp", "[--attach | --case <case-path>]", "MCP server over stdio, alone or attached to a running Cinder window", (a, c) => McpCommand.RunAsync([.. a.Raw], c.In, c.Out, c.Error, c.Cancel))
            { Flags = ["--attach"], Options = ["--case"] },
    ];

    public static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await RunAsync(args, new CliContext(Console.In, Console.Out, Console.Error, stop.Token));
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>Finds the command, checks its arguments and runs it. Never throws.</summary>
    public static async Task<int> RunAsync(string[] args, CliContext context)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp(context.Out);
            return 0;
        }
        if (args[0] is "--version")
        {
            context.Out.WriteLine(Version);
            return 0;
        }

        // The longest verb wins, so "image verify" is found before "image".
        var command = Commands
            .OrderByDescending(c => c.Verb.Split(' ').Length)
            .FirstOrDefault(c => args.Take(c.Verb.Split(' ').Length).SequenceEqual(c.Verb.Split(' '), StringComparer.Ordinal));
        if (command is null)
        {
            var family = Commands.Where(c => c.Verb.StartsWith(args[0] + " ", StringComparison.Ordinal)).ToList();
            context.Error.WriteLine($"cinder: unknown command '{string.Join(' ', args.Take(family.Count > 0 ? 2 : 1))}'. Run with --help.");
            foreach (var c in family)
            {
                context.Error.WriteLine($"usage: cinder-cli {c.Verb} {c.Usage}");
            }
            return ExitUsage;
        }

        var rest = args[command.Verb.Split(' ').Length..];
        if (rest.TakeWhile(a => a != "--").Any(a => a is "-h" or "--help"))
        {
            context.Out.WriteLine($"usage: cinder-cli {command.Verb} {command.Usage}");
            context.Out.WriteLine(command.Summary);
            return 0;
        }
        try
        {
            return await command.Run(CliArguments.Parse(command, rest), context);
        }
        catch (CliUsageException ex)
        {
            context.Error.WriteLine($"cinder: {command.Verb}: {ex.Message}");
            context.Error.WriteLine($"usage: cinder-cli {command.Verb} {command.Usage}");
            return ExitUsage;
        }
        catch (OperationCanceledException)
        {
            context.Error.WriteLine("cinder: stopped.");
            return 130;
        }
        catch (Exception ex)
        {
            context.Error.WriteLine($"cinder: {ex.Message}");
            return ExitError;
        }
    }

    private static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private static void PrintHelp(TextWriter output)
    {
        output.WriteLine("Cinder command line. usage: cinder-cli <command> [arguments]");
        output.WriteLine();
        foreach (var c in Commands)
        {
            output.WriteLine($"  {c.Verb} {c.Usage}");
            output.WriteLine($"      {c.Summary}");
        }
        output.WriteLine();
        output.WriteLine("  --help, --version");
        output.WriteLine();
        output.WriteLine($"Exit codes: 0 = done, {ExitError} = the command failed, {ExitUsage} = the command line was wrong and nothing was run.");
    }

    private static async Task<int> CaseCreateAsync(CliArguments args, CliContext context)
    {
        var path = args[0];
        if (File.Exists(path))
        {
            throw new IOException($"{path} already exists. A new case needs a new file.");
        }
        var store = new CaseStore(path);
        var created = await new CaseService(store, new CustodyLog(store))
            .CreateAsync(args.Value("--name") ?? "Untitled case", args.Value("--examiner") ?? Environment.UserName, null);
        context.Out.WriteLine($"Created case {created.Id:D} at {path}");
        return 0;
    }

    private static Task<int> CaseMigrateAsync(CliArguments args, CliContext context)
    {
        // Opening a missing path would create an empty database and call it migrated.
        if (!File.Exists(args[0]))
        {
            throw new FileNotFoundException($"case file not found: {args[0]}");
        }
        context.Out.WriteLine($"Schema version: {new CaseStore(args[0]).Migrate()}");
        return Task.FromResult(0);
    }

    private static async Task<int> HashAsync(CliArguments args, CliContext context)
    {
        var algorithms = new List<HashAlgorithmKind>();
        if (args.Has("--md5")) algorithms.Add(HashAlgorithmKind.Md5);
        if (args.Has("--sha1")) algorithms.Add(HashAlgorithmKind.Sha1);
        if (args.Has("--sha256")) algorithms.Add(HashAlgorithmKind.Sha256);
        if (args.Has("--blake3")) algorithms.Add(HashAlgorithmKind.Blake3);
        if (algorithms.Count == 0) algorithms.Add(HashAlgorithmKind.Sha256);

        var r = await new HashService().ComputeFileAsync(args[0], algorithms, ct: context.Cancel);
        context.Out.WriteLine($"size      {r.BytesHashed}");
        if (r.Md5 is not null) context.Out.WriteLine($"md5       {r.Md5}");
        if (r.Sha1 is not null) context.Out.WriteLine($"sha1      {r.Sha1}");
        if (r.Sha256 is not null) context.Out.WriteLine($"sha256    {r.Sha256}");
        if (r.Blake3 is not null) context.Out.WriteLine($"blake3    {r.Blake3}");
        return 0;
    }

    private static Task<int> SigIdentifyAsync(CliArguments args, CliContext context)
    {
        using var fs = File.OpenRead(args[0]);
        var bytes = new byte[Math.Min(fs.Length, 0x10000)];
        fs.ReadExactly(bytes);
        var hits = new SignatureScanner().Scan(bytes);
        foreach (var hit in hits)
        {
            context.Out.WriteLine($"{hit.Signature.Label,-30} (.{hit.Signature.Extension})");
        }
        if (hits.Count == 0)
        {
            context.Out.WriteLine("No known file type matched.");
        }
        return Task.FromResult(0);
    }
}
