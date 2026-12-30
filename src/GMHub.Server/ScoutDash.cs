using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// A scout's own list of players, and the GM's and AGMs' "Assign scout".
///
/// A scout's page starts empty. A longlist player is on it when the scout added them by
/// searching, when the GM or an AGM assigned them, or when the scout has already rated them or
/// written a note on them (so nothing a scout has done is ever hidden, whatever rows are or
/// are not in <c>server_scout_players</c>). The list only ever narrows what the scout's tiers
/// allow: a player outside their tiers, or on the DND list, is not shown to them whatever is
/// kept here (see <see cref="Scouting"/>).
///
/// On the longlist, a scout is named to the GM and AGMs only, and goes by a key that is good
/// for that card alone — never a Discord id (the same rule as <see cref="LeftOutRatings.Key"/>).
/// </summary>
public static class ScoutDash
{
    public const string Own = "own", Assigned = "assigned";

    /// <summary>
    /// A condition on <c>sr</c>, this scout's own sheet on the player (LEFT JOINed, so it may be
    /// missing): true when they have entered anything on it. Numbers in criteria the GM has
    /// since removed count too, so removing a criterion can never take a player off a list.
    /// </summary>
    public const string HasWork =
        """
        (sr.entry_id IS NOT NULL AND (
            (sr.note IS NOT NULL AND trim(sr.note) <> '')
            OR sr.possession IS NOT NULL OR sr.def_rotations IS NOT NULL OR sr.off_rotations IS NOT NULL
            OR sr.personality IS NOT NULL OR sr.decision_making IS NOT NULL
            OR EXISTS (SELECT 1 FROM server_scout_scores ss WHERE ss.entry_id = sr.entry_id AND ss.scout = sr.scout)))
        """;

    /// <summary>A condition on a longlist card (<c>le</c>), the scout's sheet on it (<c>sr</c>)
    /// and <c>@scout</c>: true when the player is on that scout's list.</summary>
    public const string OnDash =
        $"""
        (EXISTS (SELECT 1 FROM server_scout_players sp WHERE sp.entry_id = le.entry_id AND sp.discord_id = @scout)
         OR {HasWork})
        """;

    private static string Now => DateTime.UtcNow.ToString("O");

    /// <summary>Keeps a player on a scout's list as one of their own. Safe to repeat.</summary>
    public static void Keep(SqliteConnection connection, long entryId, string discordId)
        => connection.Execute(
            """
            INSERT OR IGNORE INTO server_scout_players (entry_id, discord_id, how, added_at)
            VALUES (@entryId, @discordId, 'own', @now);
            """, new { entryId, discordId, now = Now });

    /// <summary>Keeps a pool player on a scout's list by their RSC ID, once they have a
    /// longlist card. Safe to repeat.</summary>
    /// <returns>The card's id and whether the player was already on the scout's list; null
    /// when the franchise has no card for that player.</returns>
    public static (long EntryId, bool WasMine)? KeepByRscId(SqliteConnection connection, string franchise, string rscId, string discordId)
    {
        var card = connection.QuerySingleOrDefault<MineRow>(
            $"""
            SELECT le.entry_id AS EntryId, {OnDash} AS Mine
            FROM longlist_entries le
            LEFT JOIN scout_ratings sr ON sr.entry_id = le.entry_id AND sr.scout = @scout
            WHERE le.franchise_name = @franchise COLLATE NOCASE AND le.rsc_id = @rscId;
            """, new { franchise, rscId, scout = discordId });
        if (card is not { } found) return null;
        Keep(connection, found.EntryId, discordId);
        return (found.EntryId, found.Mine != 0);
    }

    private sealed class MineRow
    {
        public long EntryId { get; set; }
        public long Mine { get; set; }
    }

    public enum DropResult { Removed, Assigned, HasWork, NotThere }

    /// <summary>
    /// Takes a player a scout added themselves off their list. Never one that was assigned to
    /// them, and never one they have rated or written about: the check and the delete are one
    /// statement, so a rating saved at the same moment cannot be left with no player to show
    /// it under.
    /// </summary>
    public static DropResult Drop(SqliteConnection connection, long entryId, string discordId)
    {
        var removed = connection.Execute(
            $"""
            DELETE FROM server_scout_players
            WHERE entry_id = @entryId AND discord_id = @discordId AND how = 'own'
              AND NOT EXISTS (SELECT 1 FROM server_scout_players a
                              WHERE a.entry_id = @entryId AND a.discord_id = @discordId AND a.how = 'assigned')
              AND NOT EXISTS (SELECT 1 FROM scout_ratings sr
                              WHERE sr.entry_id = @entryId AND sr.scout = @discordId AND {HasWork});
            """, new { entryId, discordId }) > 0;
        if (removed) return DropResult.Removed;

        if (IsAssigned(connection, entryId, discordId)) return DropResult.Assigned;
        var worked = connection.ExecuteScalar<long>(
            $"SELECT count(*) FROM scout_ratings sr WHERE sr.entry_id = @entryId AND sr.scout = @discordId AND {HasWork};",
            new { entryId, discordId }) > 0;
        return worked ? DropResult.HasWork : DropResult.NotThere;
    }

