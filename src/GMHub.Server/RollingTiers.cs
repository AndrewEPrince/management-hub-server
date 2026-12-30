using System.Globalization;
using Dapper;
using GMHub.Core.Domain;
using GMHub.Data.Repositories;
using GMHub.Sync;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// The league's Rolling Tier List (the RTL): during the off season, the tier each player is
/// heading for next season, kept up to date by the league as its numbers move.
///
/// It is what an elevated scout's tiers mean while the Off season box is checked (see
/// <see cref="Elevated.PlayerTier"/>): they are shown the players the RTL puts in the tiers
/// they hold, and nobody else. The GM and AGMs are not affected by it at all: their pages go
/// on reading the Tier Maker, and nothing here is written to the player pool.
///
/// Read on a sync only while the box is checked and the elevated scout role is switched on
/// (<see cref="ReadAsync"/>) and kept in server_rolling_tiers, so a failed read keeps the last
/// good one. Unchecking the box, or blanking the sheet in Settings, forgets it; switching the
/// role off does not.
///
/// The sheet has "Base MMR" and "Effective MMR" columns. They are never read: only the RSC ID
/// and the tier are taken from a row.
/// </summary>
public static class RollingTiers
{
    public const string SheetKey = "sheet_rolling_tiers";

    /// <summary>The league's own sheet. Used until the GM sets another, so every server has it
    /// without being asked. A GM who blanks it keeps it off.</summary>
    public const string LeagueSheet = "1vIUIWmMqJ0cpItxDXMmbjFbGfHEdk2gRmL2EWSe68xU";

    /// <summary>How far down a tab its header row is looked for. The league's has seventeen
    /// rows of title and notes above it.</summary>
    private const int HeaderWithin = 40;

    /// <summary>The most tabs opened looking for the list, so a spreadsheet with a great many
    /// tabs cannot turn one sync into dozens of reads.</summary>
    private const int MostTabs = 12;

    /// <summary>The sheet to read, or null when the GM has turned it off.</summary>
    public static string? SheetId(SqliteConnection connection)
    {
        var id = SettingsRepository.Get(connection, SheetKey) ?? LeagueSheet;
        return string.IsNullOrWhiteSpace(id) ? null : id.Trim();
    }

