using System.Text;
using Microsoft.Data.Sqlite;

namespace Cinder.Search;

public enum HashSetVerdict { Unknown, Known, Notable, Whitelisted, Blocked }

public sealed record HashSetMatch(string Hash, HashSetVerdict Verdict, string SetName, string? Label);

/// <summary>What an import did.</summary>
/// <param name="Added">Hashes that were not in the set before. A file has one per algorithm.</param>
/// <param name="AlreadyPresent">Hashes that were; NSRL lists many files more than once.</param>
/// <param name="Rejected">Lines that hold no valid hash, or an invalid one, and were left out as a whole.</param>
/// <param name="FirstRejected">Which line that was first, and why.</param>
public sealed record HashSetImportResult(long Added, long AlreadyPresent, long Rejected, string? FirstRejected);

/// <summary>The file is not a hash-set database, or the list is not one that can be imported.</summary>
public sealed class HashSetFormatException(string message) : IOException(message);

/// <summary>
/// Hash-set lookup. Backed by a SQLite file (one row per known hash), so an NSRL list of a
/// hundred million hashes never has to fit in memory. A digest is stored in lower-case hex
/// under its algorithm: md5, sha1, sha256 or blake3.
/// </summary>
public sealed class HashSetService : IDisposable
{
    private static readonly string[] Columns = ["algorithm", "digest", "verdict", "set_name", "label"];

    private readonly SqliteConnection _conn;

