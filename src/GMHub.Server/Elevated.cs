using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// The elevated scout: a scout the GM lets into the hub itself (/hub/), for the tiers they are
/// given on the Team page and the tabs the GM has left switched on in Settings.
///
/// Everything about the role is refused unless it is allowed by name. An elevated scout is
/// not staff: the GM-and-AGM checks all turn them away, and what they may reach is opened for
/// them one thing at a time, here and at the endpoints. So a request nobody thought about is
/// one they do not get.
///
/// The role exists only while the GM has it switched on. Switched off, the members marked
/// elevated are plain scouts everywhere (see <see cref="Members.RoleSql"/>), with nothing to
/// undo; switched back on, they are elevated scouts again with the tiers they had.
/// </summary>
public static class Elevated
{
    /// <summary>"true" while the role is switched on. Anything else, or nothing, is off.</summary>
    public const string EnabledKey = "elevated_scouts";

    /// <summary>The tabs that are on, as a comma list. Never saved means all of them; saved
    /// empty means none.</summary>
    public const string TabsKey = "elevated_tabs";

    /// <summary>Where each elevated scout's own Team Builder tier is remembered (see
    /// <see cref="SelectedTier"/>). Not one of the keys /api/prefs will read or write.</summary>
    private const string SelectedTierPref = "elevated-selected-tier";

    /// <summary>Every tab the GM can switch on or off for elevated scouts, by the name the
    /// hub's navigation gives its view, in the order the hub shows them.</summary>
    public static readonly IReadOnlyList<string> AllTabs = ["tryout", "players", "draft", "roster", "scheduler", "longlist"];

    /// <summary>
    /// What the hub's page asks for as it opens, whichever tab is shown. An elevated scout is
    /// always answered these, each by /api/rpc in a way that says nothing about a tier they do
    /// not hold (see there).
    /// </summary>
    public static readonly IReadOnlySet<string> ShellMethods = new HashSet<string>
    {
        "ping", "auth.get", "auth.logout", "sync.state", "updates.check",
        "ui.getSelectedTier", "ui.setSelectedTier", "season.get",
    };

    /// <summary>
    /// The hub's requests that belong to a tab, and the tabs each belongs to: an elevated scout
    /// may ask for one while at least one of its tabs is switched on. A request serves more
    /// than one tab where more than one page makes it (a player's scouting card opens from
    /// Players and from the Team Builder; the longlist's "add a player" box searches the way
    /// Tryouts does).
    ///
    /// Being here is not enough to be answered: see <see cref="ReadyMethods"/>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> TabMethods = new Dictionary<string, string[]>
    {
        // Players: the table, a player's profile and what is drawn on it.
        ["players.table"] = ["players"], ["players.profile"] = ["players"], ["players.list"] = ["players"],
        ["scouting.get"] = ["players", "roster"],
        ["longlist.history"] = ["players", "longlist"],

        // Longlist: the cards, and everything an AGM does to one.
        ["longlist.get"] = ["longlist"], ["longlist.add"] = ["longlist"], ["longlist.remove"] = ["longlist"],
        ["longlist.setDesignation"] = ["longlist"], ["longlist.setPriority"] = ["longlist"], ["longlist.setRound"] = ["longlist"],
        ["longlist.setRating"] = ["longlist"], ["longlist.setNote"] = ["longlist"], ["longlist.toShortlist"] = ["longlist"],

        // Tryouts: sessions, who is in them, the games and their scores.
        ["tryout.search"] = ["tryout", "longlist"],
        ["tryout.get"] = ["tryout"], ["tryout.createSession"] = ["tryout"], ["tryout.renameSession"] = ["tryout"],
        ["tryout.deleteSession"] = ["tryout"], ["tryout.addPlayer"] = ["tryout"], ["tryout.removePlayer"] = ["tryout"],
        ["tryout.setNote"] = ["tryout"], ["tryout.setVerdict"] = ["tryout"], ["tryout.setRound"] = ["tryout"],
        ["tryout.setResult"] = ["tryout"], ["tryout.toLonglist"] = ["tryout"], ["tryout.toShortlist"] = ["tryout"],
        ["tryout.setLeftOut"] = ["tryout"], ["tryout.setAlwaysIn"] = ["tryout"], ["tryout.inviteNext"] = ["tryout"],
        ["tryout.uninvite"] = ["tryout"], ["tryout.swap"] = ["tryout"], ["tryout.dealAgain"] = ["tryout"],

        // Draft: the board, and who the franchise has drafted. Not the invite message itself
        // (invites.save, invites.reset): that is the GM's and AGMs' wording. And not reading
        // the draft off the league's sheets (invites.poll, invites.pullBoard): see NeverMethods.
        ["draft.board"] = ["draft"], ["invites.get"] = ["draft"], ["invites.setFlag"] = ["draft"],

        // Team Builder: a tier's team, its shortlist and the plan for it.
        ["roster.get"] = ["roster"], ["roster.place"] = ["roster"], ["roster.unplace"] = ["roster"],
        ["shortlist.get"] = ["roster"], ["shortlist.search"] = ["roster"], ["shortlist.add"] = ["roster"],
        ["shortlist.remove"] = ["roster"], ["shortlist.place"] = ["roster"], ["shortlist.unplace"] = ["roster"],
        ["shortlist.reorder"] = ["roster"], ["shortlist.setNotes"] = ["roster"], ["plan.set"] = ["roster"],
    };

