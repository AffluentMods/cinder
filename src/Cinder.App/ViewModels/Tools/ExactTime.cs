using System.Globalization;

namespace Cinder.App.ViewModels.Tools;

/// <summary>NTFS times as text, with all seven decimals.</summary>
internal static class ExactTime
{
    /// <summary>
    /// UTC with every 100 ns tick the file system recorded. The decimals are evidence: Windows
    /// fills them in, and a time that ends in .0000000 was usually set by a program.
    /// </summary>
    public static string Utc(DateTimeOffset? t) =>
        t?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture) ?? "";
}
