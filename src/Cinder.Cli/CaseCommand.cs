using System.Security.Cryptography;
using System.Text.Json;
using Cinder.Cases;
using Cinder.Core.Cases;
using Cinder.Core.Custody;

namespace Cinder.Cli;

/// <summary><c>cinder-cli case create | migrate | pack | unpack</c>.</summary>
public static class CaseCommand
{
    /// <summary>A bundle travels by mail and cloud drive, where anyone may try passphrases for as long as they like.</summary>
    public const int MinPassphraseLength = 12;

    private const string AboutPassphrase = "The passphrase is asked for, or read from standard input. It is never an argument.";

    public static IReadOnlyList<CliCommand> Commands { get; } =
    [
        new("case create", "<case-path> --name <name> [--examiner <name>]", "create a new case file", CreateAsync)
            { Positionals = 1, Options = ["--name", "--examiner"], Required = ["--name"] },
        new("case migrate", "<case-path>", "bring a case file made by an older Cinder up to date", MigrateAsync)
            { Positionals = 1 },
        new("case pack", "<case-path> --out <bundle> [--force]", "make an encrypted copy of a case. " + AboutPassphrase,
            PackAsync)
            { Positionals = 1, Options = ["--out"], Flags = ["--force"], Required = ["--out"] },
        new("case unpack", "<bundle> --out <folder>", "open an encrypted copy. " + AboutPassphrase,
            UnpackAsync)
            { Positionals = 1, Options = ["--out"], Required = ["--out"] },
    ];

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

    private static async Task<int> CreateAsync(CliArguments a, CliContext context)
    {
        var path = a[0];
        if (File.Exists(path))
        {
            throw new IOException($"{path} already exists. A new case needs a new file.");
        }
        var store = new CaseStore(path);
        var c = await new CaseService(store, new CustodyLog(store)).CreateAsync(a.Value("--name")!, a.Value("--examiner") ?? Environment.UserName, null, context.Cancel).ConfigureAwait(false);
        context.Out.WriteLine($"Created case {c.Id:D} at {path}");
        return 0;
    }

    private static Task<int> MigrateAsync(CliArguments a, CliContext context)
    {
        // A mistyped path would otherwise be created as an empty case file.
        var store = new CaseStore(a[0]);
        store.EnsureIsCase();
        context.Out.WriteLine($"Schema version: {store.Migrate()}");
        return Task.FromResult(0);
    }

    private static async Task<int> PackAsync(CliArguments a, CliContext context)
    {
        var ct = context.Cancel;
        var path = a[0];
        var bundle = Path.GetFullPath(a.Value("--out")!);
        CaseStore.OpenReadOnly(path).EnsureIsCase();
        if (File.Exists(bundle) && !a.Has("--force"))
        {
            throw new IOException($"{bundle} already exists. Use --force to replace it.");
        }

        var passphrase = context.ReadPassphrase("Passphrase: ");
        if (passphrase is null || passphrase.Length < MinPassphraseLength)
        {
            throw new InvalidOperationException($"The passphrase must have at least {MinPassphraseLength} characters.");
        }
        if (!Console.IsInputRedirected && context.ReadPassphrase("Again: ") != passphrase)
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
        context.Out.WriteLine($"Wrote {bundle}");
        context.Out.WriteLine($"sha256    {sha256}");
        return 0;
    }

    private static async Task<int> UnpackAsync(CliArguments a, CliContext context)
    {
        var bundle = a[0];
        var folder = Path.GetFullPath(a.Value("--out")!);
        if (!File.Exists(bundle))
        {
            throw new FileNotFoundException($"{bundle} was not found.");
        }
        if (context.ReadPassphrase("Passphrase: ") is not { Length: > 0 } passphrase)
        {
            throw new InvalidOperationException("No passphrase was given.");
        }
        await EncryptedBundle.UnpackAsync(bundle, folder, passphrase, context.Cancel).ConfigureAwait(false);
        context.Out.WriteLine($"Unpacked to {folder}");
        return 0;
    }
}
