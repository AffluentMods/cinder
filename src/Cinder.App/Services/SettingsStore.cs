using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cinder.App.Services;

public sealed record CinderSettings
{
    public string Theme { get; init; } = "Dark";              // "Dark" | "Light" | "System"
    public string Density { get; init; } = "Comfortable";     // "Comfortable" | "Compact"
    public bool VimModeInHex { get; init; } = false;
    public bool RespectReduceMotion { get; init; } = true;
    /// <summary>
    /// Not read by anything. Cinder never checks for updates on its own — the only check is the
    /// "Check for updates" command, run by hand — so there is nothing for this to switch. It is
    /// kept so that settings files written by earlier builds round-trip unchanged.
    /// </summary>
    public bool CheckForUpdates { get; init; } = true;
    public string? PythonExecutable { get; init; }
    public string? ParsersDirectory { get; init; }
    public Dictionary<string, string> AiProvider { get; init; } = new();   // id, model, endpoint, …
    public bool AiLocalOnly { get; init; }

    /// <summary>Added by the examiner to the assistant's own instructions. Applies to new conversations.</summary>
    public string? AiInstructions { get; init; }

    /// <summary>How long an AI server may stay silent before Cinder gives up. A local model can take minutes to load.</summary>
    public int AiIdleMinutes { get; init; } = 5;

    /// <summary>Context window to ask an Ollama server for.</summary>
    public int AiContextTokens { get; init; } = 16_384;

    public bool McpEnabled { get; init; }
    public int McpPort { get; init; } = 47821;
    public Dictionary<string, string> CloudClientIds { get; init; } = new(); // provider → OAuth client id
    public List<string> EnabledPlugins { get; init; } = new();

    /// <summary>SQLite hash-set database (NSRL import). Shared by the Hash sets tool and the Filesystem walk.</summary>
    public string? HashSetDatabase { get; init; }

    /// <summary>
    /// Hash every file during filesystem enumeration and look it up in <see cref="HashSetDatabase"/>,
    /// adding SHA-1 and a Known / Notable / Unknown verdict per row. Off by default — it reads
    /// every file on the volume.
    /// </summary>
    public bool HashFilesOnEnumerate { get; init; }

    /// <summary>Files larger than this are skipped by the enumeration hasher.</summary>
    public int HashSizeLimitMb { get; init; } = 64;

    /// <summary>
    /// RFC 3161 Time-Stamp Authority the Custody tool sends attestation signatures to after
    /// signing (https). Empty disables timestamping. Only a SHA-256 of the signature leaves
    /// the machine.
    /// </summary>
    public string? TimestampAuthorityUrl { get; init; }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    /// <summary>
    /// The one key earlier builds kept, in the spellings they used. It is moved to the provider
    /// that was selected at the time.
    /// </summary>
    private static readonly string[] LegacyApiKeys = ["apiKey", "ApiKey", "api_key"];

    /// <summary>Marker prefix on values that have been DPAPI-encrypted by Cinder.</summary>
    public const string EncryptedPrefix = "enc::";

    private readonly string _path;
    public SettingsStore(string? path = null)
    {
        _path = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Cinder", "settings.json");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
    }

    /// <summary>
    /// Opens the examiner's own settings. Replaced by the screenshot harness and the tests, so
    /// neither can read or write the real file.
    /// </summary>
    public static Func<SettingsStore> OpenDefault { get; set; } = () => new SettingsStore();

    private const string ApiKeyPrefix = "apiKey:";

    /// <summary>
    /// Where a provider's API key is kept. Each provider has its own: with a single shared key,
    /// changing provider sent one company's key to another.
    /// </summary>
    public static string ApiKeyFor(string providerId) => ApiKeyPrefix + providerId.ToLowerInvariant();

    /// <summary>The saved key for a provider, or null when there is none that this account can read.</summary>
    public static string? GetApiKey(CinderSettings settings, string providerId) =>
        settings.AiProvider.GetValueOrDefault(ApiKeyFor(providerId)) is { Length: > 0 } key && !IsUnreadableKey(key) ? key : null;

