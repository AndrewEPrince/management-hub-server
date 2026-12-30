using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using GMHub.App.Bridge;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// What /api/rpc does with one of an elevated scout's requests before the hub is asked: turn it
/// away, or hand on the question the hub is to be asked (which may not be word for word the one
/// that arrived), and for a few requests the server's own answer in place of the hub's.
/// </summary>
/// <param name="Refused">Why they are turned away, or null when they are not.</param>
/// <param name="Args">What the hub is asked. Everything that was checked is written back into it,
/// so the hub can never read a request differently from the way it was checked.</param>
/// <param name="Answer">The server's own answer, for the requests the hub would answer from
/// every tier at once (its searches stop at the best few players by MMR, whatever tier they are
/// in, so players of their tiers would be cut off by better ones of other tiers).</param>
public sealed record ElevatedAsk(string? Refused, JsonElement Args, Func<WebMessageRouter, Task<object?>>? Answer = null);

/// <summary>
/// The hub's tab requests, as an elevated scout is answered them (see <see cref="Elevated"/>).
///
/// The hub's own handlers know nothing of the role: they answer for every tier and send every
/// MMR. So each request is dealt with twice here, both by name and both refusing what they do
/// not know:
///
/// <see cref="Check"/>, before the hub is asked: whatever the request names (a tier, a tryout
/// session, a shortlist entry, a longlist card, a player) must be of a tier they hold.
///
/// <see cref="Filter"/>, on the reply just before it is sent: rows of other tiers are taken out,
/// and each player's tier is said the way <see cref="Elevated.PlayerTier"/> says it.
///
/// Those two are the same all year. One more thing is done only while MMR is hidden from them
/// (<see cref="Elevated.HidesMmr"/>: while the Off season box is checked): lists the hub sorts
/// by MMR are put in name order, and every MMR-derived value is blanked wherever it is (see
/// <see cref="Scrub"/>). In season nothing of that is done: what is left of a reply after the
/// tiers they do not hold are taken out is word for word what an AGM is sent, MMR, caps, keeper
/// and count rounds and the hub's own order included. Nothing here says whether a team fits
/// under its cap, in either state.
///
/// Two kinds of thing are shown to them. A tryout session or a Team Builder shortlist of a tier
/// they hold is shown whole: everyone in it, whatever tier that player is in themselves, even a
/// name typed in by hand. (In a tryout, someone who is a player of a tier they do not hold is
/// shown by name only, and is not theirs to add or to take anywhere outside the session.)
/// Everywhere else a player is shown only when the player's own tier is
/// one they hold.
/// </summary>
public static class ElevatedHub
{
    /// <summary>What they are told when the thing they asked about is not of a tier they hold.
    /// The same words whether it is another tier's or does not exist.</summary>
    public const string NotTheirs = "That is not in a tier you have been given.";

    /// <summary>What <see cref="Check"/> refuses a request with when it gives the same name
    /// twice. /api/rpc answers it as a bad request (400), not as something that is not theirs.</summary>
    public const string Malformed = "That request gives the same name twice.";

    /// <summary>
    /// Every request this class both checks and filters: the ones <see cref="Elevated.ReadyMethods"/>
    /// lets through. A name must be handled by name in <see cref="Check"/> and in
    /// <see cref="Filter"/> as well; one that is only listed here is refused by both.
    /// </summary>
    public static readonly IReadOnlySet<string> Answered = new HashSet<string>
    {
        "players.table", "players.profile", "players.list", "scouting.get", "longlist.history",
        "longlist.get", "longlist.add", "longlist.remove", "longlist.setDesignation", "longlist.setPriority",
        "longlist.setRound", "longlist.setRating", "longlist.setNote", "longlist.toShortlist",
        "tryout.search", "tryout.get", "tryout.createSession", "tryout.renameSession", "tryout.deleteSession",
        "tryout.addPlayer", "tryout.removePlayer", "tryout.setNote", "tryout.setVerdict", "tryout.setRound",
        "tryout.setResult", "tryout.toLonglist", "tryout.toShortlist", "tryout.setLeftOut", "tryout.setAlwaysIn",
        "tryout.inviteNext", "tryout.uninvite", "tryout.swap", "tryout.dealAgain",
        "draft.board", "invites.get", "invites.setFlag",
        "roster.get", "roster.place", "roster.unplace",
        "shortlist.get", "shortlist.search", "shortlist.add", "shortlist.remove", "shortlist.place",
        "shortlist.unplace", "shortlist.reorder", "shortlist.setNotes", "plan.set",
    };

    /// <summary>Replies that say only how a change went (ok, a new id, a name): nothing in them
    /// to take out but what <see cref="Scrub"/> takes out of everything while MMR is hidden.</summary>
    private static readonly IReadOnlySet<string> PlainReplies = new HashSet<string>
    {
        "longlist.history",
        "tryout.createSession", "tryout.renameSession", "tryout.deleteSession", "tryout.addPlayer",
        "tryout.removePlayer", "tryout.setNote", "tryout.setVerdict", "tryout.setRound", "tryout.setResult",
        "tryout.toLonglist", "tryout.toShortlist", "tryout.setLeftOut", "tryout.setAlwaysIn",
        "tryout.inviteNext", "tryout.uninvite", "tryout.search", "tryout.swap", "tryout.dealAgain",
        "invites.setFlag",
        "roster.place", "roster.unplace", "shortlist.add", "shortlist.remove",
        "shortlist.place", "shortlist.unplace", "shortlist.reorder", "shortlist.setNotes", "plan.set",
    };

