using Dapper;
using GMHub.Data.Repositories;
using GMHub.Sync;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>One player's line on the Active Roster Status sheet.</summary>
public sealed record RosterStatusRow(string RscId, string PlayerName, string Status);

/// <summary>What the Active Roster Status tab says: its players, and its own notes beside them.</summary>
public sealed record RosterStatusSheet(IReadOnlyList<RosterStatusRow> Players, string? LastUpdated, string? Season);

/// <summary>
/// The league's Active Roster Status sheet: every player's roster status as the league keeps it
/// during the off season, when the Contracts sheet still shows the season that ended.
///
/// Read on a sync only while the Off season box is checked (see <see cref="OffSeason"/>), and
/// kept in server_roster_status. <see cref="OffSeason.Apply"/> puts it on the pool after
/// counting the contracts down, so it is put back with the rest of the off season — after the
/// draft page's quick read too — without reading the sheet again. While the box is unchecked it
/// is never read, and nothing it said is used.
/// </summary>
public static class RosterStatus
{
    public const string SheetKey = "sheet_roster_status";

    /// <summary>The league's own sheet. Used until the GM sets another, so every server has it,
    /// including those that update to a version that knows it. A GM who blanks it keeps it off.</summary>
    public const string LeagueSheet = "1dZUa3cvLcvxZnMdOdlTYlLNrjIXf8dhdIspLv5WQf-M";

    public const string TabName = "Active Roster Status";

    /// <summary>The sheet to read, or null when the GM has turned it off.</summary>
    public static string? SheetId(SqliteConnection connection)
    {
        var id = SettingsRepository.Get(connection, SheetKey) ?? LeagueSheet;
        return string.IsNullOrWhiteSpace(id) ? null : id.Trim();
    }

    /// <summary>The statuses the hub's pages and filters compare against, in its spelling.</summary>
    private static readonly string[] HubStatuses =
    [
        "Rostered", "Free Agent", "Draft Eligible", "Perm FA in Waiting.", "Permanent Free Agent",
        "GM (Unsigned)", "Inactive Reserve", "AGM IR", "Former", "Dropped",
    ];

    /// <summary>
    /// A status as the sheet writes it, in the hub's spelling: the sheet's long name for a
    /// permanent free agent still waiting is the hub's short one, and the rest match but for
    /// case. Anything the hub has no name for is kept as the sheet writes it.
    /// </summary>
    public static string Map(string status)
    {
        var text = status.Trim();
        if (string.Equals(text, "Permanent Free Agent (Waiting)", StringComparison.OrdinalIgnoreCase)) return "Perm FA in Waiting.";
        return HubStatuses.FirstOrDefault(s => string.Equals(s, text, StringComparison.OrdinalIgnoreCase)) ?? text;
    }