    /// <summary>A header cell as it is compared: without spaces, whatever its case.</summary>
    private static string Plain(string cell) => string.Concat(cell.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    /// <summary>
    /// Where the list's header row is: the first row, near the top, with cells "RSC ID",
    /// "Player Name" and "Tier". Null when the tab has none, which is how a tab that is not
    /// the list is told from one that is.
    /// </summary>
    private static (int Row, int IdAt, int TierAt)? Header(IReadOnlyList<IReadOnlyList<string>> grid)
    {
        for (var r = 0; r < grid.Count && r < HeaderWithin; r++)
        {
            var cells = grid[r].Select(Plain).ToList();
            var idAt = cells.IndexOf("RSCID");
            var tierAt = cells.IndexOf("TIER");
            if (idAt >= 0 && tierAt >= 0 && cells.Contains("PLAYERNAME")) return (r, idAt, tierAt);
        }
        return null;
    }

    /// <summary>Whether this tab is a tier list at all: it has the header row.</summary>
    public static bool IsTierList(IReadOnlyList<IReadOnlyList<string>> grid) => Header(grid) is not null;

    /// <summary>
    /// Each player's tier, by RSC ID, from one tab. Columns are found by their headers, on
    /// whichever row the header is, so rows added above it or a column moved do not shift what
    /// is read. A row with no RSC ID, or with a tier that is not one of the league's, is passed
    /// over; the first row for a player wins. Empty when the tab has no header row.
    /// </summary>
    public static IReadOnlyDictionary<string, Tier> Parse(IReadOnlyList<IReadOnlyList<string>> grid)
    {
        var players = new Dictionary<string, Tier>(StringComparer.OrdinalIgnoreCase);
        if (Header(grid) is not { } header) return players;

        foreach (var row in grid.Skip(header.Row + 1))
        {
            if (header.IdAt >= row.Count || header.TierAt >= row.Count) continue;
            var id = row[header.IdAt].Trim();
            var name = row[header.TierAt].Trim();
            // A tier is a name. A bare number would be read as the tier with that number,
            // which no sheet means by it.
            if (id.Length == 0 || name.Length == 0 || name.All(c => char.IsDigit(c) || c is '-' or '+')) continue;
            if (Tiers.TryParse(name, out var tier)) players.TryAdd(id, tier);
        }
        return players;
    }

    /// <summary>
    /// The tabs in the order they are tried: those whose title says they are the list ("…
    /// Tier List", "RTL") first, then the rest, each group in the sheet's own order. The tab
    /// is not known by name: the league renames it with the season.
    /// </summary>
    public static IReadOnlyList<string> TabsToTry(IReadOnlyList<string> tabs)
    {
        static bool Named(string title)
            => title.Contains("tier list", StringComparison.OrdinalIgnoreCase) || title.Contains("RTL", StringComparison.OrdinalIgnoreCase);
        return tabs.Where(Named).Concat(tabs.Where(t => !Named(t))).Take(MostTabs).ToList();
    }

    /// <summary>
    /// Part of a sync, before the hub's own. Reads the list only while the off season is on,
    /// the elevated scout role is switched on (<see cref="Elevated.IsOn"/>: nobody else goes
    /// by it) and the GM has not turned the sheet off, from the first tab that has its header row, and
    /// replaces what is kept only with a good read: at least one player with a tier. A failed
    /// or empty read keeps the last good one, and says so.
    /// </summary>
    /// <returns>Something to add to the sync's warnings, or null.</returns>
    public static async Task<string?> ReadAsync(ISheetsClient sheets, string connectionString, CancellationToken ct = default)
    {
        string? id;
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            if (!OffSeason.IsOn(connection)) return null;
            // Nobody but an elevated scout goes by the list, so a GM who does not use the role
            // is spared the reads, and a warning about a sheet they have no use for. What was
            // kept from before stays as it is: switching the role back on has it at once, and
            // starts a sync that reads it again (see POST /api/elevated-scouts).
            if (!Elevated.IsOn(connection)) return null;
            id = SheetId(connection);
            // Turned off: nothing it said before is used either.
            if (id is null) { Forget(connection); return null; }
        }

        IReadOnlyDictionary<string, Tier>? read = null;
        try
        {
            foreach (var tab in TabsToTry(await sheets.GetTabNamesAsync(id, ct)))
            {
                var grid = await sheets.GetValuesAsync(id, $"'{tab.Replace("'", "''")}'", ct);
                if (!IsTierList(grid)) continue;
                read = Parse(grid);
                break;
            }
        }
        catch (Exception ex)
        {
            return KeptInstead($"could not be read ({ex.Message})", connectionString);
        }
        if (read is null) return KeptInstead("has no tab with \"RSC ID\", \"Player Name\" and \"Tier\" columns", connectionString);
        if (read.Count == 0) return KeptInstead("had no players with a tier in it", connectionString);

        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using var tx = connection.BeginTransaction();
            connection.Execute("DELETE FROM server_rolling_tiers;", transaction: tx);
            var now = DateTime.UtcNow.ToString("O");
            connection.Execute(
                "INSERT INTO server_rolling_tiers (rsc_id, tier_id, read_at) VALUES (@rscId, @tierId, @now);",
                read.Select(p => new { rscId = p.Key, tierId = (int)p.Value, now }), tx);
            tx.Commit();
        }
        return null;
    }

    /// <summary>The warning for a read that failed, saying what elevated scouts are shown meanwhile.</summary>
    private static string KeptInstead(string what, string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        var kept = ReadAt(connection) is { } at
            ? $"so the tiers read from it at {at:yyyy-MM-dd HH:mm} UTC are being used for elevated scouts."
            : "so elevated scouts are shown no players until it has been read.";
        return $"Off season: the Rolling Tier List {what}, {kept}";
    }

    /// <summary>When the list kept was read (UTC), or null when there is none: never read, or forgotten.</summary>
    public static DateTime? ReadAt(SqliteConnection connection)
        => connection.ExecuteScalar<string?>("SELECT MAX(read_at) FROM server_rolling_tiers;") is { } readAt
           && DateTime.TryParse(readAt, null, DateTimeStyles.RoundtripKind, out var at)
            ? at.ToUniversalTime() : null;

    /// <summary>Whether there is a list to go by.</summary>
    public static bool HasBeenRead(SqliteConnection connection)
        => connection.ExecuteScalar<long>("SELECT EXISTS (SELECT 1 FROM server_rolling_tiers);") != 0;

    /// <summary>Drops what the list said, so none of it is used.</summary>
    public static void Forget(SqliteConnection connection, SqliteTransaction? tx = null)
        => connection.Execute("DELETE FROM server_rolling_tiers;", transaction: tx);
}