    /// <summary>
    /// True when a key is saved but was encrypted by another account or computer. It is kept as
    /// it is, so opening the file in the wrong place does not destroy it.
    /// </summary>
    public static bool HasUnreadableApiKey(CinderSettings settings, string providerId) =>
        IsUnreadableKey(settings.AiProvider.GetValueOrDefault(ApiKeyFor(providerId)));

    private static bool IsUnreadableKey(string? value) => value?.StartsWith(EncryptedPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// The settings on disk, or defaults when there are none — or when the file cannot be read.
    /// Callers that are about to write should use <see cref="TryLoad"/> (or just call
    /// <see cref="Save"/>, which refuses to replace a file it cannot read).
    /// </summary>
    public CinderSettings Load() => TryLoad(out var settings, out _) ? settings : new CinderSettings();

    /// <summary>
    /// Reads the settings file. Returns true with defaults when there is no file (or an empty
    /// one) — nothing has been saved yet. Returns false, with the reason, when a file exists
    /// but could not be read or parsed: in that case <paramref name="settings"/> is defaults
    /// that say nothing about what the examiner had configured, and must not be written back.
    /// </summary>
    public bool TryLoad(out CinderSettings settings, out string? error)
    {
        settings = new CinderSettings();
        error = null;
        try
        {
            if (!File.Exists(_path))
            {
                return true;
            }
            var text = File.ReadAllText(_path);
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;   // a zero-length file holds no settings to lose
            }
            var loaded = JsonSerializer.Deserialize<CinderSettings>(text) ?? new CinderSettings();
            // Decrypt any AI-provider secrets on load. We mutate the dictionary in place so the
            // rest of the app never sees the ciphertext form.
            // A hand-edited file can hold "null" where a list belongs.
            loaded = loaded with
            {
                Theme = loaded.Theme ?? "Dark",
                Density = loaded.Density ?? "Comfortable",
                AiProvider = (loaded.AiProvider ?? []).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value),
                CloudClientIds = (loaded.CloudClientIds ?? []).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value),
                EnabledPlugins = [.. (loaded.EnabledPlugins ?? []).Where(p => p is not null)],
            };
            MoveLegacyApiKey(loaded.AiProvider);
            DecryptSecrets(loaded.AiProvider);
            settings = loaded;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Raised after settings are saved to disk so live services (AI, MCP) reload without restart.</summary>
    public static event Action<CinderSettings>? SettingsSaved;

    /// <summary>
    /// Writes the settings, atomically. Throws <see cref="SettingsUnreadableException"/> —
    /// without touching the file — when a settings file exists but cannot be read: saving then
    /// would replace whatever the examiner had configured (API key, hash-set database,
    /// timestamp authority) with defaults plus one change, and they would never be told.
    /// </summary>
    public void Save(CinderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!TryLoad(out _, out var error))
        {
            throw new SettingsUnreadableException(_storePathOrDefault(), error ?? "unknown error");
        }

