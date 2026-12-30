using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>A player on a scout's own list as that scout sees it: who they are, what this one
/// scout has entered, and how they come to be on the list. Nothing anyone else entered and
/// nothing the GM decided.</summary>
public sealed class ScoutPlayer
{
    public long EntryId { get; set; }
    public string? RscId { get; set; }
    public string PlayerName { get; set; } = "";
    public long TierId { get; set; }
    public string Tier { get; set; } = "";
    public double? Mmr { get; set; }
    public string? Note { get; set; }

    /// <summary>This scout's own numbers in the criteria in use, in their order. Filled in
    /// after the query (see <see cref="ScoutCriteria.Mine"/>).</summary>
    public long?[] Ratings { get; set; } = [];

    /// <summary>Not zero when the GM or an AGM assigned the player to this scout.</summary>
    public long Assigned { get; set; }

    /// <summary>Not zero when the player is on the list as the scout's own: added by search,
    /// or worked on.</summary>
    public long Own { get; set; }

    /// <summary>Not zero when the scout has rated the player or written a note on them.</summary>
    public long Worked { get; set; }
}

public sealed class PoolHit
{
    public string RscId { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public long? TierId { get; set; }

    /// <summary>Not zero when the player is already on the asking scout's own list.</summary>
    public long Mine { get; set; }
}

/// <summary>
/// The scouting page's rules. Two things decide what a person reaches, and every read and
/// every write is held to both.
///
/// Their tiers: for a scout the tiers they were given, for the GM and AGMs every tier the
/// franchise plays in. Nothing outside them is reachable at all.
///
/// Their own list: inside those tiers a person is shown, and may rate, only the players on
/// their own list — the ones they added by searching, the ones the GM or an AGM assigned to
/// them, and the ones they have already rated or written about (see <see cref="ScoutDash"/>).
/// The rest of the longlist is not shown to them: the page starts empty, the search finds
/// players by name without saying who the franchise is already looking at, and a rating sent
/// for a player who is not on the list is refused, so nothing about a player can be read by
/// guessing ids. (Whether a player already had a card can still be worked out from the id an
/// add hands back: see <see cref="Add"/>.)
///
/// A scout is only ever handed their own ratings and note. The combined scores, other scouts'
/// sheets, the adjustment for each scout's habits, and what the GM has decided about a player
/// are not read here at all, so there is nothing to filter out and nothing to forget to.
/// </summary>
public static class Scouting
{
    /// <summary>The tiers this person scouts. An elevated scout has only the tiers they hold,
    /// here as in the hub: this page is open to every member, so it must not be a way round
    /// their tiers.</summary>
    public static IReadOnlyList<TierChoice> TiersOf(SqliteConnection connection, Member member)
        => Elevated.Is(member) ? Elevated.TiersOf(connection, member)
            : member.Role == Members.Scout && !member.IsViewingAs ? Team.TiersFor(connection, member.DiscordId)
            : Team.FranchiseTiers(connection);

    /// <summary>
    /// The tier a pool player (aliased pp) is in for this person, in SQL. For everyone but an
    /// elevated scout it is the pool's. For an elevated scout it is whatever
    /// <see cref="Elevated.PlayerTier"/> says: in the off season the Rolling Tier List's, so this
    /// page cannot show them a player their hub would not.
    /// </summary>
    private static string TierOf(SqliteConnection connection, Member member)
        => Elevated.Is(member) ? Elevated.PlayerTierSql(connection, "pp.rsc_id", "pp.tier_id") : "pp.tier_id";

    private static string PlayerColumns(string tier) =>
        $"""
        le.entry_id AS EntryId, le.rsc_id AS RscId, le.player_name AS PlayerName,
        {tier} AS TierId, t.name AS Tier, pp.current_mmr AS Mmr, sr.note AS Note,
        EXISTS (SELECT 1 FROM server_scout_players sp
                WHERE sp.entry_id = le.entry_id AND sp.discord_id = @scout AND sp.how = 'assigned') AS Assigned,
        EXISTS (SELECT 1 FROM server_scout_players sp
                WHERE sp.entry_id = le.entry_id AND sp.discord_id = @scout AND sp.how = 'own') AS Own,
        {ScoutDash.HasWork} AS Worked
        """;

