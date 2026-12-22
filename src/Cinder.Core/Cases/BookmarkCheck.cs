using System.Text.Json;
using Cinder.Core.Custody;

namespace Cinder.Core.Cases;

public enum BookmarkState
{
    /// <summary>The bookmark is as the custody log recorded it.</summary>
    Matches,

    /// <summary>The bookmark differs from what the custody log recorded.</summary>
    Changed,

    /// <summary>The log records the bookmark but not its row, as it did before rows were hashed.</summary>
    RowNotRecorded,

    /// <summary>The log has no entry for this bookmark.</summary>
    NotLogged,
}

/// <summary>Compares bookmarks, which are plain rows anyone can edit, with what the hash-chained log says about them.</summary>
public static class BookmarkCheck
{
    public static BookmarkState Check(Bookmark bookmark, IEnumerable<CustodyEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(bookmark);
        ArgumentNullException.ThrowIfNull(entries);

        var state = BookmarkState.NotLogged;
        foreach (var e in entries)
        {
            if (e.Action is not (CustodyAction.Annotation or CustodyAction.AiAction) || Read(e.DetailsJson) is not { } d
                || Long(d, "BookmarkId") != bookmark.Id || IsRemoval(d))
            {
                continue;
            }
            if (Differs(d, "Title", bookmark.Title) || Differs(d, "Note", bookmark.Note) || Differs(d, "Evidence", bookmark.EvidencePath))
            {
                return BookmarkState.Changed;
            }
            if (Text(d, "RowSha256") is not { } hash)
            {
                state = BookmarkState.RowNotRecorded;
            }
            else if (!string.Equals(hash, BookmarkStore.RowSha256(bookmark.RowJson), StringComparison.OrdinalIgnoreCase))
            {
                return BookmarkState.Changed;
            }
            else
            {
                return BookmarkState.Matches;
            }
        }
        return state;
    }

    private static bool IsRemoval(JsonElement d) =>
        Text(d, "Kind") is { } kind && !string.Equals(kind, "bookmark", StringComparison.Ordinal);

    private static bool Differs(JsonElement d, string property, string? stored) =>
        d.TryGetProperty(property, out var v) && !string.Equals(v.ValueKind == JsonValueKind.String ? v.GetString() : "", stored ?? "", StringComparison.Ordinal);

    private static JsonElement? Read(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement d, string name) =>
        d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement d, string name) =>
        d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
}
