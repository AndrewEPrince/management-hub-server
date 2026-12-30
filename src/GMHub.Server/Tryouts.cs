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
///
/// A game's lineup can also be set by hand (<see cref="Swap"/>): one player changed for another,
/// in a game still to come or in one with a score (when the lineup that played was not the one
/// shown). The games touched are put in server_tryout_fixed, and the dealer keeps them.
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
            connection.Execute("DELETE FROM server_tryout_fixed WHERE session_id = @sessionId;", new { sessionId });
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
        PutBack(connection, sessionId);
        var (deal, stored) = Plan(connection, sessionId);
        // A game is set by hand no longer once someone in it has been left out or removed and it
        // has no score (it is dealt again, like any game they were in), or once it is gone.
        var byHand = stored.Where(g => g.ByHand).Select(g => ((long)g.Round, (long)g.Lobby)).ToHashSet();
        foreach (var mark in ByHand(connection, sessionId).Where(m => !byHand.Contains(m)))
            connection.Execute(
                "DELETE FROM server_tryout_fixed WHERE session_id = @sessionId AND rotation_number = @round AND lobby = @lobby;",
                new { sessionId, round = mark.Round, lobby = mark.Lobby });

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
            DELETE FROM server_tryout_fixed
            WHERE session_id = @sessionId
              AND NOT EXISTS (SELECT 1 FROM tryout_rotations r WHERE r.session_id = server_tryout_fixed.session_id
                              AND r.rotation_number = server_tryout_fixed.rotation_number AND r.lobby = server_tryout_fixed.lobby);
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
        var marks = ByHand(connection, sessionId);
        var here = included.ToHashSet();
        // Set by hand, for the dealer, only while it can stand: it has a score, or everyone in it
        // is still in the tryout.
        var stored = TryoutRepository.Rotations(connection, sessionId)
            .Select(r => new TryoutGame((int)r.RotationNumber, (int)r.Lobby, r.Blue, r.Orange, r.BlueWins, r.OrangeWins,
                ByHand: marks.Contains((r.RotationNumber, r.Lobby)) && (r.Played || r.Blue.Concat(r.Orange).All(here.Contains))))
            .ToList();
        var bench = TryoutRepository.Bench(connection, sessionId);
        return (TryoutDeal.Deal(included, always, stored, bench, FinalRound(connection, sessionId)), stored);
    }

    private static string Seats(IEnumerable<int> seats) => JsonSerializer.Serialize(seats.OrderBy(s => s).ToArray());

    // ---- a lineup set by hand ----

    /// <summary>The games whose lineup was set by hand: (round, lobby).</summary>
    public static HashSet<(long Round, long Lobby)> ByHand(SqliteConnection connection, long sessionId)
        => connection.Query<(long Round, long Lobby)>(
            "SELECT rotation_number, lobby FROM server_tryout_fixed WHERE session_id = @sessionId;", new { sessionId }).ToHashSet();

    /// <summary>What a lineup changed by hand is refused with. The page shows it as it is.</summary>
    public const string LineupMoved = "That lineup has changed since this page was drawn. Look again.";

    /// <summary>
    /// Changes one player of a game for another, by hand: <paramref name="seat"/>, who is in
    /// <paramref name="lobby"/> of the round, and <paramref name="with"/>, who is anyone else in
    /// the tryout. Someone playing that round (the other team of the same game, or another
    /// lobby) changes places with them; someone sitting it out goes in, and the first sits.
    /// Always one for one, so no team changes size and nobody is in a round twice.
    ///
    /// Every game touched is from then on set by hand: kept as it stands, and never dealt again
    /// (see <see cref="TryoutDeal"/>). So is every other game of the round that has no score,
    /// when a game without one was touched: the round is then the GM's, and someone moved to
    /// the bench is not dealt into the lobby beside it. A game with a score keeps its score, and
    /// each player's record follows the lineup. The rounds still to come are dealt again around
    /// it, as after a score.
    ///
    /// Refused: a player who is not in the tryout, two on the same team, and a left-out player
    /// going into a game without a score (they are not in the games still to come).
    /// </summary>
    public static void Swap(SqliteConnection connection, long sessionId, long round, long lobby, long seat, long with)
    {
        if (seat == with) throw new InvalidOperationException("Pick someone else to change them for.");
        Seated(connection, sessionId, seat);
        Seated(connection, sessionId, with);

        var games = TryoutRepository.Rotations(connection, sessionId).Where(r => r.RotationNumber == round).ToList();
        var from = games.FirstOrDefault(g => g.Lobby == lobby);
        if (from is null || !(from.Blue.Contains((int)seat) || from.Orange.Contains((int)seat)))
            throw new InvalidOperationException(LineupMoved);
        var to = games.FirstOrDefault(g => g.Blue.Contains((int)with) || g.Orange.Contains((int)with));
        if (ReferenceEquals(from, to) && from.Blue.Contains((int)seat) == from.Blue.Contains((int)with))
            throw new InvalidOperationException("They are on the same team already.");

        // Into a game still to come: not someone who is left out of those.
        var leftOut = Flags(connection, sessionId).LeftOut;
        if (!from.Played && leftOut.Contains(with))
            throw new InvalidOperationException("They are left out. Bring them back first.");
        if (to is { Played: false } && leftOut.Contains(seat))
            throw new InvalidOperationException("They are left out. Bring them back first.");

        int[] Changed(IReadOnlyList<int> side) => [.. side.Select(s => s == seat ? (int)with : s == with ? (int)seat : s)];
        var touched = to is null || ReferenceEquals(from, to) ? [from] : new[] { from, to };
        // The round as it will stand: nobody in it twice, whatever was stored before.
        var after = games.Select(g => touched.Contains(g) ? (g, Blue: Changed(g.Blue), Orange: Changed(g.Orange)) : (g, Blue: [.. g.Blue], Orange: [.. g.Orange])).ToList();
        var everyone = after.SelectMany(x => x.Blue.Concat(x.Orange)).ToList();
        if (everyone.Count != everyone.Distinct().Count()) throw new InvalidOperationException(LineupMoved);

        var wholeRound = touched.Any(g => !g.Played);
        using (var tx = connection.BeginTransaction())
        {
            foreach (var (game, blue, orange) in after)
            {
                var changed = touched.Contains(game);
                if (!changed && !(wholeRound && !game.Played)) continue;
                if (changed)
                    connection.Execute(
                        """
                        UPDATE tryout_rotations SET blue_seats = @blue, orange_seats = @orange
                        WHERE session_id = @sessionId AND rotation_number = @round AND lobby = @lobby;
                        """, new { sessionId, round, lobby = game.Lobby, blue = Seats(blue), orange = Seats(orange) }, tx);
                connection.Execute(
                    """
                    INSERT INTO server_tryout_fixed (session_id, rotation_number, lobby, blue_seats, orange_seats)
                    VALUES (@sessionId, @round, @lobby, @blue, @orange)
                    ON CONFLICT (session_id, rotation_number, lobby) DO UPDATE
                        SET blue_seats = excluded.blue_seats, orange_seats = excluded.orange_seats;
                    """, new { sessionId, round, lobby = game.Lobby, blue = Seats(blue), orange = Seats(orange) }, tx);
            }
            // In from the bench: the one they replaced sits that round in their place.
            if (to is null)
            {
                var bench = TryoutRepository.Bench(connection, sessionId).TryGetValue((int)round, out var sat) ? sat : [];
                connection.Execute(
                    "INSERT OR REPLACE INTO tryout_bench (session_id, rotation_number, bench_seats) VALUES (@sessionId, @round, @bench);",
                    new { sessionId, round, bench = Seats(bench.Where(s => s != with).Append((int)seat).Distinct()) }, tx);
            }
            tx.Commit();
        }
        Redeal(connection, sessionId);
    }

    /// <summary>
    /// Puts the games set by hand back as they were set, where they have no score and are no
    /// longer that lineup. The hub's own "add a player" and "remove" deal every round after the
    /// last score again, the hub's way, before the server's deal: without this the mark would be
    /// left on whatever the hub dealt there. Any other game without a score that the hub dealt
    /// into such a round with one of the same players goes (nobody is in a round twice).
    /// Called before every deal; when nothing was dealt over, it changes nothing.
    /// </summary>
    private static void PutBack(SqliteConnection connection, long sessionId)
    {
        var set = connection.Query<(long Round, long Lobby, string Blue, string Orange)>(
            "SELECT rotation_number, lobby, blue_seats, orange_seats FROM server_tryout_fixed WHERE session_id = @sessionId;",
            new { sessionId }).ToList();
        if (set.Count == 0) return;
        var stored = connection.Query<(long Round, long Lobby, string Blue, string Orange, long? BlueWins, long? OrangeWins)>(
            "SELECT rotation_number, lobby, blue_seats, orange_seats, blue_wins, orange_wins FROM tryout_rotations WHERE session_id = @sessionId;",
            new { sessionId }).ToDictionary(r => (r.Round, r.Lobby));
        var lost = set.Where(m => !stored.TryGetValue((m.Round, m.Lobby), out var now)
            || (now.BlueWins is null && now.OrangeWins is null && (now.Blue != m.Blue || now.Orange != m.Orange))).ToList();
        if (lost.Count == 0) return;

        static int[] Read(string seats) { try { return JsonSerializer.Deserialize<int[]>(seats) ?? []; } catch (JsonException) { return []; } }
        using var tx = connection.BeginTransaction();
        foreach (var round in lost.GroupBy(m => m.Round))
        {
            foreach (var m in round)
                connection.Execute(
                    """
                    INSERT INTO tryout_rotations (session_id, rotation_number, lobby, blue_seats, orange_seats)
                    VALUES (@sessionId, @round, @lobby, @blue, @orange)
                    ON CONFLICT (session_id, rotation_number, lobby) DO UPDATE
                        SET blue_seats = excluded.blue_seats, orange_seats = excluded.orange_seats
                        WHERE blue_wins IS NULL AND orange_wins IS NULL;
                    """, new { sessionId, round = m.Round, lobby = m.Lobby, blue = m.Blue, orange = m.Orange }, tx);

            // What the hub dealt beside them in that round, unaware of them.
            var theirs = set.Where(m => m.Round == round.Key).ToList();
            var playing = theirs.SelectMany(m => Read(m.Blue).Concat(Read(m.Orange))).ToHashSet();
            foreach (var other in stored.Values.Where(r => r.Round == round.Key && r.BlueWins is null && r.OrangeWins is null
                         && !theirs.Any(m => m.Lobby == r.Lobby)
                         && Read(r.Blue).Concat(Read(r.Orange)).Any(playing.Contains)))
                connection.Execute(
                    "DELETE FROM tryout_rotations WHERE session_id = @sessionId AND rotation_number = @round AND lobby = @lobby AND blue_wins IS NULL AND orange_wins IS NULL;",
                    new { sessionId, round = other.Round, lobby = other.Lobby }, tx);
        }
        tx.Commit();
    }

    /// <summary>
    /// "Deal again": hands a round back to the server. Its games without a score are no longer
    /// set by hand, so they are dealt like any other (a game with a score stays as it is, and
    /// keeps its mark: its lineup was corrected by hand).
    /// </summary>
    public static void DealAgain(SqliteConnection connection, long sessionId, long round)
    {
        connection.Execute(
            """
            DELETE FROM server_tryout_fixed
            WHERE session_id = @sessionId AND rotation_number = @round
              AND EXISTS (SELECT 1 FROM tryout_rotations r WHERE r.session_id = server_tryout_fixed.session_id
                          AND r.rotation_number = server_tryout_fixed.rotation_number AND r.lobby = server_tryout_fixed.lobby
                          AND r.blue_wins IS NULL AND r.orange_wins IS NULL);
            """, new { sessionId, round });
        Redeal(connection, sessionId);
    }

    /// <summary>
    /// What Tryouts is sent, with each player's left out and always in, whether they are in a
    /// game with a score (so can no longer be removed), which games were set by hand, and which
    /// round is the last game with the always-in players. Also the longlist to add people from, and who is invited to the next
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
        // Which games were set by hand (the page marks them, and offers to deal the round again).
        var byHand = ByHand(connection, sessionId);
        if (byHand.Count > 0 && reply["rotations"] is JsonArray games)
            foreach (var node in games)
                if (node is JsonObject game && game["rotationNumber"]?.GetValue<long>() is { } number && game["lobby"]?.GetValue<long>() is { } lobby
                    && byHand.Contains((number, lobby)))
                    game["byHand"] = true;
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