    // ---- what they hold ----

    /// <summary>One elevated scout's tiers and how players fall into them, read once a request.</summary>
    private sealed class Holding
    {
        private readonly SqliteConnection _connection;
        private IReadOnlyDictionary<string, long>? _players;
        private Dictionary<long, (string Name, long Rank)>? _tiers;
        private HashSet<long>? _sessions;

        public Holding(SqliteConnection connection, Member member)
        {
            _connection = connection;
            Tiers = Elevated.TiersOf(connection, member);
            Held = Tiers.Select(t => t.Id).ToHashSet();
            Franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
            HidesMmr = Elevated.HidesMmr(connection);
        }

        public IReadOnlyList<TierChoice> Tiers { get; }
        public HashSet<long> Held { get; }
        public string Franchise { get; }

        /// <summary>Whether they are sent no MMR just now (see <see cref="Elevated.HidesMmr"/>).</summary>
        public bool HidesMmr { get; }

        /// <summary>The tier a player is in for them (see <see cref="Elevated.PlayerTier"/>), or none.</summary>
        public long? TierOf(string? rscId)
        {
            if (string.IsNullOrWhiteSpace(rscId)) return null;
            _players ??= Elevated.PlayerTiers(_connection);
            return _players.TryGetValue(rscId.Trim(), out var tier) ? tier : null;
        }

        public bool Player(string? rscId) => TierOf(rscId) is { } tier && Held.Contains(tier);

        public string? TierName(long? tierId) => tierId is { } id && AllTiers.TryGetValue(id, out var tier) ? tier.Name : null;
        public long? TierRank(long? tierId) => tierId is { } id && AllTiers.TryGetValue(id, out var tier) ? tier.Rank : null;

        private Dictionary<long, (string Name, long Rank)> AllTiers
            => _tiers ??= _connection.Query<(long Id, string Name, long Rank)>("SELECT tier_id, name, rank_order FROM tiers;")
                .ToDictionary(t => t.Id, t => (t.Name, t.Rank));

        /// <summary>The franchise's tryout sessions of a tier they hold, newest first as Tryouts
        /// lists them. A session with no tier is nobody's here.</summary>
        public IReadOnlyList<long> SessionsInOrder()
            => _connection.Query<(long SessionId, long? TierId)>(
                    """
                    SELECT session_id, tier_id FROM tryout_sessions
                    WHERE franchise_name = @Franchise COLLATE NOCASE
                    ORDER BY created_at DESC, session_id DESC;
                    """, new { Franchise })
                .Where(s => s.TierId is { } tier && Held.Contains(tier)).Select(s => s.SessionId).ToList();

        public bool Session(long sessionId) => (_sessions ??= SessionsInOrder().ToHashSet()).Contains(sessionId);

        /// <summary>Whether a Team Builder shortlist entry is on the shortlist of a tier they hold.</summary>
        public bool ShortlistEntry(long entryId)
            => _connection.ExecuteScalar<long?>(
                "SELECT tier_id FROM shortlist_entries WHERE entry_id = @entryId AND franchise_name = @Franchise COLLATE NOCASE;",
                new { entryId, Franchise }) is { } tier && Held.Contains(tier);
    }

    // ---- before the hub is asked ----