    /// <summary>
    /// The tab's players and notes. Columns are found by their header names, so a column moved
    /// or added does not shift what is read; the notes beside the list ("Last Updated:",
    /// "Season:") are found by their labels, wherever they sit.
    /// </summary>
    public static RosterStatusSheet Parse(IReadOnlyList<IReadOnlyList<string>> grid)
    {
        if (grid.Count == 0) return new([], null, null);
        static string Plain(string cell) => cell.Replace(" ", "").TrimEnd(':').Trim();
        var header = grid[0].Select(Plain).ToList();
        int Column(params string[] names) => header.FindIndex(h => names.Contains(h, StringComparer.OrdinalIgnoreCase));
        var idAt = Column("RSCID");
        var nameAt = Column("PlayerName", "Name");
        var statusAt = Column("ContractStatus", "RosterStatus", "Status");

        string Cell(IReadOnlyList<string> row, int at) => at >= 0 && at < row.Count ? row[at].Trim() : "";

        // The notes: a label, and the value in the next cell along. Only outside the list's own
        // columns, so a player's name can never be taken for one.
        string? Note(string label)
        {
            foreach (var row in grid.Take(20))
                for (var i = 0; i < row.Count - 1; i++)
                    if (i != idAt && i != nameAt && i != statusAt
                        && string.Equals(Plain(row[i]), label, StringComparison.OrdinalIgnoreCase)
                        && row[i + 1].Trim() is { Length: > 0 } value)
                        return value;
            return null;
        }

        if (idAt < 0 || statusAt < 0) return new([], Note("LastUpdated"), Note("Season"));

        var players = new Dictionary<string, RosterStatusRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in grid.Skip(1))
        {
            var id = Cell(row, idAt);
            var status = Cell(row, statusAt);
            if (id.Length == 0 || status.Length == 0) continue;
            players.TryAdd(id, new RosterStatusRow(id, Cell(row, nameAt), Map(status)));
        }
        return new(players.Values.ToList(), Note("LastUpdated"), Note("Season"));
    }

    /// <summary>
    /// Part of a sync. Reads the sheet only while the off season is on and the GM has not turned
    /// it off, and replaces what is kept only with a good read: one with at least one player. A
    /// failed or empty read keeps the last good one, and says so.
    /// </summary>
    /// <returns>Something to add to the sync's warnings, or null.</returns>
    public static async Task<string?> ReadAsync(ISheetsClient sheets, string connectionString, CancellationToken ct = default)
    {
        string? id;
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            if (!OffSeason.IsOn(connection)) return null;
            id = SheetId(connection);
            // Turned off: nothing it said before is used either.
            if (id is null) { Forget(connection); return null; }
        }

        RosterStatusSheet read;
        try
        {
            var tabs = await sheets.GetTabNamesAsync(id, ct);
            var tab = tabs.FirstOrDefault(t => string.Equals(t.Trim(), TabName, StringComparison.OrdinalIgnoreCase))
                      ?? tabs.FirstOrDefault() ?? TabName;
            read = Parse(await sheets.GetValuesAsync(id, $"'{tab.Replace("'", "''")}'", ct));
        }
        catch (Exception ex)
        {
            return KeptInstead($"could not be read ({ex.Message})", connectionString);
        }
        if (read.Players.Count == 0) return KeptInstead("had no players in it", connectionString);

        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using var tx = connection.BeginTransaction();
            connection.Execute("DELETE FROM server_roster_status;", transaction: tx);
            connection.Execute(
                "INSERT INTO server_roster_status (rsc_id, player_name, status) VALUES (@RscId, @PlayerName, @Status);",
                read.Players, tx);
            connection.Execute(
                """
                INSERT OR REPLACE INTO server_roster_status_read (id, read_at, last_updated, season, players)
                VALUES (1, @now, @LastUpdated, @Season, @count);
                """, new { now = DateTime.UtcNow.ToString("O"), read.LastUpdated, read.Season, count = read.Players.Count }, tx);
            tx.Commit();
        }
        return null;
    }

    /// <summary>The warning for a read that failed, naming the read still in use.</summary>
    private static string KeptInstead(string what, string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        var readAt = connection.ExecuteScalar<string?>("SELECT read_at FROM server_roster_status_read WHERE id = 1;");
        var kept = readAt is not null && DateTime.TryParse(readAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? $"so the read from {at.ToUniversalTime():yyyy-MM-dd HH:mm} UTC is being used."
            : "so roster statuses are as the Contracts sheet has them.";
        return $"Off season: the Active Roster Status sheet {what}, {kept}";
    }

    /// <summary>Drops what the sheet said, so none of it is used.</summary>
    public static void Forget(SqliteConnection connection, SqliteTransaction? tx = null)
        => connection.Execute("DELETE FROM server_roster_status; DELETE FROM server_roster_status_read;", transaction: tx);

    /// <summary>
    /// Puts the kept statuses on the pool. Part of <see cref="OffSeason.Apply"/>, after the
    /// contracts have been counted down; only the players the sheet names are changed.
    /// <list type="bullet">
    /// <item>Rostered, and on a franchise in the pool: left as the pool has them. The sheet calls
    /// Inactive Reserve and AGM IR Rostered too.</item>
    /// <item>Rostered, with no franchise in the pool: Rostered. Their team is not known until the
    /// Contracts sheet shows it.</item>
    /// <item>Anything else: that status, and off their franchise the way a contract that has run
    /// out is, so a free agent never shows on a team.</item>
    /// </list>
    /// </summary>
    public static void ApplyTo(SqliteConnection connection, SqliteTransaction tx)
    {
        connection.Execute(
            """
            UPDATE player_pool SET contract_status = 'Rostered'
            WHERE franchise_name IS NULL
              AND EXISTS (SELECT 1 FROM server_roster_status s WHERE s.rsc_id = player_pool.rsc_id AND s.status = 'Rostered');
            """, transaction: tx);
        connection.Execute(
            """
            UPDATE player_pool
            SET contract_status = (SELECT s.status FROM server_roster_status s WHERE s.rsc_id = player_pool.rsc_id),
                contract_length = CASE WHEN franchise_name IS NULL THEN contract_length ELSE 0 END,
                franchise_name = NULL, team_name = NULL, is_captain = 0
            WHERE EXISTS (SELECT 1 FROM server_roster_status s WHERE s.rsc_id = player_pool.rsc_id AND s.status <> 'Rostered');
            """, transaction: tx);
    }

    /// <summary>
    /// A player the sheet has taken off their franchise: in SQL, for a row aliased
    /// <paramref name="alias"/> with an rsc_id column.
    /// </summary>
    public static string FreedBySheet(string alias)
        => $"EXISTS (SELECT 1 FROM server_roster_status s WHERE s.rsc_id = {alias}.rsc_id AND s.status <> 'Rostered')";
}