    /// <summary>
    /// The hub's requests an elevated scout is never answered, whatever is switched on: the
    /// pages they do not have (Trade, Trade Board, Season, Invites, Settings), running a sync,
    /// updating the server, and what only a desktop app can do. Nothing is refused because it
    /// is here (a name in none of these lists is refused just the same). They are listed so
    /// that every request the hub knows has been thought about: a test fails when the hub
    /// gains one that is in no list.
    /// </summary>
    public static readonly IReadOnlySet<string> NeverMethods = new HashSet<string>
    {
        "auth.login", "shell.openDiscordUser",
        "board.get", "board.options", "board.add", "board.update", "board.remove",
        "trade.franchises", "trade.players", "trade.sides", "trade.text",
        "season.schedule", "franchises.list",
        "invites.save", "invites.reset",
        // Following the draft as it runs is a sync: both read the league's sheets with the
        // GM's Google key and write to the whole franchise's pool and picks, every tier's. A
        // sync is never an elevated scout's to run; their board is read from what the GM's and
        // AGMs' pages (or the next sync) have brought in.
        "invites.poll", "invites.pullBoard",
        "settings.get", "settings.getFlags", "settings.getSheets", "settings.credential", "settings.pickCredential",
        "settings.setFranchise", "settings.setSheet", "settings.setTierMakerOutdated",
        "sync.run", "sync.setAutomatic", "updates.apply",
    };

    /// <summary>
    /// THE SWITCH BETWEEN "ALLOWED" AND "ANSWERED". A tab's request is answered for an elevated
    /// scout only once it is named here, and it is named here only once /api/rpc both checks
    /// what it is asked about (the tier, session, card or player must be of a tier they hold)
    /// and filters what it replies (other tiers' rows gone, and every MMR-derived value removed while <see cref="HidesMmr"/> says so).
    /// The hub's own replies carry every tier and every MMR, so a request that is not here is
    /// refused however the tabs are switched.
    ///
    /// Both are done by <see cref="ElevatedHub"/>, which keeps this list. A request the hub
    /// gains is put in <see cref="TabMethods"/> or <see cref="NeverMethods"/> first (a test
    /// insists on that), and is still refused until it is checked and filtered there by name.
    /// </summary>
    public static IReadOnlySet<string> ReadyMethods => ElevatedHub.Answered;

    public static bool IsOn(SqliteConnection connection)
        => SettingsRepository.Get(connection, EnabledKey) == "true";

