using System.Globalization;
using System.Text;

namespace Cinder.Reports;

/// <summary>
/// Plain text on its way into a report. Dates and numbers are written the same way whatever
/// the examining computer's language, and characters that hide or reorder text are shown.
/// </summary>
internal static class ReportText
{
    /// <summary>"2026-01-02 03:04:05 UTC", in the Gregorian calendar whatever the system uses.</summary>
    public static string Utc(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";

    public static string Number(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>
    /// The text with invisible characters written out, as <c>[U+202E]</c>. A right-to-left
    /// override makes <c>cod.exe</c> read as <c>exe.doc</c>, and a zero-width space makes two
    /// different names look the same; a reader has to be able to see both. Line breaks and
    /// tabs are kept. Joiners stay where a script or an emoji needs them. Characters in
    /// <paramref name="also"/> are written out too.
    /// </summary>
    public static string Visible(string? text, IReadOnlySet<int>? also = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                var rune = new Rune(c, text[i + 1]);
                if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format || also?.Contains(rune.Value) == true)
                {
                    sb ??= new StringBuilder(text, 0, i, text.Length + 16);
                    Mark(sb, rune.Value);
                }
                else
                {
                    sb?.Append(c).Append(text[i + 1]);
                }
                i++;
                continue;
            }

            var hidden = c switch
            {
                '\t' or '\n' or '\r' => false,
                '\u200C' or '\u200D' => !JoinerBelongs(text, i),
                '\u2028' or '\u2029' or '\u115F' or '\u1160' or '\u3164' or '\uFFA0' => true,
                _ => char.IsControl(c) || char.IsSurrogate(c) || c >= '\uFFFE'
                    || char.GetUnicodeCategory(c) == UnicodeCategory.Format
                    || also?.Contains(c) == true,
            };
            if (!hidden)
            {
                sb?.Append(c);
                continue;
            }
            sb ??= new StringBuilder(text, 0, i, text.Length + 16);
            Mark(sb, c);
        }
        return sb?.ToString() ?? text;
    }

    private static void Mark(StringBuilder sb, int codePoint) =>
        sb.Append("[U+").Append(codePoint.ToString("X4", CultureInfo.InvariantCulture)).Append(']');

    /// <summary>
    /// Persian, Hindi and their neighbours are spelled with joiners, and emoji are built with
    /// them. Between Latin letters a joiner has no job except to hide.
    /// </summary>
    private static bool JoinerBelongs(string text, int i)
    {
        if (i == 0 || i + 1 >= text.Length)
        {
            return false;
        }
        var before = text[i - 1];
        return before is (>= '\u0600' and <= '\u0DFF') || char.IsLowSurrogate(before) || before == '\uFE0F'
            || char.GetUnicodeCategory(before) == UnicodeCategory.OtherSymbol;
    }
}
