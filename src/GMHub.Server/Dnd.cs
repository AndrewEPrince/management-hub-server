using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>A player on the DND list, as the GM and AGMs see it.</summary>
public sealed class DndPlayer
{
    public long Id { get; set; }
    public string? RscId { get; set; }
    public string PlayerName { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>Where they were marked DND: longlist, tryout or dnd (the DND list itself).</summary>
    public string AddedFrom { get; set; } = "";
    /// <summary>For one marked at a tryout, that session's name.</summary>
    public string? FromDetail { get; set; }
    public long? TierId { get; set; }
    public string? Tier { get; set; }
    public long? TierRank { get; set; }
    public double? Mmr { get; set; }
    public string? ContractStatus { get; set; }
    public string CreatedBy { get; set; } = "";
    public string? CreatedByName { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? UpdatedByName { get; set; }
    public string? UpdatedAt { get; set; }
    /// <summary>Their longlist card, kept out of sight while they are DND. Null when they
    /// were never on the longlist.</summary>
    public long? EntryId { get; set; }
    /// <summary>How many scouts rated them on their longlist card (a note alone is not scouting,
    /// as on the card itself). Kept, and back with it.</summary>
    public long ScoutCount { get; set; }
}

/// <summary>A player as a longlist card or a tryout seat names them.</summary>
public sealed class DndWho
{
    public string? RscId { get; set; }
    public string PlayerName { get; set; } = "";
    public string? Verdict { get; set; }
    public string? Session { get; set; }
}

/// <summary>
/// The DND list: players the franchise will not draft, each with why.
///
/// It is the one record of who is DND. A player on it is left off the longlist (their card
/// and its ratings are kept, and come back when they are taken off) and is out of every
/// scout's reach: a scout's search reports them as outside their tiers, and they cannot be
/// added, shown or rated, exactly as if they played in a tier the scout was not given.
/// </summary>
public static class Dnd
{
    public const int MaxReason = 500;

    /// <summary>
    /// Whether a DND row (d) is the player on a longlist card (le): the same RSC ID, or, where
    /// either was typed in by hand, the same name.
    /// </summary>
    private const string SamePlayer =
        "(le.rsc_id = d.rsc_id OR ((le.rsc_id IS NULL OR d.rsc_id IS NULL) AND lower(le.player_name) = lower(d.player_name)))";

    /// <summary>A condition on a longlist card (le): true while that player is DND.</summary>
    public const string OnList =
        "EXISTS (SELECT 1 FROM server_dnd d WHERE d.franchise_name = le.franchise_name AND d.removed_at IS NULL AND "
        + SamePlayer + ")";

    /// <summary>A condition on a pool player (pp): true while that player is DND for @franchise.</summary>
    public const string PoolPlayerOnList =
        "EXISTS (SELECT 1 FROM server_dnd d WHERE d.franchise_name = @franchise AND d.removed_at IS NULL AND "
        + "(d.rsc_id = pp.rsc_id OR (d.rsc_id IS NULL AND lower(d.player_name) = lower(pp.player_name))))";

    private static string Key(string? rscId, string name)
        => string.IsNullOrWhiteSpace(rscId) ? $"name:{name.Trim().ToLowerInvariant()}" : rscId.Trim();

    /// <summary>The reason, tidied, or why it cannot be saved.</summary>
    public static (string? Reason, string? Problem) CheckReason(string? reason)
    {
        var text = (reason ?? "").Trim();
        if (text.Length == 0) return (null, "Say why they are DND.");
        if (text.Length > MaxReason) return (null, $"Keep the reason under {MaxReason} characters.");
        return (text, null);
    }

    private const string Select =
        """
        SELECT d.dnd_id AS Id, d.rsc_id AS RscId, d.player_name AS PlayerName, d.reason AS Reason,
               d.added_from AS AddedFrom, d.from_detail AS FromDetail,
               pp.tier_id AS TierId, t.name AS Tier, t.rank_order AS TierRank, pp.current_mmr AS Mmr,
               pp.contract_status AS ContractStatus,
               d.created_by AS CreatedBy, d.created_by_name AS CreatedByName, d.created_at AS CreatedAt,
               d.updated_by_name AS UpdatedByName, d.updated_at AS UpdatedAt,
               (SELECT le.entry_id FROM longlist_entries le
                WHERE d.franchise_name = le.franchise_name AND (le.rsc_id = d.rsc_id OR ((le.rsc_id IS NULL OR d.rsc_id IS NULL) AND lower(le.player_name) = lower(d.player_name)))
                ORDER BY le.entry_id LIMIT 1) AS EntryId,
               0 AS ScoutCount
        FROM server_dnd d
        LEFT JOIN player_pool pp ON pp.rsc_id = d.rsc_id
        LEFT JOIN tiers t ON t.tier_id = pp.tier_id
        """;

    /// <summary>Everyone on the list, newest first.</summary>
    public static IReadOnlyList<DndPlayer> List(SqliteConnection connection, string franchise)
        => WithScoutCounts(connection, connection.Query<DndPlayer>(
            Select + "\n" + """
            WHERE d.franchise_name = @franchise AND d.removed_at IS NULL
            ORDER BY d.created_at DESC, d.dnd_id DESC;
            """, new { franchise }).ToList());

    public static DndPlayer? Get(SqliteConnection connection, string franchise, long id)
        => connection.QuerySingleOrDefault<DndPlayer>(
            Select + "\n" + "WHERE d.franchise_name = @franchise AND d.dnd_id = @id;", new { franchise, id }) is { } player
            ? WithScoutCounts(connection, [player])[0]
            : null;

    /// <summary>
    /// Fills in how many scouts rated each player on their kept longlist card. A scout counts
    /// when their sheet has a number in a scouting criterion in use, as on the card itself
    /// (see ScoutCriteria): which criteria those are is the GM's choice, so it cannot be
    /// written into the query.
    /// </summary>
    private static List<DndPlayer> WithScoutCounts(SqliteConnection connection, List<DndPlayer> players)
    {
        if (players.Count == 0) return players;
        var sheets = connection.Query<(long Id, long EntryId, string Scout)>(
            $"""
            SELECT d.dnd_id, sr.entry_id, sr.scout
            FROM server_dnd d
            JOIN longlist_entries le ON d.franchise_name = le.franchise_name AND {SamePlayer}
            JOIN scout_ratings sr ON sr.entry_id = le.entry_id
            WHERE d.dnd_id IN @ids;
            """, new { ids = players.Select(p => p.Id).ToArray() }).ToList();
        if (sheets.Count == 0) return players;
        var rated = ScoutCriteria.Sheets(connection, null, ScoutCriteria.All(connection))
            .Where(s => s.Rated).Select(s => (s.EntryId, s.Scout)).ToHashSet();
        var counts = sheets.Where(s => rated.Contains((s.EntryId, s.Scout)))
            .GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.Select(s => s.Scout).Distinct().Count());
        foreach (var player in players) player.ScoutCount = counts.GetValueOrDefault(player.Id);
        return players;
    }

    /// <summary>The list's row for a player, if they are on it now.</summary>
    public static long? Find(SqliteConnection connection, string franchise, string? rscId, string name)
        => connection.ExecuteScalar<long?>(
            """
            SELECT dnd_id FROM server_dnd
            WHERE franchise_name = @franchise AND removed_at IS NULL
              AND (player_key = @key OR (@rscId IS NOT NULL AND rsc_id = @rscId)
                   OR ((rsc_id IS NULL OR @rscId IS NULL) AND lower(player_name) = lower(@name)))
            LIMIT 1;
            """, new { franchise, key = Key(rscId, name), rscId = string.IsNullOrWhiteSpace(rscId) ? null : rscId, name = name.Trim() });

    public static bool IsDnd(SqliteConnection connection, string franchise, string? rscId, string name)
        => Find(connection, franchise, rscId, name) is not null;

    /// <summary>
    /// Puts a player on the list with the reason given, or, if they are on it already, gives
    /// their entry the new reason. Their longlist card, if they have one, is marked DND too.
    /// </summary>
    public static long Mark(SqliteConnection connection, string franchise, string? rscId, string name,
        string reason, string from, string? detail, Member by, (string? Designation, long? Priority)? cardBefore = null)
    {
        rscId = string.IsNullOrWhiteSpace(rscId) ? null : rscId.Trim();
        name = name.Trim();
        var now = DateTime.UtcNow.ToString("O");
        using var tx = connection.BeginTransaction();

        long id;
        if (Find(connection, franchise, rscId, name) is { } on)
        {
            connection.Execute(
                """
                UPDATE server_dnd SET reason = @reason, updated_by = @by, updated_by_name = @byName, updated_at = @now
                WHERE dnd_id = @on;
                """, new { on, reason, by = by.DiscordId, byName = by.DisplayName, now }, tx);
            id = on;
        }
        else
        {
            // What their longlist card said before they were marked, put back if they are taken
            // off again. A hub request that marks them changes the card first, so its caller
            // reads the card beforehand and passes that in. A card already DND goes back to undecided.
            var before = cardBefore ?? CardState(connection, franchise, rscId, name, tx);
            var keep = before.Designation == LonglistRepository.DoNotDraft ? (Designation: (string?)null, Priority: (long?)null) : before;

            // Someone taken off and marked again is a fresh decision: it is this one's reason,
            // place and person that the list shows.
            id = connection.ExecuteScalar<long>(
                """
                INSERT INTO server_dnd (franchise_name, player_key, rsc_id, player_name, reason, added_from, from_detail,
                                        created_by, created_by_name, created_at, prev_designation, prev_priority)
                VALUES (@franchise, @key, @rscId, @name, @reason, @from, @detail, @by, @byName, @now, @prevDesignation, @prevPriority)
                ON CONFLICT (franchise_name, player_key) DO UPDATE SET
                    rsc_id = excluded.rsc_id, player_name = excluded.player_name, reason = excluded.reason,
                    added_from = excluded.added_from, from_detail = excluded.from_detail,
                    created_by = excluded.created_by, created_by_name = excluded.created_by_name, created_at = excluded.created_at,
                    updated_by = NULL, updated_by_name = NULL, updated_at = NULL, removed_at = NULL,
                    prev_designation = excluded.prev_designation, prev_priority = excluded.prev_priority;
                SELECT dnd_id FROM server_dnd WHERE franchise_name = @franchise AND player_key = @key;
                """,
                new { franchise, key = Key(rscId, name), rscId, name, reason, from, detail, by = by.DiscordId, byName = by.DisplayName, now,
                      prevDesignation = keep.Designation, prevPriority = keep.Priority }, tx);
        }
        MarkCard(connection, franchise, id, dnd: true, tx);
        tx.Commit();
        return id;
    }

    /// <summary>A player's longlist card's sign/draft call and priority, as they are now.</summary>
    public static (string? Designation, long? Priority) CardState(SqliteConnection connection, string franchise,
        string? rscId, string name, SqliteTransaction? tx = null)
    {
        rscId = string.IsNullOrWhiteSpace(rscId) ? null : rscId.Trim();
        return connection.QueryFirstOrDefault<(string? Designation, long? Priority)>(
            """
            SELECT designation, priority FROM longlist_entries
            WHERE franchise_name = @franchise COLLATE NOCASE
              AND (rsc_id = @rscId OR ((rsc_id IS NULL OR @rscId IS NULL) AND lower(player_name) = lower(@name)))
            ORDER BY entry_id LIMIT 1;
            """, new { franchise, rscId, name = name.Trim() }, tx);
    }

    /// <returns>False when the player is no longer on the list.</returns>
    public static bool SetReason(SqliteConnection connection, string franchise, long id, string reason, Member by)
        => connection.Execute(
            """
            UPDATE server_dnd SET reason = @reason, updated_by = @by, updated_by_name = @byName, updated_at = @now
            WHERE dnd_id = @id AND franchise_name = @franchise AND removed_at IS NULL;
            """, new { id, franchise, reason, by = by.DiscordId, byName = by.DisplayName, now = DateTime.UtcNow.ToString("O") }) > 0;

    /// <summary>
    /// Takes a player off the list. Their longlist card shows again as it was before they were
    /// marked (undecided when DND was pressed on the card itself), and a tryout's DND call on
    /// them is cleared, so no page still says they are DND.
    /// </summary>
    /// <returns>False when they were not on it.</returns>
    public static bool Remove(SqliteConnection connection, string franchise, long id)
    {
        using var tx = connection.BeginTransaction();
        var done = connection.Execute(
            "UPDATE server_dnd SET removed_at = @now WHERE dnd_id = @id AND franchise_name = @franchise AND removed_at IS NULL;",
            new { id, franchise, now = DateTime.UtcNow.ToString("O") }, tx) > 0;
        if (done)
        {
            MarkCard(connection, franchise, id, dnd: false, tx);
            connection.Execute(
                $"""
                UPDATE tryout_participants AS le
                SET verdict = NULL
                WHERE le.verdict = 'dnd'
                  AND le.session_id IN (SELECT session_id FROM tryout_sessions WHERE franchise_name = @franchise COLLATE NOCASE)
                  AND EXISTS (SELECT 1 FROM server_dnd d WHERE d.dnd_id = @id AND {SamePlayer});
                """, new { franchise, id }, tx);
        }
        tx.Commit();
        return done;
    }

    /// <summary>Where a list entry was made: longlist, tryout or dnd.</summary>
    public static string? AddedFrom(SqliteConnection connection, long id)
        => connection.ExecuteScalar<string?>("SELECT added_from FROM server_dnd WHERE dnd_id = @id;", new { id });

    /// <summary>How many pool players go by this name (2 is enough to know it is not one).</summary>
    public static int PoolNamed(SqliteConnection connection, string name)
        => connection.Query<string>(
            "SELECT rsc_id FROM player_pool WHERE player_name = @name COLLATE NOCASE LIMIT 2;", new { name = name.Trim() }).Count();

    /// <summary>Puts back a player just taken off (the page's Undo).</summary>
    /// <returns>False when there is nothing to put back.</returns>
    public static bool Restore(SqliteConnection connection, string franchise, long id)
    {
        using var tx = connection.BeginTransaction();
        var done = connection.Execute(
            "UPDATE server_dnd SET removed_at = NULL WHERE dnd_id = @id AND franchise_name = @franchise AND removed_at IS NOT NULL;",
            new { id, franchise }, tx) > 0;
        if (done) MarkCard(connection, franchise, id, dnd: true, tx);
        tx.Commit();
        return done;
    }

    /// <summary>Who is on a longlist card of this franchise's.</summary>
    public static DndWho? Card(SqliteConnection connection, string franchise, long entryId)
        => connection.QuerySingleOrDefault<DndWho>(
            """
            SELECT rsc_id AS RscId, player_name AS PlayerName FROM longlist_entries
            WHERE entry_id = @entryId AND franchise_name = @franchise COLLATE NOCASE;
            """, new { entryId, franchise });

    /// <summary>Who sits in a tryout seat, with the call made on them and the session's name.</summary>
    public static DndWho? Seat(SqliteConnection connection, string franchise, long sessionId, long seat)
        => connection.QuerySingleOrDefault<DndWho>(
            """
            SELECT tp.rsc_id AS RscId, tp.player_name AS PlayerName, tp.verdict AS Verdict, ts.name AS Session
            FROM tryout_participants tp JOIN tryout_sessions ts ON ts.session_id = tp.session_id
            WHERE tp.session_id = @sessionId AND tp.seat = @seat AND ts.franchise_name = @franchise COLLATE NOCASE;
            """, new { sessionId, seat, franchise });

    /// <summary>
    /// A name as the hub links it to the pool: to a player only when exactly one has that name.
    /// </summary>
    public static string? PoolId(SqliteConnection connection, string name)
    {
        var matches = connection.Query<string>(
            "SELECT rsc_id FROM player_pool WHERE player_name = @name COLLATE NOCASE LIMIT 2;", new { name = name.Trim() }).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>Longlist cards hidden because their player is DND.</summary>
    public static HashSet<long> HiddenCards(SqliteConnection connection, string franchise)
        => connection.Query<long>(
            $"SELECT le.entry_id FROM longlist_entries le WHERE le.franchise_name = @franchise COLLATE NOCASE AND {OnList};",
            new { franchise }).ToHashSet();

    /// <summary>
    /// Keeps a player's longlist card in step with the list: marked DND (with no priority, which
    /// cannot sit beside it) while they are on it, and as it was before once they are taken off.
    /// </summary>
    private static void MarkCard(SqliteConnection connection, string franchise, long id, bool dnd, SqliteTransaction tx)
        => connection.Execute(
            $"""
            UPDATE longlist_entries AS le
            SET designation = CASE WHEN @dnd = 1 THEN 'dnd'
                                   ELSE (SELECT d.prev_designation FROM server_dnd d WHERE d.dnd_id = @id) END,
                priority = CASE WHEN @dnd = 1 THEN 0
                                ELSE COALESCE((SELECT d.prev_priority FROM server_dnd d WHERE d.dnd_id = @id), le.priority) END
            WHERE le.franchise_name = @franchise COLLATE NOCASE
              AND (@dnd = 1 OR le.designation = 'dnd')
              AND EXISTS (SELECT 1 FROM server_dnd d WHERE d.dnd_id = @id AND {SamePlayer});
            """, new { franchise, id, dnd = dnd ? 1 : 0 }, tx);
}