    /// <summary>
    /// Checks one of an elevated scout's tab requests against the tiers they hold. A request
    /// this does not know by name is refused.
    /// </summary>
    public static ElevatedAsk Check(SqliteConnection connection, Member member, string method, JsonElement asked)
    {
        // Always an object, and always the one that was checked: the hub reads a missing or
        // oddly typed value its own way (a tier given as text is "no tier given", and the board
        // then opens on the franchise's first), so what is checked here is written back.
        //
        // A request that gives one name twice cannot be read one way (the check would go by
        // one value and the hub by the other), so it is turned away before anything reads it.
        if (asked.ValueKind == JsonValueKind.Object)
        {
            var named = new HashSet<string>(StringComparer.Ordinal);
            foreach (var given in asked.EnumerateObject())
                if (!named.Add(given.Name)) return new(Malformed, default);
        }
        var args = asked.ValueKind == JsonValueKind.Object ? JsonObject.Create(asked)! : new JsonObject();
        var holds = new Holding(connection, member);
        // The server's own answers are made later, once this connection has been closed.
        var database = connection.ConnectionString;

        ElevatedAsk Refuse(string why = NotTheirs) => new(why, default);
        ElevatedAsk Go(Func<WebMessageRouter, Task<object?>>? answer = null) => new(null, JsonSerializer.SerializeToElement(args), answer);
        string? Text(string name) => args[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        long? Number(string name) => args[name] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out var n) ? n : null;
        bool HeldTier(string name = "tierId") => Number(name) is { } tier && holds.Held.Contains(tier);

        switch (method)
        {
            // Whole pages: nothing is named, and the reply is filtered.
            case "players.table" or "players.list" or "longlist.get" or "roster.get" or "invites.get":
                return Go();

            // A named player.
            case "players.profile" or "scouting.get" or "longlist.history" or "invites.setFlag":
                return holds.Player(Text("rscId")) ? Go() : Refuse();

            case "longlist.add":
            {
                var name = (Text("playerName") ?? "").Trim();
                if (name.Length == 0) return Refuse();
                // The hub links a typed name to the pool when exactly one player has it. The
                // same is done here first, and the player it found is the one the hub is given:
                // a name that is nobody's, or two players', has no tier and is not theirs to add.
                var rscId = Text("rscId") ?? Dnd.PoolId(connection, name);
                if (!holds.Player(rscId)) return Refuse();
                // Only a player the pool has: while tiers go by the Rolling Tier List, an id the
                // list has and the pool does not would otherwise be carded under any name typed.
                if (!InPool(connection, rscId)) return Refuse();
                args["rscId"] = rscId;
                return Go();
            }

            // A longlist card: the card's player.
            case "longlist.remove" or "longlist.setDesignation" or "longlist.setPriority" or "longlist.setRound"
                or "longlist.setRating" or "longlist.setNote" or "longlist.toShortlist":
            {
                if (Number("entryId") is not { } entryId || Dnd.Card(connection, holds.Franchise, entryId) is not { } card
                    || holds.TierOf(card.RscId) is not { } tier || !holds.Held.Contains(tier))
                    return Refuse();
                if (method != "longlist.toShortlist") return Go();
                // Onto a Team Builder shortlist: only while they have the Team Builder.
                if (!Elevated.MayOpen(connection, "roster")) return Refuse("That is not open to elevated scouts.");
                // The hub files the player under the tier the pool has them in. In the off season
                // that is the Tier Maker's, which may be a tier they do not hold; for them a
                // player's tier is the one decided above, so the card is filed there.
                var (franchise, rscId, playerName, tierName) = (holds.Franchise, card.RscId, card.PlayerName, holds.TierName(tier));
                return Go(async router =>
                {
                    bool added;
                    using (var filing = Reopen(database))
                        added = ShortlistRepository.Add(filing, franchise, (int)tier, rscId, playerName, placed: false);
                    return new { ok = true, added, tier = tierName, name = playerName, state = await router.InvokeAsync("longlist.get", default) };
                });
            }

            // The hub's search takes the twelve best by MMR from every tier, so players of
            // their tiers would be cut off by better ones of other tiers. Theirs is the
            // server's own: their tiers only. In the hub's order (best MMR first) and with the
            // MMR, while they are shown it; by name and without, while they are not.
            case "tryout.search":
            {
                var found = SearchTheirs(connection, holds, (Text("query") ?? "").Trim());
                return Go(_ => Task.FromResult<object?>(new { results = found }));
            }

            // Tryouts opens on a session of theirs or on none: never on another tier's, whatever
            // session was asked for (or none, where the hub would open the newest of any tier).
            case "tryout.get":
            {
                var theirs = holds.SessionsInOrder();
                if (Number("sessionId") is { } open && theirs.Contains(open)) return Go();
                if (theirs.Count > 0) args["sessionId"] = theirs[0];
                else args.Remove("sessionId");   // nothing of theirs: Filter empties whatever the hub opens
                return Go();
            }

            case "tryout.createSession":
                return HeldTier() ? Go() : Refuse();

            // An invite taken back from the list: the invited player.
            case "tryout.uninvite":
            {
                var rscId = Text("rscId") is { } given && !string.IsNullOrWhiteSpace(given) ? given
                    : Dnd.PoolId(connection, Text("name") ?? "");
                if (!holds.Player(rscId)) return Refuse();
                args["rscId"] = rscId;
                return Go();
            }

            // Everything else in Tryouts is about one session.
            case "tryout.renameSession" or "tryout.deleteSession" or "tryout.addPlayer" or "tryout.removePlayer"
                or "tryout.setNote" or "tryout.setVerdict" or "tryout.setRound" or "tryout.setResult"
                or "tryout.toLonglist" or "tryout.toShortlist" or "tryout.setLeftOut" or "tryout.setAlwaysIn"
                or "tryout.inviteNext" or "tryout.swap" or "tryout.dealAgain":
            {
                if (Number("sessionId") is not { } sessionId || !holds.Session(sessionId)) return Refuse();
                switch (method)
                {
                    // Anyone they can find (their searches and lists hold only their tiers), or
                    // a name typed in by hand that is nobody's in the pool (a guest).
                    case "tryout.addPlayer":
                    {
                        if (args.ContainsKey("rscId") && args["rscId"] is not null)
                            return holds.Player(Text("rscId")) ? Go() : Refuse();
                        args.Remove("rscId");
                        // The hub links a typed name to the pool when exactly one player has it,
                        // and seats that player with all the pool says of them. The same is
                        // done here first: a name that is another tier's player is not theirs
                        // to seat, and one that is theirs is handed on as that player.
                        if (Text("name") is { } typed && Dnd.PoolId(connection, typed) is { } linked)
                        {
                            if (!holds.Player(linked)) return Refuse();
                            args["rscId"] = linked;
                        }
                        return Go();
                    }
                    // "Invite to next" writes outside the session (the invite, and a longlist
                    // card) and says whether the player is on the DND list. Someone seated
                    // here who is a player of a tier they do not hold (seated by the GM or an
                    // AGM, or before a tier was taken from them) is not theirs to invite.
                    case "tryout.inviteNext":
                        return Number("seat") is { } inviting && Dnd.Seat(connection, holds.Franchise, sessionId, inviting) is { } guest
                            && Outsider(connection, holds, guest) ? Refuse() : Go();
                    // Out of the session and onto another list: only a player of their tiers,
                    // and only while they have the page that list is on.
                    case "tryout.toLonglist" or "tryout.toShortlist":
                        if (!Elevated.MayOpen(connection, method == "tryout.toLonglist" ? "longlist" : "roster"))
                            return Refuse("That is not open to elevated scouts.");
                        return Number("seat") is { } seat && Dnd.Seat(connection, holds.Franchise, sessionId, seat) is { } who
                            && holds.Player(who.RscId) ? Go() : Refuse();
                    // A DND call puts the player on the franchise's DND list, and taking one
                    // back takes them off it (see Dnd, and DndAround in /api/rpc). The list is
                    // of players, not seats, so both are theirs to do only for a player of
                    // their tiers: someone seated here from another tier, or a typed name, can
                    // be given any other call.
                    case "tryout.setVerdict":
                    {
                        if (Number("seat") is not { } called || Dnd.Seat(connection, holds.Franchise, sessionId, called) is not { } sat)
                            return Go();   // nobody in that seat: the hub says so
                        var touchesDnd = Text("verdict") == LonglistRepository.DoNotDraft || sat.Verdict == LonglistRepository.DoNotDraft;
                        return !touchesDnd || holds.Player(sat.RscId) ? Go() : Refuse();
                    }
                    default:
                        return Go();
                }
            }

            case "draft.board":
            {
                if (args.ContainsKey("tierId") && args["tierId"] is not null)
                    return HeldTier() ? Go() : Refuse();
                // No tier asked for: the highest of theirs, where the hub would open the
                // franchise's highest.
                if (holds.Tiers.Count > 0)
                {
                    args["tierId"] = holds.Tiers[0].Id;
                    return Go();
                }
                // With none the hub is not asked at all (every number is some tier's id, 0
                // included): the board is the server's own, with nothing on it.
                args.Remove("tierId");
                var franchise = holds.Franchise;
                return Go(_ => Task.FromResult<object?>(franchise.Length == 0
                    ? new JsonObject { ["franchiseName"] = null }
                    : new JsonObject
                    {
                        ["franchiseName"] = franchise, ["tiers"] = new JsonArray(), ["tierId"] = null,
                        ["rows"] = new JsonArray(), ["oursOffList"] = new JsonArray(), ["rest"] = new JsonArray(),
                    }));
            }

            // The Team Builder: a tier's shortlist, or an entry on one.
            case "shortlist.get" or "plan.set":
                return HeldTier() ? Go() : Refuse();

            case "shortlist.search":
            {
                if (!HeldTier()) return Refuse();
                var found = SearchForShortlist(connection, holds, (int)Number("tierId")!.Value, (Text("query") ?? "").Trim());
                return Go(_ => Task.FromResult<object?>(new { results = found }));
            }

            case "shortlist.add":
                if (!HeldTier()) return Refuse();
                // As in Tryouts: a player they can find, or a typed name.
                if (args.ContainsKey("rscId") && args["rscId"] is not null && !holds.Player(Text("rscId"))) return Refuse();
                return Go();

            case "roster.place" or "roster.unplace" or "shortlist.remove" or "shortlist.place" or "shortlist.unplace"
                or "shortlist.reorder" or "shortlist.setNotes":
                return Number("entryId") is { } shortlisted && holds.ShortlistEntry(shortlisted) ? Go() : Refuse();

            default:
                return Refuse("That is not open to elevated scouts.");
        }
    }

