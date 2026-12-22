using System.Text.Json;
using Cinder.App.ViewModels;
using Cinder.Core.Cases;
using Cinder.Core.Custody;

namespace Cinder.App.Tests;

/// <summary>Case files in a temporary folder, and what their custody logs hold.</summary>
internal static class TestCases
{
    public static async Task<CaseSession> NewAsync(string folder, string name)
    {
        var path = Path.Combine(folder, name + ".cinder");
        var store = new CaseStore(path);
        var c = await new CaseService(store, new CustodyLog(store)).CreateAsync(name, "examiner", null);
        return new CaseSession(c.Id, name, "examiner", path, DateTimeOffset.UtcNow);
    }

    public static async Task<List<JsonElement>> DetailsAsync(CaseSession session, string action)
    {
        var entries = await new CustodyLog(new CaseStore(session.Path!)).ListAsync(session.Id);
        return [.. entries.Where(e => e.Action == action).OrderBy(e => e.Id).Select(e => JsonDocument.Parse(e.DetailsJson!).RootElement)];
    }
}
