namespace Cinder.App.ViewModels.Tools;

/// <summary>Row-budget bookkeeping shared by parsers that read several sources into one grid.</summary>
internal static class RowBudgets
{
    /// <summary>
    /// Adds up to <paramref name="budget"/> rows from <paramref name="items"/> to
    /// <paramref name="into"/> and returns true when the source held more than that. Each source
    /// gets its own budget, so one large table cannot starve the ones read after it, and
    /// "exactly the budget" is not mistaken for "cut short". An item mapped to null is skipped.
    /// </summary>
    public static bool Take<T>(IEnumerable<T> items, int budget, ICollection<object> into, Func<T, object?> toRow)
    {
        var added = 0;
        foreach (var item in items)
        {
            if (added >= budget)
            {
                return true;
            }
            if (toRow(item) is { } row)
            {
                into.Add(row);
                added++;
            }
        }
        return false;
    }
}