    /// <summary>The tabs switched on for elevated scouts, in the hub's order.</summary>
    public static IReadOnlyList<string> Tabs(SqliteConnection connection)
    {
        var saved = SettingsRepository.Get(connection, TabsKey);
        if (saved is null) return AllTabs;
        var on = saved.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        return AllTabs.Where(on.Contains).ToList();
    }

    /// <summary>Whether elevated scouts may open this tab. A name that is not a tab is never open.</summary>
    public static bool MayOpen(SqliteConnection connection, string tab)
        => IsOn(connection) && Tabs(connection).Contains(tab);

    /// <summary>Whether this person is, right now, acting as an elevated scout: a real one, or
    /// the GM using "View as". A member is only ever read as one while the role is switched on.</summary>
    public static bool Is(Member? member) => member is { IsActive: true, Role: Members.Elevated };

    /// <summary>
    /// The tiers this elevated scout holds, highest first: the ones switched on for them on
    /// the Team page. The GM looking as an elevated scout has no tiers of their own to be given,
    /// so holds every tier the franchise has a team in. Anyone else holds none here.
    /// </summary>
    public static IReadOnlyList<TierChoice> TiersOf(SqliteConnection connection, Member member)
        => !Is(member) ? []
            // Only the GM's own "View as": anything else that merely looks like one (a member
            // read without its real role) gets the tiers it was given, which may be none.
            : member is { IsRealOwner: true, IsViewingAs: true } ? Team.FranchiseTiers(connection)
            : Team.TiersFor(connection, member.DiscordId);

    /// <summary>
    /// Whether the GM's switches allow elevated scouts this request: it is part of the shell,
    /// or it belongs to a tab that is on. A name in neither list is not allowed: refused by
    /// default, not by being listed.
    /// </summary>
    public static bool Allows(SqliteConnection connection, string method)
    {
        if (ShellMethods.Contains(method)) return IsOn(connection);
        return TabMethods.TryGetValue(method, out var tabs) && IsOn(connection) && Tabs(connection).Any(tabs.Contains);
    }

    /// <summary>Whether an elevated scout is answered this request: the switches allow it, and
    /// (for a tab's request) the server is ready to answer it safely (see <see cref="ReadyMethods"/>).</summary>
    public static bool MayCall(SqliteConnection connection, string method)
        => Allows(connection, method) && (ShellMethods.Contains(method) || ReadyMethods.Contains(method));

    // ---- which tier a player is in, for an elevated scout ----

    /// <summary>Whether an elevated scout's tiers go by the Rolling Tier List just now: while
    /// the Off season box is checked, and only then.</summary>
    public static bool UsesRollingTiers(SqliteConnection connection) => OffSeason.IsOn(connection);

    /// <summary>
    /// THE ONE TEST OF WHETHER AN ELEVATED SCOUT IS SHOWN MMR. While the Off season box is
    /// checked they are sent no MMR and nothing worked out from one: every MMR-named value, a
    /// tier's cap, and the keeper and count rounds are blanked, and a list the hub puts best MMR
    /// first is put by name (see <see cref="ElevatedHub"/>). Once it is unchecked (in season,
    /// after numbers lock) they are sent all of it exactly as an AGM is: the same values, the
    /// same caps and rounds, the hub's own order.
    ///
    /// Only that depends on this. Which tiers they hold, what they may ask about, which tabs
    /// are on and what their page hears are the same in both.
    /// </summary>
    public static bool HidesMmr(SqliteConnection connection) => OffSeason.IsOn(connection);

