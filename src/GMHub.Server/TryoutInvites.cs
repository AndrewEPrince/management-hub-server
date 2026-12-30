using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// Tryouts' list of the longlist, for adding people to a session in one press, and who is
/// invited to the next tryout.
///
/// The list is everyone on the longlist who is not in the open session and not DND, each with
/// how many of the franchise's tryouts they have been to. Invited players come first. An invite
/// is made on a player's card ("Invite to next") and goes when they are added to any session,
/// when it is taken back, or when they are taken off the longlist.
///
/// For the GM and AGMs only: none of this is ever sent to a scout.
/// </summary>
public static class TryoutInvites
{
    private sealed class Person
    {
        public long SessionId { get; set; }
        public long Seat { get; set; }
        public string? RscId { get; set; }
        public string PlayerName { get; set; } = "";
    }

    private sealed class Card
    {
        public long EntryId { get; set; }
        public string? RscId { get; set; }
        public string PlayerName { get; set; } = "";
        public double? Mmr { get; set; }
        public string? Tier { get; set; }
        public string? ContractStatus { get; set; }
    }

    private sealed class Invite
    {
        public string? RscId { get; set; }
        public string PlayerName { get; set; } = "";
        public string InvitedAt { get; set; } = "";
        public string? InvitedByName { get; set; }
    }

    private static string? Id(string? rscId) => string.IsNullOrWhiteSpace(rscId) ? null : rscId.Trim();

    private static string Key(string? rscId, string name)
        => Id(rscId) ?? $"name:{name.Trim().ToLowerInvariant()}";

