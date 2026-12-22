namespace Cinder.Native;

/// <summary>Enumerates VSS snapshots (Windows) or btrfs/LVM/ZFS snapshots (Linux).</summary>
public interface IShadowCopyEnumerator
{
    /// <summary>
    /// Every snapshot found. Throws when nothing could be asked at all: "there are none" and
    /// "it could not be found out" are different answers.
    /// </summary>
    IReadOnlyList<ShadowCopy> Enumerate();

    /// <summary>What the last <see cref="Enumerate"/> could not find out, one sentence each.</summary>
    IReadOnlyList<string> Problems => [];
}

/// <summary>A snapshot of a volume.</summary>
/// <param name="Id">The name its own system gives it.</param>
/// <param name="Origin">The volume it is of.</param>
/// <param name="CreatedUtc">When it was made, or null when the system does not say.</param>
/// <param name="Notes">Anything else worth showing.</param>
/// <param name="DevicePath">What to open to read it, when it is a device.</param>
public sealed record ShadowCopy(string Id, string Origin, DateTimeOffset? CreatedUtc, string? Notes, string? DevicePath = null);
