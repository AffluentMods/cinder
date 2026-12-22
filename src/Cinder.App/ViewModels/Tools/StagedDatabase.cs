using Microsoft.Data.Sqlite;

namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// A private copy of a SQLite database, with its write-ahead log when there is one, in a
/// temporary folder. Parsers read the copy so a file locked by a running browser still opens,
/// so nothing is ever written next to the evidence, and so rows that are still only in the
/// <c>-wal</c> file (the most recent activity) are not missed.
/// </summary>
internal sealed class StagedDatabase : IDisposable
{
    private readonly string _folder;

    public string Path { get; }

    public StagedDatabase(string sourcePath)
    {
        _folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cinder-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        Path = System.IO.Path.Combine(_folder, "copy.sqlite");
        try
        {
            File.Copy(sourcePath, Path, overwrite: true);
            foreach (var suffix in new[] { "-wal" })
            {
                if (File.Exists(sourcePath + suffix))
                {
                    File.Copy(sourcePath + suffix, Path + suffix, overwrite: true);
                }
            }
            foreach (var f in Directory.EnumerateFiles(_folder))
            {
                // Copies inherit read-only from write-protected evidence; clear it so SQLite can
                // replay the log into the copy and so the copy can be deleted afterwards.
                File.SetAttributes(f, FileAttributes.Normal);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Connection string for the copy. Not pooled, so the file is released on dispose.</summary>
    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = Path,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false,
    }.ToString();

    public void Dispose()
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
        }
        catch
        {
            // A temp copy that cannot be removed is not worth failing a parse over.
        }
    }
}