        // Round-trip through a copy so we don't mutate the caller's dictionary when we encrypt.
        var safe = settings with
        {
            AiProvider = new Dictionary<string, string>(settings.AiProvider),
        };
        MoveLegacyApiKey(safe.AiProvider);
        EncryptSecrets(safe.AiProvider);
        // The file holds the AI provider API key, so on Unix it is created owner-only. On
        // Windows it already sits under %LOCALAPPDATA%, which is user-scoped by ACL.
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(safe, Json), ownerOnly: true);
        SettingsSaved?.Invoke(settings);
    }

    private string _storePathOrDefault() => _path;

    /// <summary>Gives a key saved by an earlier build to the provider that was selected with it.</summary>
    private static void MoveLegacyApiKey(Dictionary<string, string> ai)
    {
        var value = LegacyApiKeys.Select(k => ai.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        foreach (var key in LegacyApiKeys)
        {
            ai.Remove(key);
        }
        if (value is not null && ai.GetValueOrDefault("id") is { Length: > 0 } id && id != "disabled")
        {
            ai.TryAdd(ApiKeyFor(id), value);
        }
    }

    public string Path => _path;

    // ============================================================ DPAPI helpers ========

    private static void EncryptSecrets(Dictionary<string, string> dict)
    {
        foreach (var key in dict.Keys.Where(IsSecret).ToArray())
        {
            // Already encrypted means it was loaded and could not be read: it goes back untouched.
            if (dict[key] is { Length: > 0 } plain && !IsUnreadableKey(plain))
            {
                dict[key] = EncryptedPrefix + EncryptString(plain);
            }
        }
    }

    private static void DecryptSecrets(Dictionary<string, string> dict)
    {
        foreach (var key in dict.Keys.Where(IsSecret).ToArray())
        {
            if (!IsUnreadableKey(dict[key]))
            {
                continue;
            }
            try
            {
                dict[key] = DecryptString(dict[key][EncryptedPrefix.Length..]);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
            {
                // Another user, another machine or a damaged value. See HasUnreadableApiKey.
            }
        }
    }

    private static bool IsSecret(string key) => key.StartsWith(ApiKeyPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Encrypt a string for at-rest storage. Uses Windows DPAPI when available — keys can only
    /// be decrypted by the same user on the same machine. On Linux / macOS we fall back to an
    /// AES-GCM scheme with the key derived from the user's home path + machine ID — that's
    /// obfuscation, not real protection, and we say so in SECURITY.md.
    /// </summary>
    private static string EncryptString(string plain)
    {
        var bytes = Encoding.UTF8.GetBytes(plain);
        if (OperatingSystem.IsWindows())
        {
            var enc = ProtectedData.Protect(bytes, optionalEntropy: null, scope: DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }
        return Convert.ToBase64String(LinuxEncrypt(bytes));
    }

    private static string DecryptString(string cipher)
    {
        var bytes = Convert.FromBase64String(cipher);
        if (OperatingSystem.IsWindows())
        {
            var dec = ProtectedData.Unprotect(bytes, optionalEntropy: null, scope: DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(dec);
        }
        return Encoding.UTF8.GetString(LinuxDecrypt(bytes));
    }

    private static byte[] DeriveLinuxKey()
    {
        // Cross-platform fallback: derive a 256-bit key from a stable per-user-per-machine
        // identifier. NOT real protection — anyone with read access to the user's home dir can
        // decrypt. Documented in SECURITY.md.
        var seed = (Environment.MachineName + "::" + Environment.UserName + "::cinder.v1");
        return SHA256.HashData(Encoding.UTF8.GetBytes(seed));
    }

    private static byte[] LinuxEncrypt(byte[] plain)
    {
        var key = DeriveLinuxKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ct = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plain, ct, tag);
        }
        var blob = new byte[nonce.Length + tag.Length + ct.Length];
        Buffer.BlockCopy(nonce, 0, blob, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, blob, nonce.Length, tag.Length);
        Buffer.BlockCopy(ct, 0, blob, nonce.Length + tag.Length, ct.Length);
        CryptographicOperations.ZeroMemory(key);
        return blob;
    }

    private static byte[] LinuxDecrypt(byte[] blob)
    {
        if (blob.Length < 12 + 16) throw new CryptographicException("Ciphertext too short.");
        var key = DeriveLinuxKey();
        var nonce = blob.AsSpan(0, 12);
        var tag = blob.AsSpan(12, 16);
        var ct = blob.AsSpan(28);
        var plain = new byte[ct.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(nonce, ct, tag, plain);
        }
        CryptographicOperations.ZeroMemory(key);
        return plain;
    }
}

/// <summary>
/// Thrown by <see cref="SettingsStore.Save"/> when a settings file exists but could not be read.
/// The file has not been changed. An <see cref="IOException"/>, so callers that already report
/// I/O failures report this one too.
/// </summary>
public sealed class SettingsUnreadableException(string path, string reason)
    : IOException($"The settings file {path} exists but could not be read ({reason}). " +
                  "It has been left as it is; fix or remove it, then save again.")
{
    public string SettingsPath { get; } = path;
}
