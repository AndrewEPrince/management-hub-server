using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>One of the franchise's players' contracts, as the Current Rosters screen shows it.</summary>
public sealed class RosterContract
{
    public string RscId { get; set; } = "";
    /// <summary>Seasons left on the contract, as the Contracts sheet counts them: the current
    /// season included. In the off season it has already been counted down (see
    /// <see cref="OffSeason"/>), so it counts from next season. Null when not known yet.</summary>
    public long? SeasonsLeft { get; set; }
    public string? Status { get; set; }   // Rostered, Inactive Reserve, AGM IR
}

/// <summary>The contracts of everyone signed to the franchise, for the GM and AGMs.</summary>
public static class RosterContracts
{
    public static IReadOnlyList<RosterContract> Of(SqliteConnection connection, string franchise)
        => connection.Query<RosterContract>(
            """
            -- 0 for someone signed to the franchise is "not known yet": the draft page's quick
            -- read signs a drafted player without their contract's length, which only the next
            -- full sync reads. Anyone whose contract has run out is no longer the franchise's.
            SELECT rsc_id AS RscId, NULLIF(contract_length, 0) AS SeasonsLeft, contract_status AS Status
            FROM player_pool
            WHERE franchise_name = @franchise COLLATE NOCASE;
            """, new { franchise }).ToList();
}