    /// <summary>Whether the player pool has this player.</summary>
    private static bool InPool(SqliteConnection connection, string? rscId)
        => !string.IsNullOrWhiteSpace(rscId) && connection.ExecuteScalar<long>(
            "SELECT EXISTS (SELECT 1 FROM player_pool WHERE rsc_id = @rscId COLLATE NOCASE);", new { rscId = rscId.Trim() }) != 0;

    /// <summary>
    /// Whether someone seated in one of their sessions is a pool player of a tier they do not
    /// hold: linked to the pool by RSC ID, or unlinked under a name exactly one pool player
    /// has. Such a person is in the session, so their seat is theirs to note, call and give a
    /// round; nothing about them outside the session is. A name the pool does not have is a
    /// guest, and is not one of these.
    /// </summary>
    private static bool Outsider(SqliteConnection connection, Holding holds, DndWho seated)
    {
        var rscId = string.IsNullOrWhiteSpace(seated.RscId) ? Dnd.PoolId(connection, seated.PlayerName) : seated.RscId;
        return rscId is not null && !holds.Player(rscId);
    }

    /// <summary>A connection of its own, for an answer made after the one the check was made on
    /// has been closed.</summary>
    private static SqliteConnection Reopen(string database)
    {
        var again = new SqliteConnection(database);
        again.Open();
        return again;
    }

    /// <summary>
    /// "Add a player" in Tryouts and on the Longlist: the pool's players of their tiers whose
    /// name has the text in it, twelve of them as the hub gives twelve. While they are shown MMR,
    /// as the hub lists them: best MMR first, each with their MMR and keeper round. While they
    /// are not: names that start with the text first, then by name, with neither.
    /// </summary>
    private static List<object> SearchTheirs(SqliteConnection connection, Holding holds, string query)
    {
        if (query.Length < 2 || holds.Held.Count == 0) return [];
        var tier = Elevated.PlayerTierSql(connection, "pp.rsc_id", "pp.tier_id");
        var order = holds.HidesMmr
            ? "CASE WHEN pp.player_name LIKE @prefix THEN 0 ELSE 1 END, pp.player_name COLLATE NOCASE"
            : "pp.current_mmr DESC";
        return connection.Query<(string RscId, string PlayerName, long TierId, string? ContractStatus, double? Mmr, long? KeeperRound)>(
                $"""
                SELECT pp.rsc_id, pp.player_name, {tier}, pp.contract_status, pp.current_mmr, pp.keeper_round
                FROM player_pool pp
                WHERE pp.player_name LIKE @like AND {tier} IN @held
                ORDER BY {order}
                LIMIT 12;
                """, new { like = $"%{query}%", prefix = $"{query}%", held = holds.Held })
            .Select(p => (object)new
            {
                rscId = p.RscId, playerName = p.PlayerName, mmr = holds.HidesMmr ? null : p.Mmr, tier = holds.TierName(p.TierId),
                contractStatus = p.ContractStatus, keeperRound = holds.HidesMmr ? null : p.KeeperRound,
            }).ToList();
    }