    private HashSetService(string path, SqliteOpenMode mode)
    {
        // No pooling: a pooled connection keeps the file locked after Dispose.
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        try
        {
            _conn.Open();
        }
        catch
        {
            _conn.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a hash set. Any other file is refused without a byte of it being changed: a .db file
    /// picked by mistake may well be a browser's or a phone's, that is, evidence.
    /// </summary>
    /// <exception cref="HashSetFormatException">The file is not a hash set.</exception>
    public static HashSetService Open(string path, bool readOnly = false)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"{path} does not exist.", path);
        }
        using (var check = new HashSetService(path, SqliteOpenMode.ReadOnly))
        {
            check.EnsureIsHashSet();
        }
        return new HashSetService(path, readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite);
    }

    /// <summary>Creates an empty hash set. A file that is already there and is not empty is refused.</summary>
    public static HashSetService Create(string path)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            throw new IOException("there is already a file with that name. Pick another name, or open it if it is a hash set.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var service = new HashSetService(path, SqliteOpenMode.ReadWriteCreate);
        using var cmd = service._conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE hash_set_entries (
                algorithm TEXT NOT NULL,
                digest    TEXT NOT NULL,
                verdict   TEXT NOT NULL,
                set_name  TEXT NOT NULL,
                label     TEXT NULL,
                PRIMARY KEY (algorithm, digest)
            );
            CREATE INDEX ix_set_name ON hash_set_entries(set_name);
            """;
        cmd.ExecuteNonQuery();
        return service;
    }

    private void EnsureIsHashSet()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM pragma_table_info('hash_set_entries');";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                found.Add(r.GetString(0));
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 26)     // SQLITE_NOTADB
        {
            throw new HashSetFormatException("it is not a database.");
        }
        if (!Columns.All(found.Contains))
        {
            throw new HashSetFormatException("it is a database, but not a Cinder hash set. It was not changed.");
        }
    }

    public HashSetMatch? Lookup(string algorithm, string digest)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT verdict, set_name, label FROM hash_set_entries WHERE algorithm=@a AND digest=@d LIMIT 1;";
        cmd.Parameters.AddWithValue("@a", algorithm.ToLowerInvariant());
        cmd.Parameters.AddWithValue("@d", digest.ToLowerInvariant());
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            return null;
        }
        return new HashSetMatch(digest, ParseVerdict(r.GetString(0)), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
    }

    /// <summary>
    /// Imports an NSRL list: comma-separated, with a first line that names the columns, as in
    /// <c>"SHA-1","MD5","CRC32","FileName","FileSize",...</c>. The columns are found by name, in
    /// any order; SHA-256 is taken as well where there is one. All or nothing: a list that turns
    /// out to be unusable, an error or a cancel leaves the hash set as it was.
    /// </summary>
    /// <exception cref="HashSetFormatException">The columns are not named, or no line holds a valid hash.</exception>
    public HashSetImportResult ImportNsrlCsv(string csvPath, string setName, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        using var reader = new StreamReader(csvPath, Encoding.UTF8);
        var fields = new List<string>();
        var names = reader.ReadLine() is { } header && Split(header, fields)
            ? fields.Select(f => f.Trim().Replace("-", "", StringComparison.Ordinal).ToLowerInvariant()).ToList()
            : [];
        var hashes = new (string Algorithm, int Length)[] { ("sha1", 40), ("md5", 32), ("sha256", 64) }
            .Select(h => (h.Algorithm, h.Length, Column: names.IndexOf(h.Algorithm)))
            .Where(h => h.Column >= 0)
            .ToArray();
        if (hashes.Length == 0)
        {
            throw new HashSetFormatException("its first line does not name a SHA-1, MD5 or SHA-256 column, so there is no telling which hash is which.");
        }
        var nameColumn = names.IndexOf("filename");

        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO hash_set_entries(algorithm,digest,verdict,set_name,label) VALUES (@a,@d,'known',@s,@l);";
        var pa = cmd.Parameters.Add("@a", SqliteType.Text);
        var pd = cmd.Parameters.Add("@d", SqliteType.Text);
        cmd.Parameters.Add("@s", SqliteType.Text).Value = setName;
        var pl = cmd.Parameters.Add("@l", SqliteType.Text);

        long added = 0, present = 0, rejected = 0, lineNumber = 1;
        string? firstRejected = null;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if ((lineNumber & 0xFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(lineNumber);
            }
            if (line.Length == 0)
            {
                continue;
            }
            if (Problem(line, fields, hashes) is { } problem)
            {
                rejected++;
                firstRejected ??= $"line {lineNumber:N0}: {problem}";
                continue;
            }
            pl.Value = nameColumn >= 0 && nameColumn < fields.Count && fields[nameColumn].Length > 0 ? fields[nameColumn] : DBNull.Value;
            foreach (var (algorithm, _, column) in hashes)
            {
                var digest = fields[column].Trim();
                if (digest.Length == 0)
                {
                    continue;
                }
                pa.Value = algorithm;
                pd.Value = digest.ToLowerInvariant();
                if (cmd.ExecuteNonQuery() > 0)
                {
                    added++;
                }
                else
                {
                    present++;
                }
            }
        }
        if (added + present == 0)
        {
            throw new HashSetFormatException(firstRejected is null ? "there is no hash in it." : $"no line of it holds a valid hash ({firstRejected}).");
        }
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        return new HashSetImportResult(added, present, rejected, firstRejected);
    }

    /// <summary>Splits the line, and says what is wrong with its hashes, if anything.</summary>
    private static string? Problem(string line, List<string> fields, (string Algorithm, int Length, int Column)[] hashes)
    {
        if (!Split(line, fields))
        {
            return "a quotation mark is not closed";
        }
        var any = false;
        foreach (var (algorithm, length, column) in hashes)
        {
            if (column >= fields.Count)
            {
                return "it has too few columns";
            }
            var digest = fields[column].AsSpan().Trim();
            if (digest.Length == 0)
            {
                continue;
            }
            if (digest.Length != length || digest.ContainsAnyExcept(HexDigits))
            {
                return $"the {algorithm} column does not hold a {algorithm} hash";
            }
            any = true;
        }
        return any ? null : "it has no hash";
    }

    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>One CSV line into <paramref name="fields"/>. A field in quotes may hold commas, and "" for a quote.</summary>
    private static bool Split(string line, List<string> fields)
    {
        fields.Clear();
        var at = 0;
        while (true)
        {
            if (at < line.Length && line[at] == '"')
            {
                var from = ++at;
                while (true)
                {
                    at = line.IndexOf('"', at);
                    if (at < 0)
                    {
                        return false;
                    }
                    if (at + 1 < line.Length && line[at + 1] == '"')
                    {
                        at += 2;
                        continue;
                    }
                    break;
                }
                fields.Add(line[from..at].Replace("\"\"", "\"", StringComparison.Ordinal));
                at = line.IndexOf(',', at);
            }
            else
            {
                var comma = line.IndexOf(',', at);
                fields.Add(comma < 0 ? line[at..] : line[at..comma]);
                at = comma;
            }
            if (at < 0)
            {
                return true;
            }
            at++;
        }
    }

    private static HashSetVerdict ParseVerdict(string s) => s switch
    {
        "known" => HashSetVerdict.Known,
        "notable" => HashSetVerdict.Notable,
        "whitelisted" => HashSetVerdict.Whitelisted,
        "blocked" => HashSetVerdict.Blocked,
        _ => HashSetVerdict.Unknown,
    };

    public void Dispose() => _conn.Dispose();
}
