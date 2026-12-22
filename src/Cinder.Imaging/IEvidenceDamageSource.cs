namespace Cinder.Imaging;

/// <summary>
/// Implemented by the streams <see cref="EvidenceOpener"/> and the container readers hand out
/// when the media they expose is decoded from a container that can be damaged. A chunk that
/// cannot be decoded is zero-filled so offsets stay true, which means the bytes alone do not
/// say whether they are evidence or filler: this is where a consumer finds out.
///
/// <para>The list grows as the stream is read, so it is only complete once the caller has read
/// everything it is going to read. Anything that reports on a whole image (a hash, a
/// conversion, a carve) should check it afterwards and say so when it is not empty.</para>
/// </summary>
public interface IEvidenceDamageSource
{
    /// <summary>Indexes of the chunks that were zero-filled so far, in the order first read.</summary>
    IReadOnlyList<int> DamagedChunks { get; }
}

/// <summary>
/// Implemented by the streams of containers that record which parts of the source their own
/// acquisition could not read. The container is sound and its hashes match, yet the media holds
/// filler in these ranges, so anything made from it has to carry the list along.
/// </summary>
public interface IUnreadableRangeSource
{
    /// <summary>Ranges of the media that are filler, by byte offset, as the container records them.</summary>
    IReadOnlyList<UnreadableRange> UnreadableRanges { get; }
}

/// <summary>
/// Thrown for a disk image in a format Cinder does not read (Ex01, L01, VMDK, QCOW, VDI), where
/// carrying on with the file's own bytes would present container structure as disk contents.
/// </summary>
public sealed class UnsupportedImageException : NotSupportedException
{
    public UnsupportedImageException(string kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    /// <summary>What the file is, for a sentence: "a VMDK virtual disk".</summary>
    public string Kind { get; }
}