    /// <summary>
    /// The Team Builder's "add a player": the hub's own search (so the rows are the same shape,
    /// less the players already on that shortlist), kept to their tiers, twenty-five of them as
    /// the hub gives twenty-five. The hub's stops at the best twenty-five by MMR of every tier,
    /// so it is asked for all of them and cut here, after other tiers' players are out. While
    /// they are shown MMR the order is the hub's (names that start with the text, then best MMR
    /// first); while they are not, by name.
    /// </summary>
    private static List<ShortlistEntry> SearchForShortlist(SqliteConnection connection, Holding holds, int tierId, string query)
    {
        if (query.Length < 2) return [];
        var theirs = ShortlistRepository.SearchPool(connection, holds.Franchise, tierId, query, SettingsRepository.Get(connection, "sbv_season"), limit: int.MaxValue)
            .Where(p => holds.Player(p.RscId));
        if (holds.HidesMmr)
            theirs = theirs
                .OrderBy(p => p.PlayerName.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(p => p.PlayerName, StringComparer.OrdinalIgnoreCase);
        return theirs.Take(25).ToList();
    }

    // ---- the reply ----

    /// <summary>
    /// One of the hub's replies as an elevated scout is sent it, or null when it is not theirs
    /// to be sent at all (a request this does not know by name, or a reply about a tier they do
    /// not hold that the check should never have let through).
    /// </summary>
    /// <param name="args">The request as <see cref="Check"/> handed it on.</param>
    public static JsonNode? Filter(SqliteConnection connection, Member member, string method, JsonElement args, object? result, JsonSerializerOptions json)
    {
        if (!Answered.Contains(method)) return null;
        var node = result as JsonNode ?? JsonSerializer.SerializeToNode(result, json);
        if (node is not JsonObject reply) return null;
        var holds = new Holding(connection, member);

        var kept = method switch
        {
            "players.table" => Players(reply, "rows", "currentTier", holds),
            "players.list" => Players(reply, "players", "tier", holds),
            "players.profile" or "scouting.get" => Profile(reply, holds),
            "roster.get" => Rosters(reply, holds),
            "shortlist.get" => Shortlist(reply, holds),
            "draft.board" => DraftBoard(connection, reply, holds),
            "invites.get" => Picks(connection, reply, holds),
            "tryout.get" => Tryout(reply, holds),
            "shortlist.search" => Found(reply, holds),
            _ when method.StartsWith("longlist.", StringComparison.Ordinal) && method != "longlist.history" => Longlist(reply, holds),
            _ when PlainReplies.Contains(method) => reply,
            _ => null,
        };
        // The last thing, and only while MMR is hidden from them: in season the reply goes as
        // it is, with everything an AGM is sent about the tiers they hold.
        if (kept is not null && holds.HidesMmr) Scrub(kept);
        return kept;
    }

    /// <summary>
    /// What is done to every reply while MMR is hidden from them (<see cref="Elevated.HidesMmr"/>:
    /// whoever calls this asks that first, this does not). Blanks every MMR-derived value in a
    /// reply, wherever it is and whatever it is: anything
    /// named for MMR (mmr, baseMmr, effectiveMmr, currentMmr, a season's mmr), a tier's cap, and
    /// the keeper and count rounds, which are a player's MMR rank within their tier. The name
    /// stays with nothing in it, so a page that reads it finds it empty rather than missing.
    ///
    /// By name and over the whole reply, so that a field the hub adds later under one of these
    /// names is blanked without anyone remembering to.
    /// </summary>
    public static void Scrub(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject fields:
                foreach (var name in fields.Select(f => f.Key).ToList())
                {
                    if (IsMmr(name)) fields[name] = null;
                    else Scrub(fields[name]);
                }
                break;
            case JsonArray items:
                foreach (var item in items) Scrub(item);
                break;
        }
    }

    /// <summary>Whether a reply's field holds something worked out from MMR.</summary>
    public static bool IsMmr(string name)
        => name.Contains("mmr", StringComparison.OrdinalIgnoreCase)
            || name.Equals("cap", StringComparison.OrdinalIgnoreCase)
            || name.Equals("keeperRound", StringComparison.OrdinalIgnoreCase)
            || name.Equals("countRound", StringComparison.OrdinalIgnoreCase);

    // ---- the server's own endpoints (the ones outside /api/rpc that are opened for them) ----
    //
    // Who may ask and about what is decided at each endpoint (see Elevated.Holds...). These
    // make the reply: the same one the GM and AGMs get, with each player's tier said their way
    // and, while MMR is hidden from them (Elevated.HidesMmr), every MMR-derived value blanked.

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>A reply with nothing in it to take out but what <see cref="Scrub"/> takes out
    /// of everything while MMR is hidden from them. In season it is the reply as it is.</summary>
    public static JsonNode? Plain(SqliteConnection connection, object? reply)
    {
        var node = JsonSerializer.SerializeToNode(reply, Web);
        if (Elevated.HidesMmr(connection)) Scrub(node);
        return node;
    }

