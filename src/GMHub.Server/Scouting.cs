using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>A longlist player as the person scouting them sees it: who they are, and what
/// this one scout has entered. Nothing anyone else entered and nothing the GM decided.</summary>
public sealed class ScoutPlayer
{
    public long EntryId { get; set; }
    public string? RscId { get; set; }
    public string PlayerName { get; set; } = "";
    public long TierId { get; set; }
    public string Tier { get; set; } = "";
    public double? Mmr { get; set; }
    public long? Possession { get; set; }
    public long? DefRotations { get; set; }
    public long? OffRotations { get; set; }
    public long? Personality { get; set; }
    public long? DecisionMaking { get; set; }
    public string? Note { get; set; }

    public long?[] Ratings => [Possession, DefRotations, OffRotations, Personality, DecisionMaking];
}

public sealed class PoolHit
{
    public string RscId { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public long? TierId { get; set; }
    public string? Tier { get; set; }
    public double? Mmr { get; set; }
    public long Listed { get; set; }
    public long Dnd { get; set; }
}

/// <summary>
/// The scouting page's rules. The one that everything else hangs on: a person works inside a
/// set of tiers, and every read and every write is limited to longlist players in those
/// tiers. For a scout that is the tiers they were given; for the GM and AGMs it is every
/// tier the franchise plays in.
///
/// A scout is only ever handed their own ratings and note. The combined scores, other scouts'
/// sheets, the adjustment for each scout's habits, and what the GM has decided about a player
/// are not read here at all, so there is nothing to filter out and nothing to forget to.
/// </summary>
public static class Scouting
{
    /// <summary>The tiers this person scouts.</summary>
    public static IReadOnlyList<TierChoice> TiersOf(SqliteConnection connection, Member member)
        => member.Role == Members.Scout && !member.IsViewingAs
            ? Team.TiersFor(connection, member.DiscordId)
            : Team.FranchiseTiers(connection);

    private const string PlayerColumns =
        """
        le.entry_id AS EntryId, le.rsc_id AS RscId, le.player_name AS PlayerName,
        pp.tier_id AS TierId, t.name AS Tier, pp.current_mmr AS Mmr,
        sr.possession AS Possession, sr.def_rotations AS DefRotations, sr.off_rotations AS OffRotations,
        sr.personality AS Personality, sr.decision_making AS DecisionMaking, sr.note AS Note
        """;

    // A longlist player belongs to a tier through the league's own player pool. Someone typed
    // in by hand who is not in the pool has no tier, so no scout is shown them. Nor is anyone
    // on the DND list (see Dnd): to every scout they are outside their tiers.
    private const string PlayerFrom =
        $"""
        FROM longlist_entries le
        JOIN player_pool pp ON pp.rsc_id = le.rsc_id
        JOIN tiers t ON t.tier_id = pp.tier_id
        LEFT JOIN scout_ratings sr ON sr.entry_id = le.entry_id AND sr.scout = @scout
        WHERE le.franchise_name = @franchise COLLATE NOCASE AND pp.tier_id IN @tiers
          AND NOT {Dnd.OnList}
        """;

    public static IReadOnlyList<ScoutPlayer> Players(SqliteConnection connection, Member member)
    {
        var tiers = TiersOf(connection, member).Select(t => t.Id).ToArray();
        if (tiers.Length == 0) return [];
        return connection.Query<ScoutPlayer>(
            $"SELECT {PlayerColumns} {PlayerFrom} ORDER BY le.player_name COLLATE NOCASE;",
            new { scout = member.DiscordId, franchise = Franchise(connection), tiers }).ToList();
    }

    /// <summary>One longlist player, if this person may scout them. Every write goes through
    /// this first, so a scout cannot rate a player outside their tiers by guessing an id.</summary>
    public static ScoutPlayer? Player(SqliteConnection connection, Member member, long entryId)
    {
        var tiers = TiersOf(connection, member).Select(t => t.Id).ToArray();
        if (tiers.Length == 0) return null;
        return connection.QuerySingleOrDefault<ScoutPlayer>(
            $"SELECT {PlayerColumns} {PlayerFrom} AND le.entry_id = @entryId;",
            new { scout = member.DiscordId, franchise = Franchise(connection), tiers, entryId });
    }

