using System.Text;
using Cinder.Core.Evidence;
using Cinder.Search;

namespace Cinder.App.Services;

/// <summary>
/// Puts every file under a folder into a <see cref="CaseIndex"/>. A file is always added, at
/// least by its name and path; when its text is not in the index, or not all of it, that is
/// recorded in the <see cref="ScanCompleteness"/>, so "no results" is never said of text that
/// was never read.
/// </summary>
internal static class FolderIndexer
{
    /// <summary>
    /// Largest file whose contents are indexed. Larger ones are disk images, virtual machines and
    /// memory dumps, which have tools of their own and would make the index as big as themselves.
    /// </summary>
    internal const long DefaultMaxBytes = 2L << 30;

    /// <summary>Formats whose text is not visible in the bytes of the file.</summary>
    private static readonly HashSet<string> Packed = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".xlsx", ".xlsm", ".pptx", ".odt", ".ods", ".odp", ".epub", ".pdf",
    };

    /// <summary>
    /// Formats with markup between the words. The bare text is indexed so that a phrase is
    /// found across a tag, and the source as well, because links and hidden parts are in it.
    /// </summary>
    private static readonly HashSet<string> MarkedUp = new(StringComparer.OrdinalIgnoreCase)
    {
        ".rtf", ".html", ".htm", ".xml", ".xhtml",
    };

    /// <summary>Returns the number of files added. The caller commits.</summary>
    public static async Task<int> RunAsync(
        string root, CaseIndex index, ScanCompleteness completeness, IProgress<int>? progress,
        CancellationToken ct, long maxBytes = DefaultMaxBytes)
    {
        // Until the run has finished, the index on disk says so, in case the program is closed.
        index.SetCoverage(root, "indexing did not finish, so files are missing.");
        index.Commit();

        var added = 0;
        foreach (var path in EvidenceFolder.Files(root, completeness, ct))
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            var doc = new IndexableDoc(
                Id: path,       // so indexing the folder again replaces each file
                Source: "file",
                User: null,
                Path: path,
                Summary: Path.GetFileName(path),
                Text: null,
                Timestamp: Modified(info),
                Tags: [Path.GetExtension(path).TrimStart('.')]);
            try
            {
                using var text = await OpenAsync(info, maxBytes, completeness, ct);
                index.IndexDocument(doc, text, ct);
            }
            catch (EvidenceReadException ex)
            {
                completeness.Add(ScanGapKind.UnreadFile, path, ex.Message);
                index.IndexDocument(doc);
            }
            if (++added % 25 == 0)
            {
                progress?.Report(added);
            }
        }
        index.SetCoverage(root, completeness.IsComplete ? null : completeness.Describe());
        return added;
    }

    private static DateTimeOffset? Modified(FileInfo info)
    {
        try
        {
            return new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static async Task<TextReader> OpenAsync(FileInfo info, long maxBytes, ScanCompleteness completeness, CancellationToken ct)
    {
        FileStream file;
        long length;
        try
        {
            // Others may keep it open: a file in use is still evidence.
            file = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            length = file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceReadException(ex);
        }
        try
        {
            if (length > maxBytes)
            {
                await file.DisposeAsync();
                completeness.Add(ScanGapKind.LimitReached, info.FullName, $"larger than {maxBytes:N0} bytes, so only its name is in the index");
                return TextReader.Null;
            }

            var packed = Packed.Contains(info.Extension);
            if (length > 0 && (packed || MarkedUp.Contains(info.Extension)))
            {
                var read = await DocumentReader.ReadAsync(info.FullName, ct);
                ct.ThrowIfCancellationRequested();      // the reader reports a stop as a failed file
                if (read.Success)
                {
                    if (packed && read.Text.Length > DocumentReader.MaxOutputChars)
                    {
                        completeness.Add(ScanGapKind.LimitReached, info.FullName, $"only the first {DocumentReader.MaxOutputChars:N0} characters of its text are in the index");
                    }
                    return new EvidenceText(new StringReader(read.Text), Raw(file));
                }
                if (packed)
                {
                    completeness.Add(ScanGapKind.UnreadFile, info.FullName, "its text could not be extracted: " + read.Status);
                }
            }
            return new EvidenceText(Raw(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await file.DisposeAsync();
            throw new EvidenceReadException(ex);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    /// <summary>The bytes of a file as text: as a text file where it is one, or the readable parts of anything else.</summary>
    private static TextReader Raw(FileStream file)
    {
        var head = new byte[1 << 16];
        var n = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        file.Position = 0;
        return EncodingOf(head.AsSpan(0, n)) is { } encoding
            ? new StreamReader(file, encoding, detectEncodingFromByteOrderMarks: true)
            : new ReadableText(file);
    }

    /// <summary>The encoding of a text file, judged by its beginning, or null for anything else.</summary>
    private static Encoding? EncodingOf(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith<byte>([0xFF, 0xFE]) || head.StartsWith<byte>([0xFE, 0xFF]) || head.StartsWith<byte>([0xEF, 0xBB, 0xBF]))
        {
            return Encoding.UTF8;       // the mark itself decides which
        }
        foreach (var b in head)
        {
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0C or 0x1B))
            {
                return null;
            }
        }
        // A character cut in half at the end of the sample does not count against UTF-8.
        for (var cut = 0; cut <= 3 && cut <= head.Length; cut++)
        {
            if (System.Text.Unicode.Utf8.IsValid(head[..^cut]))
            {
                return Encoding.UTF8;
            }
        }
        return Encoding.Latin1;
    }

    /// <summary>A file could not be read. Kept apart from a failure to write the index, which has to end the run.</summary>
    private sealed class EvidenceReadException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Several texts one after the other.</summary>
    private sealed class EvidenceText(params TextReader[] parts) : TextReader
    {
        private int _part;

        public override int Read(char[] buffer, int index, int count)
        {
            try
            {
                while (_part < parts.Length)
                {
                    var n = parts[_part].Read(buffer, index, count);
                    if (n > 0 || count == 0)
                    {
                        return n;
                    }
                    if (++_part < parts.Length)
                    {
                        buffer[index] = '\n';
                        return 1;
                    }
                }
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new EvidenceReadException(ex);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var part in parts)
                {
                    part.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
