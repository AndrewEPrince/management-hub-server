using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// Tryouts, the server's way: people can be left out for now or always in, and the games are
/// dealt by <see cref="TryoutDeal"/>. The hub's Tryouts requests still do the rest (sessions,
/// players, scores, notes); this deals the games again after each one that changes who plays
/// or how they have done, and adds who is left out and who is always in to what the page is sent.
/// </summary>
public static class Tryouts
{
    /// <summary>Requests after which the games still to come are dealt again.</summary>
    public static bool Redeals(string method)
        => method is "tryout.addPlayer" or "tryout.removePlayer" or "tryout.setResult";

    /// <summary>At most this many players can be always in: two share a game on opposite teams,
    /// and the last game puts both with the player they won most with.</summary>
    public const int MaxAlwaysIn = 2;

    // One Tryouts change at a time. Two lobbies are often scored a moment apart, and dealing the
    // games again reads the schedule and then writes it: without this, one score could be
    // written over by the other request's deal.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Holds every other Tryouts change back until this one (the hub's part and the
    /// dealing after it) is done. Reading Tryouts needs no turn.</summary>
    public static async Task<IDisposable?> TurnFor(string method)
    {
        if (!method.StartsWith("tryout.", StringComparison.Ordinal) || method is "tryout.get" or "tryout.search") return null;
        await Gate.WaitAsync();
        return new Release();
    }