    /// <summary>
    /// The tier a player is in, for an elevated scout. This is the one place that says, and
    /// every filter and check made for them goes by it.
    ///
    /// While Off season is checked it is the Rolling Tier List's tier and nothing else (see
    /// <see cref="RollingTiers"/>): a player the list does not have has no tier, whatever the
    /// Tier Maker or the Contracts sheet says, and until the list has been read nobody has.
    /// Otherwise it is the tier the player pool has them in. A player with no RSC ID (a name
    /// typed in by hand) never has one.
    ///
    /// No tier means not shown: a player is theirs only when this is a tier they hold.
    /// </summary>
    public static long? PlayerTier(SqliteConnection connection, string? rscId)
    {
        if (string.IsNullOrWhiteSpace(rscId)) return null;
        return connection.ExecuteScalar<long?>(
            UsesRollingTiers(connection)
                ? "SELECT tier_id FROM server_rolling_tiers WHERE rsc_id = @rscId;"
                : "SELECT tier_id FROM player_pool WHERE rsc_id = @rscId COLLATE NOCASE;",
            new { rscId = rscId.Trim() });
    }

    /// <summary>
    /// Every player's tier at once, by RSC ID (whatever its case), by the same rule as
    /// <see cref="PlayerTier"/>: for filtering a whole reply without asking player by player.
    /// A player who is not in it has no tier.
    /// </summary>
    public static IReadOnlyDictionary<string, long> PlayerTiers(SqliteConnection connection)
    {
        var tiers = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var rows = connection.Query<(string RscId, long TierId)>(
            UsesRollingTiers(connection)
                ? "SELECT rsc_id, tier_id FROM server_rolling_tiers;"
                : "SELECT rsc_id, tier_id FROM player_pool WHERE rsc_id IS NOT NULL AND tier_id IS NOT NULL;");
        foreach (var row in rows) tiers.TryAdd(row.RscId.Trim(), row.TierId);
        return tiers;
    }

    /// <summary>
    /// The same rule in SQL, for a query that filters by tier itself: an expression giving the
    /// tier (or NULL) of the player whose RSC ID is <paramref name="rscId"/>, a column of the
    /// query. Neither argument may come from a request: they are written into the query as
    /// they are.
    /// </summary>
    /// <param name="poolTier">The column holding that player's tier in the player pool.</param>
    public static string PlayerTierSql(SqliteConnection connection, string rscId, string poolTier)
        => UsesRollingTiers(connection)
            ? $"(SELECT rt.tier_id FROM server_rolling_tiers rt WHERE rt.rsc_id = {rscId})"
            : poolTier;

    /// <summary>Whether this player is in one of the tiers this elevated scout holds. False for
    /// anyone who is not an elevated scout: this is never a way to let someone else in.</summary>
    public static bool HoldsPlayer(SqliteConnection connection, Member member, string? rscId)
        => Is(member) && PlayerTier(connection, rscId) is { } tier && TiersOf(connection, member).Any(t => t.Id == tier);

    // ---- whether a thing is of a tier they hold: the server's own endpoints ask these ----
    //
    // Each is false for anyone who is not an elevated scout, and false for a thing that does
    // not exist: the caller refuses both the same way, so nothing says which it was.

    public static bool HoldsTier(SqliteConnection connection, Member member, long? tierId)
        => tierId is { } tier && TiersOf(connection, member).Any(t => t.Id == tier);

    /// <summary>Whether a tryout session is the franchise's, of a tier they hold. A session with
    /// no tier is nobody's.</summary>
    public static bool HoldsSession(SqliteConnection connection, Member member, string franchise, long sessionId)
        => HoldsTier(connection, member, connection.ExecuteScalar<long?>(
            "SELECT tier_id FROM tryout_sessions WHERE session_id = @sessionId AND franchise_name = @franchise COLLATE NOCASE;",
            new { sessionId, franchise }));

    /// <summary>Whether a longlist card is of a player in a tier they hold (the player's own
    /// tier, by <see cref="PlayerTier"/>). A card with no RSC ID is nobody's.</summary>
    public static bool HoldsCard(SqliteConnection connection, Member member, string franchise, long entryId)
        => Dnd.Card(connection, franchise, entryId) is { } card && HoldsPlayer(connection, member, card.RscId);