    // A longlist player belongs to a tier through the league's own player pool. Someone typed
    // in by hand who is not in the pool has no tier, so no scout is shown them. Nor is anyone
    // on the DND list (see Dnd): to every scout they are outside their tiers. Inside the
    // tiers, only the players on this person's own list (see ScoutDash).
    private static string PlayerFrom(string tier) =>
        $"""
        FROM longlist_entries le
        JOIN player_pool pp ON pp.rsc_id = le.rsc_id
        JOIN tiers t ON t.tier_id = {tier}
        LEFT JOIN scout_ratings sr ON sr.entry_id = le.entry_id AND sr.scout = @scout
        WHERE le.franchise_name = @franchise COLLATE NOCASE AND {tier} IN @tiers
          AND NOT {Dnd.OnList}
          AND {ScoutDash.OnDash}
        """;

    public static IReadOnlyList<ScoutPlayer> Players(SqliteConnection connection, Member member)
    {
        var tiers = TiersOf(connection, member).Select(t => t.Id).ToArray();
        if (tiers.Length == 0) return [];
        var tier = TierOf(connection, member);
        return WithRatings(connection, member, connection.Query<ScoutPlayer>(
            $"SELECT {PlayerColumns(tier)} {PlayerFrom(tier)} ORDER BY le.player_name COLLATE NOCASE;",
            new { scout = member.DiscordId, franchise = Franchise(connection), tiers }).ToList());
    }

    // Each player's row of this person's own numbers, over the criteria in use.
    private static List<ScoutPlayer> WithRatings(SqliteConnection connection, Member member, List<ScoutPlayer> players)
    {
        var active = ScoutCriteria.Active(connection);
        var mine = ScoutCriteria.Mine(connection, member.DiscordId, active);
        foreach (var player in players)
            player.Ratings = mine.TryGetValue(player.EntryId, out var row) ? row : new long?[active.Count];
        return players;
    }

    /// <summary>One player, if they are on this person's list. Every write goes through this
    /// first, so a scout cannot rate a player outside their tiers, or learn who else is on the
    /// longlist, by guessing an id.</summary>
    public static ScoutPlayer? Player(SqliteConnection connection, Member member, long entryId)
    {
        var tiers = TiersOf(connection, member).Select(t => t.Id).ToArray();
        if (tiers.Length == 0) return null;
        var tier = TierOf(connection, member);
        var player = connection.QuerySingleOrDefault<ScoutPlayer>(
            $"SELECT {PlayerColumns(tier)} {PlayerFrom(tier)} AND le.entry_id = @entryId;",
            new { scout = member.DiscordId, franchise = Franchise(connection), tiers, entryId });
        return player is null ? null : WithRatings(connection, member, [player])[0];
    }

    /// <returns>False when the player is not on this person's list.</returns>
    /// <exception cref="CriteriaChangedException">The criterion has been removed since the page was drawn.</exception>
    public static bool Rate(SqliteConnection connection, Member member, long entryId, string category, long? value)
    {
        if (Player(connection, member, entryId) is null) return false;
        ScoutCriteria.SetRating(connection, entryId, member.DiscordId, category, value);
        // Worked on, so theirs from here on: undoing the last rating, or the GM taking the
        // assignment back, does not take the player out from under them. They can take the
        // player off themselves once nothing is entered.
        ScoutDash.Keep(connection, entryId, member.DiscordId);
        LonglistRepository.NameScout(connection, member.DiscordId, member.DisplayName);
        return true;
    }

    public static bool Note(SqliteConnection connection, Member member, long entryId, string? note)
    {
        if (Player(connection, member, entryId) is null) return false;
        ScoutDash.Keep(connection, entryId, member.DiscordId);
        LonglistRepository.SetNote(connection, entryId, member.DiscordId, note);
        LonglistRepository.NameScout(connection, member.DiscordId, member.DisplayName);
        return true;
    }