    public static bool IsAssigned(SqliteConnection connection, long entryId, string discordId)
        => connection.ExecuteScalar<long>(
            "SELECT count(*) FROM server_scout_players WHERE entry_id = @entryId AND discord_id = @discordId AND how = 'assigned';",
            new { entryId, discordId }) > 0;

    // ---- assigning ----

    /// <summary>Gives a longlist player to a scout. Safe to repeat: the first one to assign is
    /// the one remembered.</summary>
    public static void Assign(SqliteConnection connection, long entryId, string discordId, Member by)
        => connection.Execute(
            """
            INSERT OR IGNORE INTO server_scout_players (entry_id, discord_id, how, by_id, by_name, added_at)
            VALUES (@entryId, @discordId, 'assigned', @byId, @byName, @now);
            """, new { entryId, discordId, byId = by.DiscordId, byName = by.DisplayName, now = Now });

    /// <summary>Takes the assignment back. Nothing the scout entered is touched, and a player
    /// they have rated, noted or added themselves stays on their list. Safe to repeat.</summary>
    public static void Unassign(SqliteConnection connection, long entryId, string discordId)
        => connection.Execute(
            "DELETE FROM server_scout_players WHERE entry_id = @entryId AND discord_id = @discordId AND how = 'assigned';",
            new { entryId, discordId });

    private sealed class CardRow
    {
        public long EntryId { get; set; }
        public string PlayerName { get; set; } = "";
        public long? TierId { get; set; }
        public string? Tier { get; set; }
    }

    private sealed class MemberRow
    {
        public string DiscordId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Role { get; set; } = "";
        public string Status { get; set; } = "";
        public bool IsScout => Role == Members.Scout && Status == Members.Active;
    }

    private sealed class AssignedRow
    {
        public long EntryId { get; set; }
        public string DiscordId { get; set; } = "";
        public string? ByName { get; set; }
        public string AddedAt { get; set; } = "";
        public long? TierId { get; set; }
    }

    /// <summary>One scout as "Assign scout" lists them.</summary>
    public sealed record PickerScout(string Key, string Name, bool Assigned, string? ByName, string? At);

    /// <summary>Someone the player is still assigned to who does not scout them any more.
    /// <paramref name="Why"/>: "tier" (they no longer have the player's tier) or "role" (they
    /// are no longer a scout).</summary>
    public sealed record PickerStale(string Key, string Name, string Why);

    /// <summary>
    /// What "Assign scout" shows for one longlist card. <see cref="Why"/> says why nobody can
    /// be chosen, when nobody can: "nopool" (the player is not in the league's pool, or has no
    /// tier there, so no scout covers them), "notier" (the franchise has no team in their
    /// tier) or "noscouts" (no scout has been given that tier).
    /// </summary>
    public sealed record PickerView(long EntryId, string Name, string? Tier, string? Why,
        IReadOnlyList<PickerScout> Scouts, IReadOnlyList<PickerStale> Stale)
    {
        /// <summary>The names the longlist card shows: the scouts it is assigned to who scout it.</summary>
        public IReadOnlyList<string> Assigned => Scouts.Where(s => s.Assigned).Select(s => s.Name).ToList();
    }

    private static CardRow? Card(SqliteConnection connection, string franchise, long entryId)
        => connection.QuerySingleOrDefault<CardRow>(
            $"""
            SELECT le.entry_id AS EntryId, le.player_name AS PlayerName, pp.tier_id AS TierId, t.name AS Tier
            FROM longlist_entries le
            LEFT JOIN player_pool pp ON pp.rsc_id = le.rsc_id
            LEFT JOIN tiers t ON t.tier_id = pp.tier_id
            WHERE le.entry_id = @entryId AND le.franchise_name = @franchise COLLATE NOCASE AND NOT {Dnd.OnList};
            """, new { entryId, franchise });

    private static List<MemberRow> Everyone(SqliteConnection connection)
        => connection.Query<MemberRow>(
            // The role as it counts now: an elevated scout is not a scout here, so is not
            // listed by "Assign scout" and is not named on a card.
            $"SELECT discord_id AS DiscordId, display_name AS DisplayName, {Members.RoleSql()} AS Role, status AS Status FROM server_members;").ToList();

