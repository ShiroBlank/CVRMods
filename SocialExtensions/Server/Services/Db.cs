using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace SocialExtensions.Server.Services;

/// <summary>Opens SQLite connections and owns the schema. One connection per operation; WAL mode.</summary>
public sealed class Db
{
    private readonly string _connectionString;

    public string ImagesDir { get; }

    public Db(IOptions<SxOptions> options)
    {
        var dataDir = Path.GetFullPath(options.Value.DataDir);
        Directory.CreateDirectory(dataDir);
        ImagesDir = Path.Combine(dataDir, "images");
        Directory.CreateDirectory(ImagesDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDir, "sx.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true,
        }.ToString();
        Migrate();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private void Migrate()
    {
        using var c = Open();
        Exec(c, "PRAGMA journal_mode = WAL;");
        Exec(c, """
            CREATE TABLE IF NOT EXISTS users(
                user_id           TEXT PRIMARY KEY,
                username          TEXT NOT NULL DEFAULT '',
                first_verified_at INTEGER NOT NULL,
                last_seen_at      INTEGER NOT NULL,
                banned            INTEGER NOT NULL DEFAULT 0,
                ban_reason        TEXT NULL,
                banned_at         INTEGER NULL,
                new_user_override INTEGER NULL,   -- NULL = automatic, 0 = never new, 1 = always new
                banner_image_id   TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS sessions(
                token_hash TEXT PRIMARY KEY,
                user_id    TEXT NOT NULL,
                created_at INTEGER NOT NULL,
                expires_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_sessions_user ON sessions(user_id);
            CREATE TABLE IF NOT EXISTS challenges(
                id         TEXT PRIMARY KEY,
                user_id    TEXT NOT NULL,
                code       TEXT NOT NULL,
                created_at INTEGER NOT NULL,
                expires_at INTEGER NOT NULL,
                used       INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_challenges_user ON challenges(user_id, created_at);
            CREATE TABLE IF NOT EXISTS images(
                id                TEXT PRIMARY KEY,
                owner_id          TEXT NOT NULL,
                kind              TEXT NOT NULL,
                ext               TEXT NOT NULL,
                content_type      TEXT NOT NULL,
                sha256            TEXT NOT NULL,
                width             INTEGER NOT NULL,
                height            INTEGER NOT NULL,
                frames            INTEGER NOT NULL,
                bytes             INTEGER NOT NULL,
                created_at        INTEGER NOT NULL,
                status            TEXT NOT NULL,  -- active | hidden | replaced | removed | purged
                status_changed_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_images_owner ON images(owner_id, created_at);
            CREATE TABLE IF NOT EXISTS reports(
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                image_id    TEXT NOT NULL,
                reporter_id TEXT NOT NULL,
                reason      TEXT NOT NULL,
                note        TEXT NOT NULL DEFAULT '',
                created_at  INTEGER NOT NULL,
                resolved_at INTEGER NULL,
                resolution  TEXT NULL,
                UNIQUE(image_id, reporter_id)
            );
            CREATE INDEX IF NOT EXISTS ix_reports_open ON reports(resolved_at, image_id);
            CREATE TABLE IF NOT EXISTS presence(
                user_id       TEXT PRIMARY KEY,
                invite_status TEXT NOT NULL,
                updated_at    INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS friends(
                user_id   TEXT NOT NULL,
                friend_id TEXT NOT NULL,
                PRIMARY KEY(user_id, friend_id)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS sightings(
                subject_id  TEXT NOT NULL,
                reporter_id TEXT NOT NULL,
                is_new      INTEGER NOT NULL,
                seen_at     INTEGER NOT NULL,
                PRIMARY KEY(subject_id, reporter_id)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS admin_sessions(
                token_hash TEXT PRIMARY KEY,
                csrf       TEXT NOT NULL,
                actor      TEXT NOT NULL,
                created_at INTEGER NOT NULL,
                expires_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS audit(
                id     INTEGER PRIMARY KEY AUTOINCREMENT,
                at     INTEGER NOT NULL,
                actor  TEXT NOT NULL,
                action TEXT NOT NULL,
                target TEXT NOT NULL,
                detail TEXT NOT NULL DEFAULT ''
            );
            """);
        // Columns added after the first release.
        if (!HasColumn(c, "users", "report_blocked"))
            Exec(c, "ALTER TABLE users ADD COLUMN report_blocked INTEGER NOT NULL DEFAULT 0;");
        Exec(c, "CREATE INDEX IF NOT EXISTS ix_reports_reporter ON reports(reporter_id);");
        if (!HasColumn(c, "users", "trusted_reporter"))
            Exec(c, "ALTER TABLE users ADD COLUMN trusted_reporter INTEGER NOT NULL DEFAULT 0;");
        if (!HasColumn(c, "users", "confirmed_not_new_at"))
            Exec(c, "ALTER TABLE users ADD COLUMN confirmed_not_new_at INTEGER NULL;");
    }

    private static bool HasColumn(SqliteConnection c, string table, string column)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name=@c";
        cmd.Parameters.AddWithValue("@c", column);
        return cmd.ExecuteScalar() != null;
    }

    public static int Exec(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public static int Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        var r = cmd.ExecuteScalar();
        return r is DBNull ? null : r;
    }

    public static SqliteCommand Cmd(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    /// <summary>Adds @p0..@pN parameters for an IN (...) list and returns the placeholder text.</summary>
    public static string InList(SqliteCommand cmd, IReadOnlyList<string> values, string prefix = "p")
    {
        var names = new string[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            names[i] = "@" + prefix + i;
            cmd.Parameters.AddWithValue(names[i], values[i]);
        }
        return string.Join(",", names);
    }
}
