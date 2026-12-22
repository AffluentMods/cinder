using Cinder.App.Services;
using Cinder.Core.Evidence;
using Microsoft.Data.Sqlite;

namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// A private copy of a database, with its write-ahead log and rollback journal when there are
/// any, in a temporary folder of its own. Parsers read the copy so a file locked by a running
/// browser still opens, so nothing is ever written next to the evidence, and so rows that are
/// still only in the <c>-wal</c> file (the most recent activity) are not missed.
/// </summary>
internal sealed class StagedDatabase : IDisposable
{
    private readonly string _folder;

    public string Path { get; }

    /// <summary>The folder the copy is in. Everything in it is removed on dispose.</summary>
    public string Folder => _folder;

    /// <param name="sourcePath">The database to copy. Only ever read.</param>
    /// <param name="coverage">Told when a log beside the database could not be copied, because recent rows are then missing.</param>
    /// <param name="stagingRoot">Where to make the folder; the system's temporary folder by default.</param>
    /// <param name="fileName">The copy's name, for a format that cares what its file is called.</param>
    public StagedDatabase(string sourcePath, ScanCompleteness? coverage = null, string? stagingRoot = null, string fileName = "copy.sqlite")
    {
        _folder = System.IO.Path.Combine(stagingRoot ?? System.IO.Path.GetTempPath(), "cinder-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        Path = System.IO.Path.Combine(_folder, fileName);
        try
        {
            Copy(sourcePath, Path);
            // The -shm file is not copied: SQLite rebuilds it from the log.
            foreach (var (suffix, holds) in new[] { ("-wal", "the most recent rows"), ("-journal", "the state before an unfinished change") })
            {
                if (!File.Exists(sourcePath + suffix))
                {
                    continue;
                }
                try
                {
                    Copy(sourcePath + suffix, Path + suffix);
                }
                catch (Exception ex) when (coverage is not null && ex is IOException or UnauthorizedAccessException)
                {
                    File.Delete(Path + suffix);
                    coverage!.Add(ScanGapKind.UnreadFile, sourcePath + suffix, $"could not be copied, so {holds} may be missing: {ex.Message}");
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void Copy(string from, string to)
    {
        File.Copy(from, to, overwrite: true);
        // Copies inherit read-only from write-protected evidence; clear it so the log can be
        // replayed into the copy and so the copy can be deleted afterwards.
        File.SetAttributes(to, FileAttributes.Normal);
    }

    /// <summary>Connection string for the copy. Not pooled, so the file is released on dispose.</summary>
    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = Path,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false,
    }.ToString();

    /// <summary>
    /// Removes the copy. It is a copy of evidence, so one that cannot be removed is not passed
    /// over: the examiner is told where it is and can delete it.
    /// </summary>
    public void Dispose()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(_folder))
                {
                    foreach (var f in Directory.EnumerateFiles(_folder))
                    {
                        File.SetAttributes(f, FileAttributes.Normal);
                    }
                    Directory.Delete(_folder, recursive: true);
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A virus scanner often holds a new file for a moment.
                if (attempt < 3)
                {
                    Thread.Sleep(50 << attempt);
                    continue;
                }
                Serilog.Log.Warning(ex, "Could not remove the temporary copy of evidence in {Folder}", _folder);
                ShellNotice.Error($"A temporary copy of evidence could not be removed. Delete this folder yourself: {_folder} ({ex.Message})");
                return;
            }
        }
    }
}