    /// <summary>The picker for one card, or null when it is not on this franchise's longlist
    /// (a DND player's card is kept out of sight, so it is not).</summary>
    public static PickerView? Picker(SqliteConnection connection, string franchise, long entryId)
    {
        if (Card(connection, franchise, entryId) is not { } card) return null;

        var secret = LeftOutRatings.Secret(connection);
        var members = Everyone(connection);
        var rows = connection.Query<AssignedRow>(
            """
            SELECT entry_id AS EntryId, discord_id AS DiscordId, by_name AS ByName, added_at AS AddedAt
            FROM server_scout_players WHERE entry_id = @entryId AND how = 'assigned';
            """, new { entryId }).ToDictionary(r => r.DiscordId);

        var franchiseTiers = Team.FranchiseTiers(connection);
        var tier = franchiseTiers.FirstOrDefault(t => t.Id == card.TierId);
        var given = Team.AssignedTiers(connection);
        bool Scouts(MemberRow m) => tier is not null && m.IsScout && given[m.DiscordId].Contains(tier.Id);

        var scouts = members.Where(Scouts)
            .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.DiscordId, StringComparer.Ordinal)
            .Select(m =>
            {
                rows.TryGetValue(m.DiscordId, out var row);
                return new PickerScout(LeftOutRatings.Key(secret, entryId, m.DiscordId), m.DisplayName, row is not null, row?.ByName, row?.AddedAt);
            }).ToList();
        var stale = members.Where(m => rows.ContainsKey(m.DiscordId) && !Scouts(m))
            .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.DiscordId, StringComparer.Ordinal)
            .Select(m => new PickerStale(LeftOutRatings.Key(secret, entryId, m.DiscordId), m.DisplayName, m.IsScout ? "tier" : "role"))
            .ToList();

        var why = card.TierId is null ? "nopool" : tier is null ? "notier" : scouts.Count == 0 ? "noscouts" : null;
        return new PickerView(card.EntryId, card.PlayerName, card.Tier, why, scouts, stale);
    }

    /// <summary>The member a picker key names on this card, whoever they are now.</summary>
    public static Member? Resolve(SqliteConnection connection, long entryId, string key)
    {
        var secret = LeftOutRatings.Secret(connection);
        var found = Everyone(connection).FirstOrDefault(m => LeftOutRatings.Key(secret, entryId, m.DiscordId) == key);
        return found is null ? null : Members.Find(connection, found.DiscordId);
    }

    /// <summary>
    /// Each longlist card in a hub reply (its "entries", or "state.entries") is given
    /// "assigned": the names of the scouts it is assigned to, in name order. Only those who
    /// scout the player now — an active scout who has the player's tier — so the card never
    /// names someone who cannot see them. The hub's pages are the GM's and AGMs' alone.
    /// </summary>
    public static object? OnLonglistReply(SqliteConnection connection, string franchise, object? result, JsonSerializerOptions json)
    {
        var reply = result as JsonObject ?? JsonSerializer.SerializeToNode(result, json) as JsonObject;
        if (reply is null) return result;
        var holder = reply["state"] as JsonObject ?? reply;
        if (holder["entries"] is not JsonArray cards) return result;

        var franchiseTiers = Team.FranchiseTiers(connection).Select(t => t.Id).ToHashSet();
        var given = Team.AssignedTiers(connection);
        var scouts = Everyone(connection).Where(m => m.IsScout).ToDictionary(m => m.DiscordId);
        var names = connection.Query<AssignedRow>(
                """
                SELECT sp.entry_id AS EntryId, sp.discord_id AS DiscordId, pp.tier_id AS TierId
                FROM server_scout_players sp
                JOIN longlist_entries le ON le.entry_id = sp.entry_id
                JOIN player_pool pp ON pp.rsc_id = le.rsc_id
                WHERE sp.how = 'assigned' AND le.franchise_name = @franchise COLLATE NOCASE;
                """, new { franchise })
            .Where(r => r.TierId is { } tier && franchiseTiers.Contains(tier)
                        && scouts.ContainsKey(r.DiscordId) && given[r.DiscordId].Contains(tier))
            .ToLookup(r => r.EntryId, r => scouts[r.DiscordId].DisplayName);

        foreach (var card in cards.OfType<JsonObject>())
        {
            var id = card["entryId"] is JsonValue v && v.TryGetValue<long>(out var big) ? big
                : card["entryId"] is JsonValue n && n.TryGetValue<int>(out var small) ? small : (long?)null;
            var assigned = id is { } entryId ? names[entryId].OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray() : [];
            card["assigned"] = JsonSerializer.SerializeToNode(assigned);
        }
        return reply;
    }
}
