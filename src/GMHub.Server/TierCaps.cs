using System.Globalization;
using Dapper;
using GMHub.Core.Domain;
using GMHub.Data.Repositories;
using GMHub.Sync;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// Each tier's roster cap in the off season, from the Tier Maker.
///
/// The hub takes the caps from the Contracts sheet's Teams tab ("Tier Cap"), which in the off
/// season still has the season that ended. The Tier Maker's first tab has next season's in its
/// tier table, in the column headed "MMR Cap" (S2:S11, Legend to Amateur). While the Off season
/// box is checked a sync reads them (<see cref="ReadAsync"/>), keeps them in server_tier_caps,
/// and <see cref="OffSeason.Apply"/> puts them over the Contracts caps after the sync has written
/// those, the same way it puts the rest of the off season back. Unchecking the box forgets them,
/// and the sync it starts writes the Contracts caps again.
/// </summary>
public static class TierCaps
{
    /// <summary>The tier table is at the top of the tab, so the first rows are all that is read.</summary>
    private const string Rows = "1:15";

    /// <summary>
    /// Each tier's cap from the tab's tier table. Columns are found by their headers: the caps
    /// under "MMR Cap", the tiers under "Tiers" (once "Tier Stats"), or column I where the hub
    /// reads the tier table if neither is there. The first row for a tier with a cap wins; rows
    /// further down that name a tier again (a second table with no caps) are passed over.
    /// </summary>
    public static IReadOnlyDictionary<Tier, double> Parse(IReadOnlyList<IReadOnlyList<string>> grid)
    {
        var caps = new Dictionary<Tier, double>();
        if (grid.Count == 0) return caps;
        static string Plain(string cell) => cell.Replace(" ", "").Trim();
        var header = grid[0].Select(Plain).ToList();
        int Column(params string[] names) => header.FindIndex(h => names.Contains(h, StringComparer.OrdinalIgnoreCase));

        var capAt = Column("MMRCap");
        if (capAt < 0) return caps;
        var tierAt = Column("Tiers", "TierStats");
        if (tierAt < 0) tierAt = 8;

        foreach (var row in grid.Skip(1))
        {
            if (tierAt >= row.Count || capAt >= row.Count) continue;
            if (!Tiers.TryParse(row[tierAt].Trim(), out var tier) || caps.ContainsKey(tier)) continue;
            if (double.TryParse(row[capAt].Trim().Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var cap) && cap > 0)
                caps[tier] = cap;
        }
        return caps;
    }

    /// <summary>
    /// Part of a sync, before the hub's own. Reads the caps only while the off season is on, and
    /// replaces those kept only with a good read: at least one tier with a cap. A failed or empty
    /// read keeps the last good one, and says so.
    /// </summary>
    /// <returns>Something to add to the sync's warnings, or null.</returns>
    public static async Task<string?> ReadAsync(ISheetsClient sheets, string connectionString, CancellationToken ct = default)
    {
        string? id;
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            if (!OffSeason.IsOn(connection)) return null;
            id = SettingsRepository.Get(connection, "sheet_tiermaker")?.Trim();
        }
        if (string.IsNullOrEmpty(id)) return KeptInstead("is not set", connectionString);

        IReadOnlyDictionary<Tier, double> read;
        try
        {
            // No tab named: the first tab, the one the hub's sync reads the Tier Maker from.
            read = Parse(await sheets.GetValuesAsync(id, Rows, ct));
        }
        catch (Exception ex)
        {
            return KeptInstead($"could not be read ({ex.Message})", connectionString);
        }
        if (read.Count == 0) return KeptInstead("has no \"MMR Cap\" column with caps in it", connectionString);

        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using var tx = connection.BeginTransaction();
            connection.Execute("DELETE FROM server_tier_caps;", transaction: tx);
            var now = DateTime.UtcNow.ToString("O");
            connection.Execute(
                "INSERT INTO server_tier_caps (tier_id, cap, read_at) VALUES (@tierId, @cap, @now);",
                read.Select(c => new { tierId = (int)c.Key, cap = c.Value, now }), tx);
            tx.Commit();
        }
        return null;
    }

    /// <summary>The warning for a read that failed, naming the caps still in use.</summary>
    private static string KeptInstead(string what, string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        var readAt = connection.ExecuteScalar<string?>("SELECT MAX(read_at) FROM server_tier_caps;");
        var kept = readAt is not null && DateTime.TryParse(readAt, null, DateTimeStyles.RoundtripKind, out var at)
            ? $"so the caps read from it at {at.ToUniversalTime():yyyy-MM-dd HH:mm} UTC are being used."
            : "so the caps are the Contracts sheet's, from the season that ended.";
        return $"Off season: the Tier Maker {what}, {kept}";
    }

    /// <summary>Puts the kept caps over the Contracts sheet's. Part of <see cref="OffSeason.Apply"/>.</summary>
    public static void ApplyTo(SqliteConnection connection, SqliteTransaction tx)
        => connection.Execute(
            """
            INSERT INTO tier_defs (tier_id, cap, synced_at)
            SELECT tier_id, cap, read_at FROM server_tier_caps WHERE true
            ON CONFLICT(tier_id) DO UPDATE SET cap = excluded.cap;
            """, transaction: tx);

    /// <summary>Drops the kept caps, so none of them is used.</summary>
    public static void Forget(SqliteConnection connection, SqliteTransaction? tx = null)
        => connection.Execute("DELETE FROM server_tier_caps;", transaction: tx);
}
