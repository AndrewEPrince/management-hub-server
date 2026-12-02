using System.Reflection;
using Dapper;
using GMHub.Data;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// Brings the server's database up to date on every start.
///
/// Two sets of changes meet in one database file:
///   * the hub's migrations (league data, longlist, shortlists — everything the desktop app
///     keeps), applied by the hub's own <see cref="DbInitializer"/> and tracked by SQLite's
///     user_version; and
///   * the server's own (members, sessions), kept in this project and tracked in a
///     <c>server_schema</c> table.
///
/// Tracking them apart is what lets a new hub release add a migration without the server
/// having to renumber its own, and the other way round.
///
/// A copy of the database is taken before any change is applied. An upgrade that goes wrong
/// on a server is everyone's data, not one person's, so the way back has to already exist.
/// </summary>
public static class ServerDb
{
    /// <summary>How many pre-upgrade backups to keep; older ones are removed.</summary>
    public const int BackupsKept = 5;

    /// <returns>The backup taken, or null when nothing needed upgrading.</returns>
    public static string? Upgrade(ServerPaths paths)
    {
        var backup = NeedsUpgrade(paths) ? Backup(paths) : null;

        DbInitializer.Initialize(paths.ConnectionString);

        using var connection = new SqliteConnection(paths.ConnectionString);
        connection.Open();
        connection.Execute("CREATE TABLE IF NOT EXISTS server_schema (version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL);");

        var applied = connection.Query<long>("SELECT version FROM server_schema;").ToHashSet();
        foreach (var (version, sql) in ServerMigrations().Where(m => !applied.Contains(m.Version)))
        {
            using var tx = connection.BeginTransaction();
            connection.Execute(sql, transaction: tx);
            connection.Execute(
                "INSERT INTO server_schema (version, applied_at) VALUES (@version, @now);",
                new { version, now = DateTime.UtcNow.ToString("O") }, tx);
            tx.Commit();
        }

        return backup;
    }

    /// <summary>The server's schema version: the highest server migration applied.</summary>
    public static long SchemaVersion(SqliteConnection connection)
        => connection.ExecuteScalar<long?>("SELECT MAX(version) FROM server_schema;") ?? 0;

    /// <summary>
    /// True when an existing database is behind either set of migrations. A database that does
    /// not exist yet needs creating, not upgrading, and there is nothing to back up.
    /// </summary>
    private static bool NeedsUpgrade(ServerPaths paths)
    {
        if (!File.Exists(paths.DatabasePath)) return false;

        using var connection = new SqliteConnection(paths.ConnectionString);
        connection.Open();

        var hubVersion = connection.ExecuteScalar<long>("PRAGMA user_version;");
        if (hubVersion < LatestHubMigration()) return true;

        var hasServerSchema = connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'server_schema';") > 0;
        var serverVersion = hasServerSchema ? SchemaVersion(connection) : 0;
        return serverVersion < ServerMigrations().Max(m => m.Version);
    }

    private static string Backup(ServerPaths paths)
    {
        var target = Path.Combine(paths.BackupDir, $"before-upgrade-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");

        // SQLite's own backup, not a file copy: it produces a consistent database even if
        // something is mid-write, and it folds in anything still sitting in the journal.
        using (var source = new SqliteConnection(paths.ConnectionString))
        using (var destination = new SqliteConnection($"Data Source={target}"))
        {
            source.Open();
            destination.Open();
            source.BackupDatabase(destination);
        }
        SqliteConnection.ClearAllPools();

        foreach (var old in Directory.GetFiles(paths.BackupDir, "before-upgrade-*.db")
                     .OrderByDescending(f => f, StringComparer.Ordinal).Skip(BackupsKept))
            File.Delete(old);

        return target;
    }

    /// <summary>The newest migration number the hub libraries carry.</summary>
    private static long LatestHubMigration()
        => typeof(DbInitializer).Assembly.GetManifestResourceNames()
            .Where(n => n.Contains("Migrations") && n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .Select(n => NumberIn(n.Split('.').Reverse().Skip(1).First()))
            .DefaultIfEmpty(0).Max();

    /// <summary>Embedded <c>Migrations/S0001_name.sql</c> scripts, in order.</summary>
    private static IReadOnlyList<(long Version, string Sql)> ServerMigrations()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.") && n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .Select(name =>
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
                return (Version: NumberIn(name.Split('.').Reverse().Skip(1).First()), Sql: reader.ReadToEnd());
            })
            .OrderBy(m => m.Version)
            .ToList();
    }

    /// <summary>"S0001_members" or "0023_longlist" -> the number.</summary>
    private static long NumberIn(string fileName)
        => long.Parse(new string(fileName.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray()));
}