    /// <summary>
    /// The players this person could put on their list whose name contains the text: players
    /// in the league's pool, in their tiers, who are not DND. Never more than eight, and never
    /// without a name to look for, so it is a search and not a way to read a list: a single
    /// character finds only a player whose whole name it is (the pool has one), and a name
    /// typed in full comes first, so the eight cannot crowd it out. A result
    /// says only whether the player is already on this person's own list ("mine") or not
    /// ("ok") — never whether the franchise is already looking at them, and a player outside
    /// their tiers or on the DND list is simply not found.
    /// </summary>
    public static IReadOnlyList<(PoolHit Hit, string State)> Search(SqliteConnection connection, Member member, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return [];
        var wholeNameOnly = text.Length < 2;
        var tiers = TiersOf(connection, member).Select(t => t.Id).ToArray();
        if (tiers.Length == 0) return [];

        var hits = connection.Query<PoolHit>(
            $"""
            SELECT pp.rsc_id AS RscId, pp.player_name AS PlayerName,
                   EXISTS (SELECT 1 FROM longlist_entries le
                           LEFT JOIN scout_ratings sr ON sr.entry_id = le.entry_id AND sr.scout = @scout
                           WHERE le.franchise_name = @franchise COLLATE NOCASE AND le.rsc_id = pp.rsc_id
                             AND {ScoutDash.OnDash}) AS Mine
            FROM player_pool pp
            WHERE {TierOf(connection, member)} IN @tiers AND NOT {Dnd.PoolPlayerOnList}
              AND (lower(trim(pp.player_name)) = lower(@text)
                   OR (@wholeNameOnly = 0 AND instr(lower(pp.player_name), lower(@text)) > 0))
            ORDER BY lower(trim(pp.player_name)) = lower(@text) DESC,
                     instr(lower(pp.player_name), lower(@text)), pp.player_name
            LIMIT 8;
            """, new { franchise = Franchise(connection), text, tiers, scout = member.DiscordId, wholeNameOnly }).ToList();

        return hits.Select(h => (h, h.Mine != 0 ? "mine" : "ok")).ToList();
    }

    public enum AddResult { Added, AlreadyMine, NotYours }

    /// <summary>
    /// Puts a pool player on this person's list, if they are in one of their tiers. The player
    /// is put on the longlist too when the franchise does not have them there yet. The answer
    /// has the same shape either way, but it carries the card's id, and ids are handed out in
    /// order: a scout who compares ids can tell an older card from one their add just made.
    /// That is a known limit, and not one of the things a scout must never see (up to v0.1.2
    /// they were shown the whole longlist for their tiers).
    /// </summary>
    /// <returns>The result, the player's longlist card, and (for the server's own use, never
    /// the scout's) whether that card is new.</returns>
    public static (AddResult Result, long? EntryId, bool NewCard) Add(SqliteConnection connection, Member member, string rscId)
    {
        var mine = TiersOf(connection, member).Select(t => t.Id).ToHashSet();
        var player = connection.QuerySingleOrDefault<PoolHit>(
            $"SELECT pp.rsc_id AS RscId, pp.player_name AS PlayerName, {TierOf(connection, member)} AS TierId FROM player_pool pp WHERE pp.rsc_id = @rscId;",
            new { rscId });
        if (player?.TierId is not { } tier || !mine.Contains(tier)) return (AddResult.NotYours, null, false);
        // DND: refused exactly as a player outside their tiers is.
        if (Dnd.IsDnd(connection, Franchise(connection), player.RscId, player.PlayerName)) return (AddResult.NotYours, null, false);

        // Two steps, each safe to repeat: the card (made only if it is not there), then the
        // player on this person's list.
        var newCard = LonglistRepository.Add(connection, Franchise(connection), player.RscId, player.PlayerName);
        if (ScoutDash.KeepByRscId(connection, Franchise(connection), player.RscId, member.DiscordId) is not { } kept)
            return (AddResult.NotYours, null, newCard);
        return (kept.WasMine ? AddResult.AlreadyMine : AddResult.Added, kept.EntryId, newCard);
    }

    /// <summary>Takes a player this person added themselves off their list. The longlist card
    /// stays: it is the GM's, whoever's adding made it.</summary>
    public static ScoutDash.DropResult Drop(SqliteConnection connection, Member member, long entryId)
        => Player(connection, member, entryId) is null
            ? ScoutDash.DropResult.NotThere
            : ScoutDash.Drop(connection, entryId, member.DiscordId);

    /// <summary>A player's past seasons, newest first, with the all-seasons line. Null when
    /// the player is not on this person's list.</summary>
    public static (PastSeason? All, IReadOnlyList<PastSeason> Seasons)? History(SqliteConnection connection, Member member, long entryId)
    {
        if (Player(connection, member, entryId) is not { RscId: { } rscId }) return null;
        var seasons = PlayerHistoryRepository.Seasons(connection, rscId);
        return (PlayerHistoryRepository.Average(seasons), seasons);
    }

    private static string Franchise(SqliteConnection connection)
        => SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
}
