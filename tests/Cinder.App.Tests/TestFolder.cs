using Microsoft.Data.Sqlite;

namespace Cinder.App.Tests;

internal static class TestFolder
{
    /// <summary>
    /// Deletes a test's folder. View models of earlier tests still follow the open case, and one
    /// may be reading a case file in the background for a moment, so a file in use is tried again.
    /// </summary>
    public static void Delete(string path)
    {
        for (var i = 0; ; i++)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 100)
            {
                Thread.Sleep(20);
            }
        }
    }
}
