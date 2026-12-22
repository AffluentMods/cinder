using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace Cinder.Plugins;

/// <summary>
/// The native libraries of one plugin, loaded from a private copy that was checked.
///
/// <para>A native library can only be loaded by path. Hashing the file in the plugin folder and
/// then loading it from there are two separate reads, with time in between to replace it, and
/// Windows also takes whatever <em>that</em> library imports from the same folder without asking
/// anyone. So every approved file is copied to a new directory only this user can write to, the
/// copy is hashed, and the library is loaded from there: what it imports is found only if it was
/// approved too. Each copy stays open without write or delete sharing, so on Windows it cannot be
/// changed for as long as the process runs.</para>
/// </summary>
internal sealed class ApprovedNativeLibraries(string pluginDirectory, IReadOnlySet<string> trustedHashes)
{
    private const string DirectoryPrefix = "cinder-plugin-native-";

    private static readonly string[] Extensions = [".dll", ".so", ".dylib"];

    private readonly Lock _gate = new();
    private readonly List<FileStream> _held = [];
    private string? _privateDirectory;

    /// <summary>
    /// The checked copy of <paramref name="fileName"/>, or null when the file has no approved
    /// hash; <paramref name="sha256"/> is what the file in the plugin folder hashed to.
    /// </summary>
    public string? Find(string fileName, out string sha256)
    {
        lock (_gate)
        {
            // Read once: the bytes that are hashed are the bytes that are written.
            var bytes = File.ReadAllBytes(Path.Combine(pluginDirectory, fileName));
            sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!trustedHashes.Contains(sha256))
            {
                return null;
            }
            _privateDirectory ??= CopyApproved();
            var copy = Path.Combine(_privateDirectory, fileName);
            if (!File.Exists(copy))
            {
                Hold(copy, bytes, sha256);
            }
            else if (HashOf(copy) != sha256)
            {
                // Two approved files used the same name one after the other; the first is loaded.
                throw new FileLoadException($"'{fileName}' changed in the plugin folder after it was first used.", fileName);
            }
            return copy;
        }
    }

    private string CopyApproved()
    {
        RemoveLeftovers();
        // Mode 0700 on Linux and macOS; in the user's own temp folder on Windows.
        var directory = Directory.CreateTempSubdirectory(
            DirectoryPrefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove(directory);

        foreach (var path in Directory.EnumerateFiles(pluginDirectory).Where(IsNativeName))
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue; // not available to the library that imports it, which then fails to load
            }
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (trustedHashes.Contains(hash))
            {
                Hold(Path.Combine(directory, Path.GetFileName(path)), bytes, hash);
            }
        }
        return directory;
    }

    private static bool IsNativeName(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
        || Path.GetFileName(path).Contains(".so.", StringComparison.Ordinal);

    /// <summary>Writes the copy, reopens it so nobody can write to it, and checks it through that handle.</summary>
    private void Hold(string copy, byte[] bytes, string sha256)
    {
        using (var write = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            write.Write(bytes);
        }
        var handle = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexStringLower(SHA256.HashData(handle)) != sha256)
        {
            handle.Dispose();
            throw new FileLoadException($"The checked copy of '{Path.GetFileName(copy)}' was changed while it was written.", copy);
        }
        _held.Add(handle);
    }

    private static string HashOf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Windows cannot delete a library that is loaded, so a run removes what earlier runs left.</summary>
    private static void RemoveLeftovers()
    {
        foreach (var directory in Directory.EnumerateDirectories(Path.GetTempPath(), DirectoryPrefix + "*"))
        {
            var owner = Path.GetFileName(directory)[DirectoryPrefix.Length..].Split('-')[0];
            if (int.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && !IsRunning(id))
            {
                Remove(directory);
            }
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void Remove(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use, or another user's: a later run tries again.
        }
    }
}