    private sealed class Release : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) Gate.Release(); }
    }

    public static (HashSet<long> LeftOut, HashSet<long> AlwaysIn) Flags(SqliteConnection connection, long sessionId)
    {
        var rows = connection.Query<(long Seat, long LeftOut, long AlwaysIn)>(
            "SELECT seat, left_out, always_in FROM server_tryout_seats WHERE session_id = @sessionId;", new { sessionId }).ToList();
        return (rows.Where(r => r.LeftOut != 0).Select(r => r.Seat).ToHashSet(),
                rows.Where(r => r.AlwaysIn != 0).Select(r => r.Seat).ToHashSet());
    }

    public static void SetLeftOut(SqliteConnection connection, long sessionId, long seat, bool leftOut)
    {
        Seated(connection, sessionId, seat);
        connection.Execute(
            """
            INSERT INTO server_tryout_seats (session_id, seat, left_out) VALUES (@sessionId, @seat, @on)
            ON CONFLICT (session_id, seat) DO UPDATE SET left_out = excluded.left_out;
            """, new { sessionId, seat, on = leftOut ? 1 : 0 });
        Redeal(connection, sessionId);
    }

    public static void SetAlwaysIn(SqliteConnection connection, long sessionId, long seat, bool alwaysIn)
    {
        Seated(connection, sessionId, seat);
        if (alwaysIn)
        {
            var others = Flags(connection, sessionId).AlwaysIn.Count(s => s != seat);
            if (others >= MaxAlwaysIn)
                throw new InvalidOperationException($"{MaxAlwaysIn} players at most can be always in. Take someone else off it first.");
        }
        connection.Execute(
            """
            INSERT INTO server_tryout_seats (session_id, seat, always_in) VALUES (@sessionId, @seat, @on)
            ON CONFLICT (session_id, seat) DO UPDATE SET always_in = excluded.always_in;
            """, new { sessionId, seat, on = alwaysIn ? 1 : 0 });
        Redeal(connection, sessionId);
    }

    private static void Seated(SqliteConnection connection, long sessionId, long seat)
    {
        if (connection.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM tryout_participants WHERE session_id = @sessionId AND seat = @seat;", new { sessionId, seat }) == 0)
            throw new InvalidOperationException("That player is no longer in this tryout.");
    }

    /// <summary>Whether this player is in a game with a score. Those games keep them, so they
    /// can be left out but not removed.</summary>
    public static bool HasPlayed(SqliteConnection connection, long sessionId, long seat)
        => TryoutRepository.Rotations(connection, sessionId)
            .Any(r => r.Played && (r.Blue.Contains((int)seat) || r.Orange.Contains((int)seat)));

    /// <summary>
    /// Whether the player the hub's tryout.addPlayer is asked to add is in the session already,
    /// and under what name. A page left open lists people from before another device added
    /// them, and the hub would seat them a second time, in the same games as themselves.
    ///
    /// Told narrowly: the same RSC ID, or, for a name that links to nobody in the pool, the
    /// same name on a seat that is not linked either. Two pool players who share a name are
    /// two people, and both can be added.
    /// </summary>
    public static string? AlreadyIn(SqliteConnection connection, long sessionId, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("name", out var named) || named.ValueKind != JsonValueKind.String)
            return null;
        var name = (named.GetString() ?? "").Trim();
        if (name.Length == 0) return null;
        // Linked to the pool as the hub links them: the id it was given, or the one player of that name.
        var rscId = args.TryGetProperty("rscId", out var r) && r.ValueKind == JsonValueKind.String
            ? (string.IsNullOrWhiteSpace(r.GetString()) ? null : r.GetString()!.Trim())
            : Dnd.PoolId(connection, name);
        var here = connection.Query<(string? RscId, string PlayerName)>(
            "SELECT rsc_id, player_name FROM tryout_participants WHERE session_id = @sessionId ORDER BY seat;", new { sessionId });
        foreach (var p in here)
        {
            var theirs = string.IsNullOrWhiteSpace(p.RscId) ? null : p.RscId.Trim();
            if (rscId is not null ? theirs == rscId
                : theirs is null && string.Equals(p.PlayerName.Trim(), name, StringComparison.OrdinalIgnoreCase))
                return p.PlayerName;
        }
        return null;
    }

    /// <summary>A removed player's, or a deleted session's, left out and always in (and a
    /// deleted session's last game).</summary>
    public static void Forget(SqliteConnection connection, long sessionId, long? seat = null)
    {
        if (seat is null)
        {
            connection.Execute("DELETE FROM server_tryout_seats WHERE session_id = @sessionId;", new { sessionId });
            connection.Execute("DELETE FROM server_tryout_final WHERE session_id = @sessionId;", new { sessionId });
            return;
        }
        connection.Execute("DELETE FROM server_tryout_seats WHERE session_id = @sessionId AND seat = @seat;", new { sessionId, seat });

        // A removed player sat out the rounds before they were removed. The next player added
        // takes the same seat number (the hub's), so those sit-outs would count as theirs and
        // put them ahead in the queue to play: they go with the player.
        var benches = connection.Query<(long Round, string Seats)>(
            "SELECT rotation_number, bench_seats FROM tryout_bench WHERE session_id = @sessionId;", new { sessionId }).ToList();
        foreach (var (round, seats) in benches)
        {
            int[] bench;
            try { bench = JsonSerializer.Deserialize<int[]>(seats) ?? []; } catch (JsonException) { continue; }
            if (!bench.Contains((int)seat.Value)) continue;
            connection.Execute(
                "UPDATE tryout_bench SET bench_seats = @bench WHERE session_id = @sessionId AND rotation_number = @round;",
                new { sessionId, round, bench = Seats(bench.Where(s => s != seat.Value)) });
        }
    }

    /// <summary>
    /// Deals every game without a score again, from the people in the tryout now. Games with a
    /// score are never touched.
    /// </summary>
    public static TryoutDealResult Redeal(SqliteConnection connection, long sessionId)
    {
        var (deal, stored) = Plan(connection, sessionId);

        using var tx = connection.BeginTransaction();
        foreach (var plan in deal.Rewrite)
        {
            connection.Execute(
                """
                DELETE FROM tryout_rotations
                WHERE session_id = @sessionId AND rotation_number = @round AND blue_wins IS NULL AND orange_wins IS NULL;
                """, new { sessionId, round = plan.Round }, tx);
            // A game that has a score by now (scored since the plan was made) keeps it: only a
            // game still without one takes the new lineup.
            foreach (var g in plan.Games)
                connection.Execute(
                    """
                    INSERT INTO tryout_rotations (session_id, rotation_number, lobby, blue_seats, orange_seats)
                    VALUES (@sessionId, @round, @lobby, @blue, @orange)
                    ON CONFLICT (session_id, rotation_number, lobby) DO UPDATE
                        SET blue_seats = excluded.blue_seats, orange_seats = excluded.orange_seats
                        WHERE blue_wins IS NULL AND orange_wins IS NULL;
                    """,
                    new { sessionId, round = g.Round, lobby = g.Lobby, blue = Seats(g.Blue), orange = Seats(g.Orange) }, tx);
            connection.Execute(
                "INSERT OR REPLACE INTO tryout_bench (session_id, rotation_number, bench_seats) VALUES (@sessionId, @round, @bench);",
                new { sessionId, round = plan.Round, bench = Seats(plan.Bench) }, tx);
        }

        // Past the tryout's length: games without a score go, and so does the bench of any
        // round left with no game in it.
        connection.Execute(
            """
            DELETE FROM tryout_rotations
            WHERE session_id = @sessionId AND rotation_number > @rounds AND blue_wins IS NULL AND orange_wins IS NULL;
            DELETE FROM tryout_bench
            WHERE session_id = @sessionId AND rotation_number > @rounds
              AND rotation_number NOT IN (SELECT rotation_number FROM tryout_rotations WHERE session_id = @sessionId);
            """, new { sessionId, rounds = deal.Rounds }, tx);

        connection.Execute(
            deal.FinalRound is null
                ? "DELETE FROM server_tryout_final WHERE session_id = @sessionId;"
                : """
                  INSERT INTO server_tryout_final (session_id, final_round) VALUES (@sessionId, @final)
                  ON CONFLICT (session_id) DO UPDATE SET final_round = excluded.final_round;
                  """,
            new { sessionId, final = deal.FinalRound }, tx);
        tx.Commit();
        return deal;
    }

    private static int? FinalRound(SqliteConnection connection, long sessionId)
        => connection.ExecuteScalar<int?>("SELECT final_round FROM server_tryout_final WHERE session_id = @sessionId;", new { sessionId });

    private static (TryoutDealResult Deal, IReadOnlyList<TryoutGame> Stored) Plan(SqliteConnection connection, long sessionId)
    {
        var seats = connection.Query<long>(
            "SELECT seat FROM tryout_participants WHERE session_id = @sessionId ORDER BY seat;", new { sessionId }).ToList();
        var (leftOut, alwaysIn) = Flags(connection, sessionId);
        var included = seats.Where(s => !leftOut.Contains(s)).Select(s => (int)s).ToList();
        var always = alwaysIn.Select(s => (int)s).ToHashSet();
        var stored = TryoutRepository.Rotations(connection, sessionId)
            .Select(r => new TryoutGame((int)r.RotationNumber, (int)r.Lobby, r.Blue, r.Orange, r.BlueWins, r.OrangeWins))
            .ToList();
        var bench = TryoutRepository.Bench(connection, sessionId);
        return (TryoutDeal.Deal(included, always, stored, bench, FinalRound(connection, sessionId)), stored);
    }

    private static string Seats(IEnumerable<int> seats) => JsonSerializer.Serialize(seats.OrderBy(s => s).ToArray());

    /// <summary>
    /// What Tryouts is sent, with each player's left out and always in, whether they are in a
    /// game with a score (so can no longer be removed), and which round is the last game with
    /// the always-in players. Also the longlist to add people from, and who is invited to the next
    /// tryout (see <see cref="TryoutInvites"/>).
    /// </summary>
    public static object? Annotate(SqliteConnection connection, JsonObject reply, string franchise)
    {
        if (reply["sessionId"]?.GetValue<long>() is not { } sessionId
            || reply["participants"] is not JsonArray participants)
            return reply;

        var (leftOut, alwaysIn) = Flags(connection, sessionId);
        var rotations = TryoutRepository.Rotations(connection, sessionId);
        var played = rotations.Where(r => r.Played).SelectMany(r => r.Blue.Concat(r.Orange)).Select(s => (long)s).ToHashSet();
        foreach (var node in participants)
        {
            if (node is not JsonObject p || p["seat"]?.GetValue<long>() is not { } seat) continue;
            p["leftOut"] = leftOut.Contains(seat);
            p["alwaysIn"] = alwaysIn.Contains(seat);
            p["hasPlayed"] = played.Contains(seat);
        }

        // The last game, as it was last dealt: labelled only while it is still the tryout's last
        // round (a session dealt before this server version has none until it is dealt again).
        var last = rotations.Count == 0 ? 0 : rotations.Max(r => (int)r.RotationNumber);
        reply["finalRound"] = FinalRound(connection, sessionId) is { } final && final == last ? final : null;
        reply["maxAlwaysIn"] = MaxAlwaysIn;
        // The longlist to add people from, and who is invited to the next tryout.
        TryoutInvites.Annotate(connection, franchise, sessionId, reply, participants);
        return reply;
    }
}
