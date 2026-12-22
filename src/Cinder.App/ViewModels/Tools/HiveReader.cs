using System.Globalization;

namespace Cinder.App.ViewModels.Tools;

/// <summary>Helpers shared by the registry-backed tools.</summary>
internal static class HiveReader
{
    /// <summary>Opens and parses a hive, turning "this is not a hive" into a sentence an examiner can act on.</summary>
    public static global::Registry.RegistryHive Open(string path, bool recoverDeleted = false)
    {
        try
        {
            var hive = new global::Registry.RegistryHive(path) { RecoverDeleted = recoverDeleted };
            hive.ParseHive();
            return hive;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The library repeats the full path in its message; the file is already named.
            var reason = ex.Message.Replace(path, "the file", StringComparison.OrdinalIgnoreCase);
            throw new InvalidOperationException(
                $"{Path.GetFileName(path)} could not be read as a Windows registry hive: {reason}", ex);
        }
    }

    public static string Value(global::Registry.Abstractions.RegistryKey key, string name) =>
        key.Values.FirstOrDefault(v => string.Equals(v.ValueName, name, StringComparison.OrdinalIgnoreCase))?.ValueData ?? "";

    public static byte[]? RawValue(global::Registry.Abstractions.RegistryKey key, string name) =>
        key.Values.FirstOrDefault(v => string.Equals(v.ValueName, name, StringComparison.OrdinalIgnoreCase))?.ValueDataRaw;

    public static string LastWrite(global::Registry.Abstractions.RegistryKey key) =>
        key.LastWriteTime?.ToString("u", CultureInfo.InvariantCulture) ?? "";

    /// <summary>The ControlSet00N keys of a SYSTEM hive, in name order. Empty for any other hive.</summary>
    public static List<global::Registry.Abstractions.RegistryKey> ControlSets(global::Registry.RegistryHive hive)
    {
        var sets = new List<global::Registry.Abstractions.RegistryKey>();
        foreach (var name in hive.Root.SubKeys
                     .Select(k => k.KeyName)
                     .Where(n => n.StartsWith("ControlSet", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (hive.GetKey(name) is { } key)
            {
                sets.Add(key);
            }
        }
        return sets;
    }
}