    /// <summary>
    /// Whether two records are the same player, as the DND list tells: the same RSC ID, or,
    /// where either was typed in by hand, the same name.
    /// </summary>
    private static bool Same(string? rscA, string nameA, string? rscB, string nameB)
    {
        var (a, b) = (Id(rscA), Id(rscB));
        if (a is not null && b is not null) return a == b;
        return string.Equals(nameA.Trim(), nameB.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    // That rule is never put to the database to apply: SQLite's lower() only knows A to Z, so
    // "ÉRIC" and "éric" would be one player here and two there. The handful of rows there are
    // is read, and told apart here.

    /// <summary>Whether the player has a longlist card (in sight or, for a DND player, kept out of it).</summary>
    public static bool OnLonglist(SqliteConnection connection, string franchise, string? rscId, string name)
        => connection.Query<(string? RscId, string PlayerName)>(
                "SELECT rsc_id, player_name FROM longlist_entries WHERE franchise_name = @franchise COLLATE NOCASE;", new { franchise })
            .Any(card => Same(card.RscId, card.PlayerName, rscId, name));

    /// <summary>Takes away every invite that is this player's: the same player by the rule
    /// above, or the row their own key would be written to.</summary>
    private static int Remove(SqliteConnection connection, string franchise, string? rscId, string name, SqliteTransaction? tx = null)
    {
        var key = Key(rscId, name);
        var theirs = connection.Query<(string PlayerKey, string? RscId, string PlayerName)>(
                "SELECT player_key, rsc_id, player_name FROM server_tryout_invites WHERE franchise_name = @franchise;", new { franchise }, tx)
            .Where(row => row.PlayerKey == key || Same(row.RscId, row.PlayerName, rscId, name))
            .Select(row => row.PlayerKey).ToList();
        foreach (var playerKey in theirs)
            connection.Execute(
                "DELETE FROM server_tryout_invites WHERE franchise_name = @franchise AND player_key = @playerKey;",
                new { franchise, playerKey }, tx);
        return theirs.Count;
    }

    /// <summary>Marks a player invited to the next tryout. Invited again, they move to the top.</summary>
    public static void Add(SqliteConnection connection, string franchise, string? rscId, string name, long? fromSession,
        string by, string? byName)
    {
        rscId = Id(rscId);
        name = name.Trim();
        using var tx = connection.BeginTransaction();
        // One row a player, whichever way they were named before.
        Remove(connection, franchise, rscId, name, tx);
        connection.Execute(
            """
            INSERT INTO server_tryout_invites (franchise_name, player_key, rsc_id, player_name, from_session_id,
                                               invited_by, invited_by_name, invited_at)
            VALUES (@franchise, @key, @rscId, @name, @fromSession, @by, @byName, @now);
            """,
            new { franchise, key = Key(rscId, name), rscId, name, fromSession, by, byName, now = DateTime.UtcNow.ToString("O") }, tx);
        tx.Commit();
    }

    /// <summary>Takes a player's invite away, if they have one.</summary>
    /// <returns>False when they were not invited.</returns>
    public static bool Clear(SqliteConnection connection, string franchise, string? rscId, string name)
        => Remove(connection, franchise, Id(rscId), name.Trim()) > 0;

    /// <summary>
    /// A player just added to a session (the hub's tryout.addPlayer, with what it was asked):
    /// they are at a tryout now, so they are no longer waiting for the next one.
    /// </summary>
    public static void Added(SqliteConnection connection, string franchise, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("name", out var named) || named.ValueKind != JsonValueKind.String)
            return;
        var name = (named.GetString() ?? "").Trim();
        if (name.Length == 0) return;
        // Linked to the pool as the hub links them: the id it was given, or the one player of that name.
        var rscId = args.TryGetProperty("rscId", out var r) && r.ValueKind == JsonValueKind.String ? Id(r.GetString()) : null;
        Clear(connection, franchise, rscId ?? Dnd.PoolId(connection, name), name);
    }

    /// <summary>Everyone invited, newest first.</summary>
    private static List<Invite> Invited(SqliteConnection connection, string franchise)
        => connection.Query<Invite>(
            """
            SELECT rsc_id AS RscId, player_name AS PlayerName, invited_at AS InvitedAt, invited_by_name AS InvitedByName
            FROM server_tryout_invites WHERE franchise_name = @franchise
            ORDER BY invited_at DESC, rowid DESC;
            """, new { franchise }).ToList();

    /// <summary>
    /// Adds to what Tryouts is sent: "longlist", the people who can be added to the open
    /// session from the longlist (see <see cref="Longlist"/>), and on each player in the
    /// session whether they are invited to the next one.
    /// </summary>
    public static void Annotate(SqliteConnection connection, string franchise, long sessionId, JsonObject reply, JsonArray participants)
    {
        var invited = Invited(connection, franchise);
        var here = connection.Query<Person>(
            "SELECT session_id AS SessionId, seat AS Seat, rsc_id AS RscId, player_name AS PlayerName FROM tryout_participants WHERE session_id = @sessionId;",
            new { sessionId }).ToList();
        var bySeat = here.GroupBy(p => p.Seat).ToDictionary(g => g.Key, g => g.First());

        foreach (var node in participants)
        {
            if (node is not JsonObject p || p["seat"]?.GetValue<long>() is not { } seat) continue;
            p["invited"] = bySeat.TryGetValue(seat, out var who)
                && invited.Any(i => Same(i.RscId, i.PlayerName, who.RscId, who.PlayerName));
        }
        reply["longlist"] = Longlist(connection, franchise, sessionId, invited, here);
    }

    /// <summary>
    /// The longlist as Tryouts lists it: nobody who is in the open session already, nobody DND.
    /// Invited players first, the newest invite at the top; then everyone else by name.
    /// </summary>
    private static JsonArray Longlist(SqliteConnection connection, string franchise, long sessionId, List<Invite> invited, List<Person> here)
    {
        var cards = connection.Query<Card>(
            $"""
            SELECT le.entry_id AS EntryId, le.rsc_id AS RscId, le.player_name AS PlayerName,
                   pp.current_mmr AS Mmr, t.name AS Tier, pp.contract_status AS ContractStatus
            FROM longlist_entries le
            LEFT JOIN player_pool pp ON pp.rsc_id = le.rsc_id
            LEFT JOIN tiers t ON t.tier_id = pp.tier_id
            WHERE le.franchise_name = @franchise COLLATE NOCASE AND NOT {Dnd.OnList}
            ORDER BY le.player_name COLLATE NOCASE, le.entry_id;
            """, new { franchise }).ToList();
        var been = Attended(connection, franchise, sessionId);

        var rows = new List<(int Order, JsonObject Row)>();
        foreach (var card in cards)
        {
            if (here.Any(p => Same(p.RscId, p.PlayerName, card.RscId, card.PlayerName))) continue;
            var at = invited.FindIndex(i => Same(i.RscId, i.PlayerName, card.RscId, card.PlayerName));
            rows.Add((at < 0 ? int.MaxValue : at, new JsonObject
            {
                ["entryId"] = card.EntryId,
                ["rscId"] = card.RscId,
                ["playerName"] = card.PlayerName,
                ["mmr"] = card.Mmr,
                ["tier"] = card.Tier,
                ["contractStatus"] = card.ContractStatus,
                ["tryouts"] = been.Count(session => session.Any(p => Same(p.RscId, p.PlayerName, card.RscId, card.PlayerName))),
                ["invited"] = at >= 0,
                ["invitedAt"] = at < 0 ? null : invited[at].InvitedAt,
                ["invitedByName"] = at < 0 ? null : invited[at].InvitedByName,
            }));
        }
        // A stable sort: the invited in the order of their invites, the rest as read (by name).
        return new JsonArray(rows.OrderBy(r => r.Order).Select(r => (JsonNode)r.Row).ToArray());
    }

    /// <summary>
    /// Who has been to each of the franchise's other tryouts: one list a session.
    ///
    /// Been to a tryout is having played a game with a score there, so someone added who never
    /// showed up is not counted, and nor is someone left out all night. A session with no score
    /// at all (run without typing them in) counts everyone on it, unless the Scheduler has it
    /// on a day still to come. The open session is left out: its players are not listed.
    ///
    /// With no session open (<paramref name="over"/>), as for the longlist's cards, a session with
    /// no score counts only once its day on the Scheduler has gone by: otherwise inviting someone
    /// to today's tryout, or seating them in one with no day yet, would count before they played.
    /// </summary>
    private static List<List<Person>> Attended(SqliteConnection connection, string franchise, long openSession, bool over = false)
    {
        var people = connection.Query<Person>(
            """
            SELECT tp.session_id AS SessionId, tp.seat AS Seat, tp.rsc_id AS RscId, tp.player_name AS PlayerName
            FROM tryout_participants tp JOIN tryout_sessions ts ON ts.session_id = tp.session_id
            WHERE ts.franchise_name = @franchise COLLATE NOCASE AND tp.session_id <> @openSession;
            """, new { franchise, openSession }).ToList();
        var scored = connection.Query<(long SessionId, string Blue, string Orange)>(
            """
            SELECT r.session_id, r.blue_seats, r.orange_seats
            FROM tryout_rotations r JOIN tryout_sessions ts ON ts.session_id = r.session_id
            WHERE ts.franchise_name = @franchise COLLATE NOCASE AND r.session_id <> @openSession
              AND (r.blue_wins IS NOT NULL OR r.orange_wins IS NOT NULL);
            """, new { franchise, openSession }).ToList();

        var played = new Dictionary<long, HashSet<long>>();
        foreach (var (session, blue, orange) in scored)
        {
            if (!played.TryGetValue(session, out var seats)) played[session] = seats = [];
            foreach (var side in new[] { blue, orange })
            {
                try { foreach (var seat in JsonSerializer.Deserialize<long[]>(side) ?? []) seats.Add(seat); }
                catch (JsonException) { /* a lineup that cannot be read counts nobody */ }
            }
        }

        var times = Schedule.SessionTimes(connection, franchise);
        var today = Schedule.TodayEastern();
        var sessions = new List<List<Person>>();
        foreach (var session in people.GroupBy(p => p.SessionId))
        {
            if (played.TryGetValue(session.Key, out var seats))
                sessions.Add(session.Where(p => seats.Contains(p.Seat)).ToList());
            else if (over
                ? times.TryGetValue(session.Key, out var day) && string.CompareOrdinal(day.Date, today) < 0
                : !(times.TryGetValue(session.Key, out var when) && string.CompareOrdinal(when.Date, today) > 0))
                sessions.Add(session.ToList());
        }
        return sessions;
    }

    /// <summary>
    /// Each longlist card in a hub reply (its "entries", or "state.entries") is given "tryouts":
    /// how many of the franchise's tryouts the player has been to, counted as the Tryouts page
    /// counts them (see <see cref="Attended"/>), with no session left out.
    /// </summary>
    public static object? OnLonglistReply(SqliteConnection connection, string franchise, object? result, JsonSerializerOptions json)
    {
        var reply = result as JsonObject ?? JsonSerializer.SerializeToNode(result, json) as JsonObject;
        if (reply is null) return result;
        var holder = reply["state"] as JsonObject ?? reply;
        if (holder["entries"] is not JsonArray cards) return result;

        var been = Attended(connection, franchise, openSession: -1, over: true);
        foreach (var card in cards.OfType<JsonObject>())
        {
            var rscId = card["rscId"] is JsonValue r && r.TryGetValue<string>(out var id) ? id : null;
            var name = card["playerName"] is JsonValue n && n.TryGetValue<string>(out var typed) ? typed : "";
            card["tryouts"] = been.Count(session => session.Any(p => Same(p.RscId, p.PlayerName, rscId, name)));
        }
        return reply;
    }

    /// <summary>One tryout still to come, as a player's profile lists it.</summary>
    public sealed record Coming(long SessionId, string Name, string? Tier, string Date, string? Start, bool In);

    /// <summary>
    /// The franchise's tryouts still to come (on the Scheduler for today or later), soonest
    /// first, and whether this player is in each already. A session with no day is not listed:
    /// nobody can be invited to a tryout that has no date. The player is told as Tryouts tells
    /// them: by RSC ID, or by name on a seat linked to nobody.
    /// </summary>
    public static IReadOnlyList<Coming> Upcoming(SqliteConnection connection, string franchise, string? rscId, string name)
    {
        var times = Schedule.SessionTimes(connection, franchise);
        var today = Schedule.TodayEastern();
        var who = (name ?? "").Trim();
        // A card with no RSC ID is looked up by name, as adding them does: the seat it made is linked.
        var id = !string.IsNullOrWhiteSpace(rscId) ? rscId.Trim() : who.Length == 0 ? null : Dnd.PoolId(connection, who);
        var sessions = connection.Query<(long SessionId, string Name, string? Tier)>(
            "SELECT session_id, name, tier FROM tryout_sessions WHERE franchise_name = @franchise COLLATE NOCASE;", new { franchise });
        var list = new List<Coming>();
        foreach (var s in sessions)
        {
            if (!times.TryGetValue(s.SessionId, out var when) || string.CompareOrdinal(when.Date, today) < 0) continue;
            var here = connection.Query<(string? RscId, string PlayerName)>(
                "SELECT rsc_id, player_name FROM tryout_participants WHERE session_id = @SessionId;", new { s.SessionId });
            var isIn = here.Any(p =>
            {
                var theirs = string.IsNullOrWhiteSpace(p.RscId) ? null : p.RscId.Trim();
                return (id is not null && theirs == id)
                    || theirs is null && string.Equals(p.PlayerName.Trim(), who, StringComparison.OrdinalIgnoreCase);
            });
            list.Add(new Coming(s.SessionId, s.Name, s.Tier, when.Date, when.Start, isIn));
        }
        return list.OrderBy(c => c.Date, StringComparer.Ordinal).ThenBy(c => c.Start ?? "", StringComparer.Ordinal).ThenBy(c => c.SessionId).ToList();
    }
}
