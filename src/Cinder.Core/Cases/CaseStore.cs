using System.Globalization;
using System.Reflection;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Cinder.Core.Cases;

/// <summary>
/// Opens / creates Cinder case databases. Each case is a single SQLite file. Schema migrations
/// live as embedded SQL resources under <c>Sql/Migrations/</c> and are applied on
/// <see cref="Migrate"/>. Migration filenames sort lexically (e.g. <c>0001_initial.sql</c>);
/// applied versions are tracked in the <c>schema_migrations</c> table inside the case file.
/// </summary>
public sealed class CaseStore
{
    /// <summary>Latest schema version known to this build. Bumped when a new migration ships.</summary>
    public const int CurrentSchemaVersion = 6;

    private const string MigrationResourcePrefix = "Cinder.Core.Sql.Migrations.";

    private readonly string _connectionString;
    private readonly string _path;

    public CaseStore(string casePath)
        : this(casePath, readOnly: false)
    {
    }

    private CaseStore(string casePath, bool readOnly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(casePath);
        _path = casePath;
        IsReadOnly = readOnly;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = casePath,
            ForeignKeys = true,
            // A pooled handle outlives the read, and a file someone only asked to look at
            // should not stay locked afterwards.
            Pooling = !readOnly,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        }.ToString();
    }

    /// <summary>
    /// Opens an existing case for looking only. Nothing done through the returned store can
    /// change a byte of the file, whatever it turns out to be: SQLite itself refuses the write.
    /// Verification, summaries and anything else that inspects a file someone else produced must
    /// come through here.
    /// </summary>
    public static CaseStore OpenReadOnly(string casePath) => new(casePath, readOnly: true);

    /// <summary>True when this store can only read.</summary>
    public bool IsReadOnly { get; }

    /// <summary>
    /// What the file at <paramref name="casePath"/> is, found out without writing to it. Never
    /// throws for a file that is simply not a case.
    /// </summary>
    public static CaseFileState Inspect(string casePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(casePath);
        var info = new FileInfo(casePath);
        if (!info.Exists || info.Length == 0)
        {
            return CaseFileState.Empty;
        }
        try
        {
            using var conn = OpenReadOnly(casePath).Open();
            return Classify(conn, null);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == NotADatabase)
        {
            return CaseFileState.NotACase;
        }
    }

    /// <summary>SQLITE_NOTADB: the file is not an SQLite database at all.</summary>
    private const int NotADatabase = 26;

    private static CaseFileState Classify(SqliteConnection conn, SqliteTransaction? tx)
    {
        var tables = conn.Query<string>(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';",
            transaction: tx).ToHashSet(StringComparer.Ordinal);
        if (tables.Count == 0)
        {
            return CaseFileState.Empty;
        }
        if (!tables.Contains("schema_migrations") || !tables.Contains("cases") || !tables.Contains("custody_entries"))
        {
            return CaseFileState.NotACase;
        }
        // Another program can have tables with these names; the first migration's own columns settle it.
        var caseColumns = conn.Query<string>("SELECT name FROM pragma_table_info('cases');", transaction: tx)
            .ToHashSet(StringComparer.Ordinal);
        if (!caseColumns.IsSupersetOf(["id", "name", "examiner", "created_utc", "schema_version"]))
        {
            return CaseFileState.NotACase;
        }

        var applied = conn.Query<string>("SELECT name FROM schema_migrations;", transaction: tx).ToList();
        var known = LoadMigrations().Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        if (!known.IsSupersetOf(applied))
        {
            return CaseFileState.Newer;
        }
        return known.IsSubsetOf(applied) ? CaseFileState.Current : CaseFileState.NeedsUpgrade;
    }

    /// <summary>
    /// Refuses a file that is not a case, or is one from a newer Cinder, with a sentence for the
    /// examiner. An empty or missing file is refused too: there is nothing in it to open.
    /// </summary>
    public void EnsureIsCase()
    {
        switch (Inspect(_path))
        {
            case CaseFileState.Empty:
                throw new CaseFileException(CaseFileState.Empty, $"{Path.GetFileName(_path)} is empty or missing, so there is no case in it.");
            case CaseFileState.NotACase:
                throw NotACase();
            case CaseFileState.Newer:
                throw Newer();
        }
    }

    private CaseFileException NotACase() => new(CaseFileState.NotACase,
        $"{Path.GetFileName(_path)} is not a Cinder case file. It was not changed.");

    private CaseFileException Newer() => new(CaseFileState.Newer,
        $"{Path.GetFileName(_path)} was last used with a newer version of Cinder. Update Cinder to open it. It was not changed.");

    /// <summary>True when the table exists and has the column, for reading files of any age.</summary>
    internal static bool HasColumn(SqliteConnection conn, string table, string column) =>
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM pragma_table_info(@Table) WHERE name = @Column;",
            new { Table = table, Column = column }) > 0;

    public string ConnectionString => _connectionString;

    /// <summary>
    /// Applies all pending migrations and returns the resulting schema version. Only a new file
    /// or an existing Cinder case is touched: any other SQLite database (a browser history, a
    /// messaging store) is refused before a byte is written, and so is a case from a newer Cinder.
    /// </summary>
    public int Migrate()
    {
        if (IsReadOnly)
        {
            throw new InvalidOperationException("This case was opened read-only, so its schema cannot be upgraded.");
        }
        switch (Inspect(_path))
        {
            case CaseFileState.Current:
                return CurrentSchemaVersion;
            case CaseFileState.NotACase:
                throw NotACase();
            case CaseFileState.Newer:
                throw Newer();
        }

        using var conn = Open();
        using var tx = conn.BeginTransaction();

        conn.Execute(
            """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                name        TEXT    PRIMARY KEY,
                applied_utc TEXT    NOT NULL
            );
            """,
            transaction: tx);

        var applied = conn.Query<string>(
            "SELECT name FROM schema_migrations;",
            transaction: tx).ToHashSet(StringComparer.Ordinal);

        var migrations = LoadMigrations();
        foreach (var (name, sql) in migrations)
        {
            if (applied.Contains(name))
            {
                continue;
            }

            conn.Execute(sql, transaction: tx);
            conn.Execute(
                "INSERT INTO schema_migrations (name, applied_utc) VALUES (@Name, @Now);",
                new { Name = name, Now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) },
                transaction: tx);
        }

        tx.Commit();
        return CurrentSchemaVersion;
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static IReadOnlyList<(string Name, string Sql)> LoadMigrations()
    {
        var asm = typeof(CaseStore).Assembly;
        var resourceNames = asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(MigrationResourcePrefix, StringComparison.Ordinal) &&
                        n.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var migrations = new List<(string, string)>(resourceNames.Count);
        foreach (var name in resourceNames)
        {
            using var stream = asm.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Migration resource missing: {name}");
            using var reader = new StreamReader(stream);
            migrations.Add((name[MigrationResourcePrefix.Length..], reader.ReadToEnd()));
        }
        return migrations;
    }
}
