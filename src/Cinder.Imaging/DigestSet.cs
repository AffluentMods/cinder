using System.Security.Cryptography;

namespace Cinder.Imaging;

/// <summary>Finished digests, as bytes for a container and as text for everything else.</summary>
internal sealed record Digests(byte[]? Md5, byte[]? Sha1, byte[]? Sha256)
{
    public string? Md5Hex => Hex(Md5);
    public string? Sha1Hex => Hex(Sha1);
    public string? Sha256Hex => Hex(Sha256);

    private static string? Hex(byte[]? b) => b is null ? null : Convert.ToHexStringLower(b);
}

/// <summary>The digests of one stream of bytes, each computed on its own thread.</summary>
internal sealed class DigestSet(bool md5, bool sha1, bool sha256) : IDisposable
{
    private readonly IncrementalHash? _md5 = md5 ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
    private readonly IncrementalHash? _sha1 = sha1 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
    private readonly IncrementalHash? _sha256 = sha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;

    /// <summary>
    /// Adds a block. The digests run side by side, so the slowest one sets the pace instead of
    /// the sum of all three. The block must not change until the task is done, and the next
    /// block must wait for it.
    /// </summary>
    public Task AppendAsync(ReadOnlyMemory<byte> block) =>
        Task.WhenAll(new[] { _md5, _sha1, _sha256 }
            .Where(h => h is not null)
            .Select(h => Task.Run(() => h!.AppendData(block.Span))));

    /// <summary>The digests of what was added so far. More can be added afterwards.</summary>
    public Digests Current() => new(_md5?.GetCurrentHash(), _sha1?.GetCurrentHash(), _sha256?.GetCurrentHash());

    public void Dispose()
    {
        _md5?.Dispose();
        _sha1?.Dispose();
        _sha256?.Dispose();
    }
}
