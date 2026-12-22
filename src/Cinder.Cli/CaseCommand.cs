using System.Security.Cryptography;
using System.Text.Json;
using Cinder.Cases;
using Cinder.Core.Cases;
using Cinder.Core.Custody;

namespace Cinder.Cli;

/// <summary><c>cinder case create | migrate | pack | unpack</c>.</summary>
public static class CaseCommand
{
    /// <summary>A bundle travels by mail and cloud drive, where anyone may try passphrases for as long as they like.</summary>
    public const int MinPassphraseLength = 12;

    private const string Usage = """
        usage: cinder case create <case-path> --name <name> [--examiner <name>]
               cinder case migrate <case-path>
               cinder case pack <case-path> --out <bundle> [--force]
               cinder case unpack <bundle> --out <folder>
        The passphrase is asked for, or read from standard input. It is never an argument.
        """;

    public static async Task<int> RunAsync(string[] args, Func<string, string?> readPassphrase, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        try
        {
            return args.FirstOrDefault() switch
            {
                "create" => await CreateAsync(args[1..], output, ct).ConfigureAwait(false),
                "migrate" => Migrate(args[1..], output),
                "pack" => await PackAsync(args[1..], readPassphrase, output, ct).ConfigureAwait(false),
                "unpack" => await UnpackAsync(args[1..], readPassphrase, output, ct).ConfigureAwait(false),
                null => throw new UsageException("expected create, migrate, pack or unpack"),
                var verb => throw new UsageException($"unknown verb 'case {verb}'"),
            };
        }
        catch (UsageException ex)
        {
            error.WriteLine($"cinder: {ex.Message}");
            error.WriteLine(Usage);
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or CaseFileException or InvalidDataException or CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            error.WriteLine($"cinder: {ex.Message}");
            return 2;
        }
    }

    /// <summary>Asks at the console without showing what is typed, or takes one line from a pipe.</summary>
    public static string? ReadPassphrase(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine();
        }
        Console.Error.Write(prompt);
        var typed = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                if (typed.Length > 0) typed.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                typed.Append(key.KeyChar);
            }
        }
        Console.Error.WriteLine();
        return typed.ToString();
    }

    private static async Task<int> CreateAsync(string[] args, TextWriter output, CancellationToken ct)
    {
        var a = new CommandArgs(args, ["--name", "--examiner"], []);
        var path = a.ExactPaths(1, "one case path")[0];
        var name = a.Value("--name") ?? throw new UsageException("--name is needed");
        var store = new CaseStore(path);
        var c = await new CaseService(store, new CustodyLog(store)).CreateAsync(name, a.Value("--examiner") ?? Environment.UserName, null, ct).ConfigureAwait(false);
        output.WriteLine($"Created case {c.Id:D} at {path}");
        return 0;
    }

    private static int Migrate(string[] args, TextWriter output)
    {
        var path = new CommandArgs(args, [], []).ExactPaths(1, "one case path")[0];
        // A mistyped path would otherwise be created as an empty case file.
        var store = new CaseStore(path);
        store.EnsureIsCase();
        output.WriteLine($"Schema version: {store.Migrate()}");
        return 0;
    }

    private static async Task<int> PackAsync(string[] args, Func<string, string?> readPassphrase, TextWriter output, CancellationToken ct)
    {
        var a = new CommandArgs(args, ["--out"], ["--force"]);
        var path = a.ExactPaths(1, "one case path")[0];
        var bundle = Path.GetFullPath(a.Value("--out") ?? throw new UsageException("--out is needed"));
        CaseStore.OpenReadOnly(path).EnsureIsCase();
        if (File.Exists(bundle) && !a.Has("--force"))
        {
            throw new IOException($"{bundle} already exists. Use --force to replace it.");
        }

        var passphrase = readPassphrase("Passphrase: ");
        if (passphrase is null || passphrase.Length < MinPassphraseLength)
        {
            throw new InvalidOperationException($"The passphrase must have at least {MinPassphraseLength} characters.");
        }
        if (!Console.IsInputRedirected && readPassphrase("Again: ") != passphrase)
        {
            throw new InvalidOperationException("The two passphrases are not the same.");
        }

        await EncryptedBundle.PackCaseAsync(path, bundle, passphrase, ct).ConfigureAwait(false);
        string sha256;
        await using (var file = File.OpenRead(bundle))
        {
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        }
        var store = new CaseStore(path);
        var log = new CustodyLog(store);
        if (await new CaseService(store, log).GetFirstAsync(ct).ConfigureAwait(false) is { } c)
        {
            await log.AppendAsync(c.Id, Environment.UserName, CustodyAction.CasePacked,
                JsonSerializer.Serialize(new { Path = bundle, Sha256 = sha256 }), ct).ConfigureAwait(false);
        }
        output.WriteLine($"Wrote {bundle}");
        output.WriteLine($"sha256    {sha256}");
        return 0;
    }

    private static async Task<int> UnpackAsync(string[] args, Func<string, string?> readPassphrase, TextWriter output, CancellationToken ct)
    {
        var a = new CommandArgs(args, ["--out"], []);
        var bundle = a.ExactPaths(1, "one bundle")[0];
        var folder = Path.GetFullPath(a.Value("--out") ?? throw new UsageException("--out is needed"));
        if (!File.Exists(bundle))
        {
            throw new FileNotFoundException($"{bundle} was not found.");
        }
        if (readPassphrase("Passphrase: ") is not { Length: > 0 } passphrase)
        {
            throw new InvalidOperationException("No passphrase was given.");
        }
        await EncryptedBundle.UnpackAsync(bundle, folder, passphrase, ct).ConfigureAwait(false);
        output.WriteLine($"Unpacked to {folder}");
        return 0;
    }
}
