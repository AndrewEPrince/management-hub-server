using Dapper;
using GMHub.App;
using GMHub.Core.Domain;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>How many rounds one tier's draft has: this season's, and next season's futures.
/// Null when the synced draft board has no picks of that kind in the tier.</summary>
public sealed class TierRounds
{
    public long TierId { get; set; }
    public long? Current { get; set; }
    public long? Future { get; set; }
}

/// <summary>
/// How many rounds each tier's draft has, for the Trade Board's "trade up / down to a round"
/// (hub-trade-kind.js): a pick can be traded up to any earlier round, or down to any later one
/// the draft really has. The hub knows this only from the draft board it has synced, so it is
/// read from there: the last round any franchise holds a pick in, this season. Futures are
/// the league's guaranteed rounds (1-5) plus whatever trades have moved, so they are read the
/// same way, apart from this season's picks.
/// </summary>
public static class TradeRounds
{
    public static IReadOnlyList<TierRounds> Of(SqliteConnection connection)
        => connection.Query<TierRounds>(
            """
            SELECT tier_id AS TierId,
                   MAX(CASE WHEN is_future = 0 THEN round END) AS Current,
                   MAX(CASE WHEN is_future <> 0 THEN round END) AS Future
            FROM draft_picks
            WHERE season = @season
            GROUP BY tier_id
            ORDER BY tier_id;
            """,
            new { season = AppConfig.SeasonOn(connection) }).ToList();

    /// <summary>Futures are only ever guaranteed rounds 1 to this, when a tier has none synced.</summary>
    public static int FutureDefault => PickValuation.MaxFutureRound;
}