    /// <summary>
    /// A reply about one longlist card (every scout's ratings of it, or its "Assign scout"
    /// picker): the tier it names is the player's tier as they are told it, not the pool's.
    /// The card itself has already been checked to be theirs.
    /// </summary>
    public static JsonNode? AboutCard(SqliteConnection connection, Member member, long entryId, object? reply)
    {
        var node = Plain(connection, reply);
        var holds = new Holding(connection, member);
        var tier = holds.TierName(holds.TierOf(Dnd.Card(connection, holds.Franchise, entryId)?.RscId));
        foreach (var about in new[] { node, node?["card"], node?["picker"] })
            if (about is JsonObject fields && fields.ContainsKey("tier")) fields["tier"] = tier;
        return node;
    }

    /// <summary>The DND list, or one entry on it ("players" or "player" in the reply): the
    /// players of their tiers, each with the tier they are told.</summary>
    public static JsonNode? DndList(SqliteConnection connection, Member member, object? reply)
    {
        var node = Plain(connection, reply);
        var holds = new Holding(connection, member);
        void Theirs(JsonObject player)
        {
            var tier = holds.TierOf(Text(player["rscId"]));
            player["tier"] = holds.TierName(tier);
            player["tierRank"] = holds.TierRank(tier);
        }
        if (node?["players"] is JsonArray players)
        {
            Keep(players, player => holds.Player(Text(player["rscId"])));
            foreach (var player in players.OfType<JsonObject>()) Theirs(player);
        }
        if (node?["player"] is JsonObject one) Theirs(one);
        return node;
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    private static long? Number(JsonNode? node)
        => node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number ? null
            : v.TryGetValue<long>(out var n) ? n
            : v.TryGetValue<int>(out var i) ? i
            : null;

    /// <summary>Keeps the rows that pass, in the order they came.</summary>
    private static void Keep(JsonArray rows, Func<JsonObject, bool> keep)
    {
        var kept = rows.Where(row => row is JsonObject fields && keep(fields)).ToList();
        rows.Clear();
        foreach (var row in kept) rows.Add(row);
    }

    /// <summary>While MMR is hidden from them, puts a list the hub sorted by MMR in name order
    /// instead: its order would say who is rated above whom. In season the hub's order stays.</summary>
    private static void ByName(JsonArray rows, string name, Holding holds)
    {
        if (!holds.HidesMmr) return;
        var sorted = rows.OrderBy(r => Text(r?[name]) ?? "", StringComparer.OrdinalIgnoreCase).ToList();
        rows.Clear();
        foreach (var row in sorted) rows.Add(row);
    }

    /// <summary>The Players table and list: the players of their tiers, in the hub's order
    /// (by name instead while MMR is hidden).</summary>
    private static JsonObject Players(JsonObject reply, string list, string tierName, Holding holds)
    {
        if (reply[list] is not JsonArray rows) { reply[list] = new JsonArray(); return reply; }
        Keep(rows, row => holds.Player(Text(row["rscId"])));
        foreach (var row in rows.OfType<JsonObject>())
        {
            var tier = holds.TierOf(Text(row["rscId"]));
            row["tierId"] = tier;
            row[tierName] = holds.TierName(tier);
        }
        ByName(rows, "playerName", holds);
        return reply;
    }

    /// <summary>A player's profile or scouting card. The check has already turned away a player
    /// who is not theirs; a profile that comes back as someone else's is not sent either.</summary>
    private static JsonObject Profile(JsonObject reply, Holding holds)
    {
        if (reply["profile"] is JsonObject profile)
        {
            var rscId = Text(profile["rscId"]);
            if (!holds.Player(rscId))
            {
                reply["found"] = false;
                reply["profile"] = null;
                if (reply.ContainsKey("tryouts")) reply["tryouts"] = new JsonArray();
                return reply;
            }
            profile["tier"] = holds.TierName(holds.TierOf(rscId));
        }
        // The tryouts they have been to: the ones run for a tier of theirs.
        if (reply["tryouts"] is JsonArray tryouts)
            Keep(tryouts, t => Number(t["sessionId"]) is { } session && holds.Session(session));
        return reply;
    }

    /// <summary>The Team Builder's rail: their tiers' teams. In season with everything an AGM
    /// sees of them (the cap, each player's MMR, the hub's order); while MMR is hidden, each
    /// team's players by name and none of those numbers. Never a word on whether a team fits.</summary>
    private static JsonObject Rosters(JsonObject reply, Holding holds)
    {
        if (reply["view"] is not JsonObject view || view["tiers"] is not JsonArray tiers) return reply;
        Keep(tiers, tier => Number(tier["tierId"]) is { } id && holds.Held.Contains(id));
        foreach (var tier in tiers.OfType<JsonObject>())
            if (tier["roster"] is JsonArray roster) ByName(roster, "name", holds);
        return reply;
    }

    /// <summary>One tier's shortlist. Everyone on it is shown; what the longlist says of each
    /// (rounds, scores, scouts' notes) only for the players of their tiers.</summary>
    private static JsonObject? Shortlist(JsonObject reply, Holding holds)
    {
        if (Number(reply["tierId"]) is not { } tierId || !holds.Held.Contains(tierId)) return null;
        var theirs = new HashSet<string>();
        if (reply["entries"] is JsonArray entries)
            foreach (var entry in entries.OfType<JsonObject>())
            {
                var rscId = Text(entry["rscId"]);
                var tier = holds.TierOf(rscId);
                entry["tierId"] = tier;
                entry["tier"] = holds.TierName(tier);
                if (holds.Player(rscId) && Number(entry["entryId"]) is { } id) theirs.Add(id.ToString());
            }
        if (reply["scouting"] is JsonObject scouting)
            foreach (var key in scouting.Select(s => s.Key).Where(k => !theirs.Contains(k)).ToList())
                scouting.Remove(key);
        return reply;
    }

    /// <summary>The draft board for one of their tiers: the shortlisted and the drafted who are
    /// players of their tiers, and everyone still to be had in that tier (the hub's own list,
    /// best MMR first, in season; the server's, by name, while MMR is hidden).</summary>
    private static JsonObject? DraftBoard(SqliteConnection connection, JsonObject reply, Holding holds)
    {
        if (reply["tiers"] is not JsonArray tiers) return reply;   // no franchise chosen yet: nothing in it
        Keep(tiers, tier => Number(tier["tierId"]) is { } id && holds.Held.Contains(id));

        var tierId = Number(reply["tierId"]);
        var open = tierId is { } asked && holds.Held.Contains(asked);
        if (!open) reply["tierId"] = null;
        foreach (var list in new[] { "rows", "oursOffList" })
        {
            if (reply[list] is not JsonArray rows) continue;
            if (!open) { rows.Clear(); continue; }
            Keep(rows, row => holds.Player(Text(row["rscId"])));
            foreach (var row in rows.OfType<JsonObject>())
                TheirTier(row, "tierName", "teamName", holds);
        }
        // The hub lists "also ours" by pick, and those with no pick yet best MMR first. While
        // MMR is hidden that last part would say who is rated above whom: by name instead.
        // (The shortlisted rows are in the shortlist's own order, which is nobody's MMR.)
        if (holds.HidesMmr && reply["oursOffList"] is JsonArray offList)
        {
            var sorted = offList
                .OrderBy(r => Number(r?["round"]) is null ? 1 : 0)
                .ThenBy(r => Number(r?["round"]) ?? 0)
                .ThenBy(r => Number(r?["pick"]) ?? long.MinValue)
                .ThenBy(r => Text(r?["name"]) ?? "", StringComparer.OrdinalIgnoreCase).ToList();
            offList.Clear();
            foreach (var row in sorted) offList.Add(row);
        }
        // What the board says beside its lists. The Invite button on a drafted player of theirs
        // writes the welcome from "invite" (the wording, the franchise, its prefix, the GM's
        // name and the Discord link: the board fills in all five), so that stays with a board
        // that is open and goes with one that is not. "poolLeft" is the hub's count across the
        // whole league: theirs is counted over the tiers they hold.
        if (!open) reply.Remove("invite");
        if (reply.ContainsKey("poolLeft")) reply["poolLeft"] = open ? PoolLeft(connection, holds) : null;

        // The hub's "everyone else" is the two hundred best by MMR that the pool has in the
        // tier. In season that is their tier too (a player's tier is the pool's then) and they
        // are shown MMR, so the hub's list is theirs as it is: the same players, MMR, keeper
        // rounds and order an AGM gets.
        if (!holds.HidesMmr)
        {
            if (reply["rest"] is not JsonArray theirs) reply["rest"] = new JsonArray();
            else if (!open) theirs.Clear();
            else Keep(theirs, row => holds.TierOf(Text(row["rscId"])) == tierId);
            return reply;
        }

        // While MMR is hidden a player's tier is the Rolling Tier List's, and the order must
        // not say who is rated above whom: theirs is made here, by that tier and by name.
        var rest = new JsonArray();
        if (open)
        {
            var tier = Elevated.PlayerTierSql(connection, "pp.rsc_id", "pp.tier_id");
            var others = connection.Query<(string RscId, string Name, string? Status)>(
                $"""
                SELECT pp.rsc_id, pp.player_name, pp.contract_status
                FROM player_pool pp
                WHERE {tier} = @tierId
                  AND COALESCE(pp.franchise_name, '') = ''
                  AND pp.contract_status IN ('Draft Eligible', 'Free Agent')
                  AND NOT EXISTS (
                        SELECT 1 FROM shortlist_entries se
                        WHERE se.franchise_name = @Franchise AND se.tier_id = @tierId AND se.rsc_id = pp.rsc_id)
                ORDER BY pp.player_name COLLATE NOCASE
                LIMIT 200;
                """, new { tierId, holds.Franchise });
            foreach (var (rscId, name, status) in others)
                rest.Add(new JsonObject { ["rscId"] = rscId, ["name"] = name, ["mmr"] = null, ["keeperRound"] = null, ["status"] = status });
        }
        reply["rest"] = rest;
        return reply;
    }

    /// <summary>Who the franchise has drafted, as the draft page follows it: the picks who are
    /// players of their tiers.</summary>
    private static JsonObject Picks(SqliteConnection connection, JsonObject state, Holding holds)
    {
        if (state["picks"] is not JsonArray picks) return state;
        Keep(picks, pick => holds.Player(Text(pick["rscId"])));
        foreach (var pick in picks.OfType<JsonObject>())
            TheirTier(pick, "tier", "team", holds);
        // How many were already signed when tracking began: counted over their tiers too.
        if (state.ContainsKey("baselineCount"))
            state["baselineCount"] = DraftInviteRepository.List(connection, holds.Franchise, picksOnly: false)
                .Count(p => p.IsPick == 0 && holds.Player(p.RscId));
        // The Invites page's own settings (the welcome message and what fills it in) come with
        // the picks. That page is not theirs, and no page of theirs reads them from here.
        foreach (var setting in new[] { "template", "discordInvite", "gm", "prefix", "tags", "unknownTags" })
            state.Remove(setting);
        // The hub's count is across the whole league: theirs is over the tiers they hold.
        if (state.ContainsKey("poolLeft")) state["poolLeft"] = PoolLeft(connection, holds);
        return state;
    }

    /// <summary>How many players of the tiers they hold are still draft eligible.</summary>
    private static long PoolLeft(SqliteConnection connection, Holding holds)
    {
        if (holds.Held.Count == 0) return 0;
        var tier = Elevated.PlayerTierSql(connection, "pp.rsc_id", "pp.tier_id");
        return connection.ExecuteScalar<long>(
            $"SELECT COUNT(*) FROM player_pool pp WHERE pp.contract_status = 'Draft Eligible' AND {tier} IN @held;",
            new { held = holds.Held });
    }

    /// <summary>
    /// Says a row's tier their way (see <see cref="Elevated.PlayerTier"/>). The hub sends the
    /// player's team beside it: the franchise's team in the tier the POOL has them in. While
    /// tiers go by the Rolling Tier List the two can differ, and the team would then name the
    /// other tier, so it is blanked unless both say the same tier. In season nothing but the
    /// tier's name is touched.
    /// </summary>
    private static void TheirTier(JsonObject row, string tierName, string teamName, Holding holds)
    {
        var theirs = holds.TierName(holds.TierOf(Text(row["rscId"])));
        if (holds.HidesMmr && row.ContainsKey(teamName) && row[teamName] is not null
            && !string.Equals(Text(row[tierName]), theirs, StringComparison.OrdinalIgnoreCase))
            row[teamName] = null;
        row[tierName] = theirs;
    }

    /// <summary>The Team Builder's "add a player" (the server's own search, already kept to
    /// their tiers): each player's tier is said their way, not the pool's.</summary>
    private static JsonObject Found(JsonObject reply, Holding holds)
    {
        if (reply["results"] is not JsonArray found) return reply;
        foreach (var row in found.OfType<JsonObject>())
        {
            var tier = holds.TierOf(Text(row["rscId"]));
            row["tierId"] = tier;
            row["tier"] = holds.TierName(tier);
        }
        return reply;
    }

    /// <summary>
    /// Tryouts: the sessions of their tiers, and the one that is open if it is one of those.
    /// Everyone in an open session is shown; a player of a tier they do not hold by name only.
    /// The longlist it adds people from is the players of
    /// their tiers (already in the order it is listed: the invited, then by name).
    /// </summary>
    private static JsonObject Tryout(JsonObject reply, Holding holds)
    {
        if (reply["sessions"] is not JsonArray sessions) return reply;   // no franchise chosen yet
        if (reply["tiers"] is JsonArray tiers) Keep(tiers, tier => Number(tier["tierId"]) is { } id && holds.Held.Contains(id));
        Keep(sessions, session => Number(session["tierId"]) is { } tier && holds.Held.Contains(tier)
            && Number(session["sessionId"]) is { } id && holds.Session(id));

        if (Number(reply["sessionId"]) is not { } open || !holds.Session(open))
        {
            reply["sessionId"] = null;
            reply["participants"] = new JsonArray();
            reply["rotations"] = new JsonArray();
            reply["bench"] = new JsonObject();
            reply["longlist"] = new JsonArray();
            reply["finalRound"] = null;
            return reply;
        }

        if (reply["participants"] is JsonArray participants)
            foreach (var person in participants.OfType<JsonObject>())
            {
                var rscId = Text(person["rscId"]);
                person["poolTier"] = holds.Player(rscId) ? holds.TierName(holds.TierOf(rscId)) : null;
                // Someone seated here who is a player of a tier they do not hold (seated by the
                // GM or an AGM, or before a tier was taken from them) is in the session, so
                // they are shown: by name, with what was written of them in this session and
                // their games. What the pool says of them is not theirs to read, in season or
                // out: their MMR, rounds, contract and tier, and whether they are invited to
                // the next tryout.
                if (string.IsNullOrWhiteSpace(rscId) || holds.Player(rscId)) continue;
                foreach (var name in person.Select(f => f.Key).Where(IsMmr).ToList()) person[name] = null;
                person["contractStatus"] = null;
                if (person.ContainsKey("invited")) person["invited"] = false;
            }
        if (reply["longlist"] is JsonArray longlist)
        {
            Keep(longlist, card => holds.Player(Text(card["rscId"])));
            foreach (var card in longlist.OfType<JsonObject>())
                card["tier"] = holds.TierName(holds.TierOf(Text(card["rscId"])));
        }
        return reply;
    }

    /// <summary>The longlist (as it is, or as it is after a change): the cards of players of
    /// their tiers. A card with no RSC ID has no tier, so it is nobody's here.</summary>
    private static JsonObject Longlist(JsonObject reply, Holding holds)
    {
        if ((reply["entries"] ?? reply["state"]?["entries"]) is not JsonArray cards) return reply;
        Keep(cards, card => holds.Player(Text(card["rscId"])));
        foreach (var card in cards.OfType<JsonObject>())
        {
            var tier = holds.TierOf(Text(card["rscId"]));
            card["tier"] = holds.TierName(tier);
            card["tierRank"] = holds.TierRank(tier);
        }
        return reply;
    }
}