    /// <summary>Whether a Team Builder shortlist entry is on the shortlist of a tier they hold.</summary>
    public static bool HoldsShortlistEntry(SqliteConnection connection, Member member, string franchise, long entryId)
        => HoldsTier(connection, member, connection.ExecuteScalar<long?>(
            "SELECT tier_id FROM shortlist_entries WHERE entry_id = @entryId AND franchise_name = @franchise COLLATE NOCASE;",
            new { entryId, franchise }));

    /// <summary>
    /// Whether a shared note (see <see cref="NoteLocks"/>) is one they may write in: a
    /// shortlisted player's, on the shortlist of a tier they hold. The notes on the franchise's
    /// own players (Current Rosters) are never theirs.
    /// </summary>
    public static bool HoldsNote(SqliteConnection connection, Member member, string franchise, string? key)
        => NoteLocks.IsKey(key) && key!.StartsWith("shortlist:", StringComparison.Ordinal)
            && long.TryParse(key["shortlist:".Length..], out var entryId)
            && HoldsShortlistEntry(connection, member, franchise, entryId);

    /// <summary>Saves the switch and the tabs. A name that is not a tab is dropped.</summary>
    public static void Save(SqliteConnection connection, bool enabled, IEnumerable<string> tabs)
    {
        var wasOn = IsOn(connection);
        var wanted = tabs.ToHashSet(StringComparer.Ordinal);
        using var tx = connection.BeginTransaction();
        connection.Execute(
            """
            INSERT INTO app_settings (key, value) VALUES (@EnabledKey, @enabled), (@TabsKey, @tabs)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """,
            new { EnabledKey, enabled = enabled ? "true" : "false", TabsKey, tabs = string.Join(',', AllTabs.Where(wanted.Contains)) }, tx);
        // While the role was off its members were plain scouts, and may have been given
        // players. An elevated scout is not someone players are assigned to (see
        // Team.SetRole), so those go as the role comes back.
        if (enabled && !wasOn)
            connection.Execute(
                """
                DELETE FROM server_scout_players
                WHERE how = 'assigned' AND discord_id IN (SELECT discord_id FROM server_members WHERE role = 'scout' AND elevated = 1);
                """, transaction: tx);
        tx.Commit();
    }

    /// <summary>What Settings shows the GM: the switch, and each tab on or off.</summary>
    public static object State(SqliteConnection connection)
    {
        var on = Tabs(connection);
        return new { enabled = IsOn(connection), tabs = AllTabs.ToDictionary(t => t, t => on.Contains(t)) };
    }

    // ---- the Team Builder tier each elevated scout was last on ----

    /// <summary>
    /// The tier an elevated scout's Team Builder opens on. The hub remembers one tier for
    /// everybody; theirs is kept per person, so they never land on a tier that someone else
    /// chose and they do not hold, and never move anyone else's. One they no longer hold is
    /// forgotten in favour of the highest they do; with no tiers there is none.
    /// </summary>
    public static long? SelectedTier(SqliteConnection connection, Member member)
    {
        var held = TiersOf(connection, member);
        if (held.Count == 0) return null;
        var saved = connection.ExecuteScalar<string?>(
            "SELECT value FROM server_member_prefs WHERE discord_id = @id AND pref_key = @SelectedTierPref;",
            new { id = member.DiscordId, SelectedTierPref });
        return long.TryParse(saved, out var tier) && held.Any(t => t.Id == tier) ? tier : held[0].Id;
    }

    /// <returns>False when the tier is not one they hold; nothing is saved.</returns>
    public static bool SetSelectedTier(SqliteConnection connection, Member member, long tierId)
    {
        if (TiersOf(connection, member).All(t => t.Id != tierId)) return false;
        connection.Execute(
            """
            INSERT INTO server_member_prefs (discord_id, pref_key, value, updated_at) VALUES (@id, @SelectedTierPref, @value, @now)
            ON CONFLICT (discord_id, pref_key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
            """, new { id = member.DiscordId, SelectedTierPref, value = tierId.ToString(), now = DateTime.UtcNow.ToString("O") });
        return true;
    }
}