    /// <returns>False when the player is not one this person may scout.</returns>
    public static bool Rate(SqliteConnection connection, Member member, long entryId, string category, long? value)
    {
        if (Player(connection, member, entryId) is null) return false;
        LonglistRepository.SetRating(connection, entryId, member.DiscordId, category, value);
        LonglistRepository.NameScout(connection, member.DiscordId, member.DisplayName);
        return true;
    }

    public static bool Note(SqliteConnection connection, Member member, long entryId, string? note)
    {
        if (Player(connection, member, entryId) is null) return false;
        LonglistRepository.SetNote(connection, entryId, member.DiscordId, note);
        LonglistRepository.NameScout(connection, member.DiscordId, member.DisplayName);
        return true;
    }

    /// <summary>
    /// Players in the league's pool whose name contains the text. Each says whether this
    /// person could add them. A player outside their tiers is reported as that and nothing
    /// more — not whether the franchise is already looking at them. A DND player is reported
    /// the same way, so the search gives away neither the decision nor the list.
    /// </summary>
    public static IReadOnlyList<(PoolHit Hit, string State)> Search(SqliteConnection connection, Member member, string text)
    {
        text = text.Trim();
        if (text.Length < 2) return [];
        var mine = TiersOf(connection, member).Select(t => t.Id).ToHashSet();

        var hits = connection.Query<PoolHit>(
            $"""
            SELECT pp.rsc_id AS RscId, pp.player_name AS PlayerName, pp.tier_id AS TierId, t.name AS Tier,
                   pp.current_mmr AS Mmr,
                   EXISTS (SELECT 1 FROM longlist_entries le
                           WHERE le.franchise_name = @franchise COLLATE NOCASE AND le.rsc_id = pp.rsc_id) AS Listed,
                   {Dnd.PoolPlayerOnList} AS Dnd
            FROM player_pool pp
            LEFT JOIN tiers t ON t.tier_id = pp.tier_id
            WHERE instr(lower(pp.player_name), lower(@text)) > 0
            ORDER BY instr(lower(pp.player_name), lower(@text)), pp.player_name
            LIMIT 8;
            """, new { franchise = Franchise(connection), text }).ToList();

        return hits.Select(h => (h, State(h))).ToList();

        string State(PoolHit h) =>
            h.TierId is not { } tier || !mine.Contains(tier) || h.Dnd != 0 ? "notyours"
            : h.Listed != 0 ? "listed"
            : "ok";
    }

    public enum AddResult { Added, AlreadyListed, NotYourTier }

    /// <summary>Puts a pool player on the longlist, if they are in one of this person's tiers.</summary>
    public static AddResult Add(SqliteConnection connection, Member member, string rscId)
    {
        var mine = TiersOf(connection, member).Select(t => t.Id).ToHashSet();
        var player = connection.QuerySingleOrDefault<PoolHit>(
            "SELECT rsc_id AS RscId, player_name AS PlayerName, tier_id AS TierId FROM player_pool WHERE rsc_id = @rscId;",
            new { rscId });
        if (player?.TierId is not { } tier || !mine.Contains(tier)) return AddResult.NotYourTier;
        // DND: refused exactly as a player outside their tiers is.
        if (Dnd.IsDnd(connection, Franchise(connection), player.RscId, player.PlayerName)) return AddResult.NotYourTier;

        return LonglistRepository.Add(connection, Franchise(connection), player.RscId, player.PlayerName)
            ? AddResult.Added
            : AddResult.AlreadyListed;
    }

    /// <summary>A player's past seasons, newest first, with the all-seasons line. Null when
    /// the player is not one this person may scout.</summary>
    public static (PastSeason? All, IReadOnlyList<PastSeason> Seasons)? History(SqliteConnection connection, Member member, long entryId)
    {
        if (Player(connection, member, entryId) is not { RscId: { } rscId }) return null;
        var seasons = PlayerHistoryRepository.Seasons(connection, rscId);
        return (PlayerHistoryRepository.Average(seasons), seasons);
    }

    private static string Franchise(SqliteConnection connection)
        => SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
}
