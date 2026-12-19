using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>A scout's rating of one longlist player, left out of the player's scores.</summary>
public sealed class LeftOutMark
{
    public long EntryId { get; set; }
    public string Scout { get; set; } = "";
    // The five numbers as they were when it was left out.
    public long? Possession { get; set; }
    public long? DefRotations { get; set; }
    public long? OffRotations { get; set; }
    public long? Personality { get; set; }
    public long? DecisionMaking { get; set; }
    public string? Reason { get; set; }
    public string LeftOutBy { get; set; } = "";
    public string? LeftOutByName { get; set; }
    public string LeftOutAt { get; set; } = "";

    /// <summary>The numbers as they were, by criterion key, as JSON. Null on a mark made before
    /// the criteria could be changed: its numbers are the five above.</summary>
    public string? Snapshot { get; set; }

    /// <summary>The numbers as they were when it was left out, by criterion key.</summary>
    public IReadOnlyDictionary<string, long> Numbers(IReadOnlyList<Criterion> all)
    {
        if (Snapshot is { Length: > 0 })
        {
            try { if (JsonSerializer.Deserialize<Dictionary<string, long>>(Snapshot) is { } kept) return kept; }
            catch (JsonException) { /* unreadable: the five columns are read instead */ }
        }
        var numbers = new Dictionary<string, long>();
        void Take(string column, long? value)
        {
            if (value is { } v && all.FirstOrDefault(c => c.HubColumn == column) is { } criterion) numbers[criterion.Key] = v;
        }
        Take("possession", Possession);
        Take("def_rotations", DefRotations);
        Take("off_rotations", OffRotations);
        Take("personality", Personality);
        Take("decision_making", DecisionMaking);
        return numbers;
    }
}

/// <summary>
/// The longlist read two ways: as the hub reads it, with every scout counted, and as it counts
/// now, without the ratings left out.
/// </summary>
public sealed class CountedLonglist
{
    /// <summary>The criteria in use, in order: what every array of scores here is ordered by.</summary>
    public required IReadOnlyList<Criterion> Criteria { get; init; }

    /// <summary>Every criterion, the removed ones included.</summary>
    public required IReadOnlyList<Criterion> AllCriteria { get; init; }

    /// <summary>As the hub reads it: every sheet, and habits measured across all of them.</summary>
    public required IReadOnlyList<ScoredEntry> Everyone { get; init; }

    /// <summary>
    /// Each card again, holding only the sheets that count, with habits measured across the
    /// sheets that count on the whole list. Its scores are the ones the pages show.
    /// </summary>
    public required IReadOnlyDictionary<long, ScoredEntry> Counted { get; init; }

    public required IReadOnlyDictionary<(long EntryId, string Scout), LeftOutMark> Marks { get; init; }

    public bool IsLeftOut(RatedSheet sheet) => Marks.ContainsKey((sheet.EntryId, sheet.Scout));

    /// <summary>How many of the scouts who rated this player are left out. Counted the way the
    /// card counts its scouts, so "4 scouts · 1 left out" never names more than it has.</summary>
    public int LeftOutOn(ScoredEntry entry) => entry.Sheets.Count(s => s.Rated && IsLeftOut(s));
}

/// <summary>
/// Leaving a scout's rating out of a longlist player's scores, for the GM and AGMs.
///
/// One scout's rating sometimes is not worth counting: they saw one laggy game, or rated the
/// wrong player. Left out, it stops counting everywhere a combined score is shown (the
/// longlist's averages, as typed and adjusted, its sorts, and the Roster Planner's scouting
/// scores) and it stops shaping that scout's habits, so their other ratings are not adjusted
/// because of it. It stays on the player, with the scout's name, numbers and note, and the
/// card still counts the scout among those who rated them.
///
/// The scout is never told and nothing of theirs changes: their sheet in scout_ratings is
/// read here, never written. The mark sits beside it (server_left_out_ratings) and goes when
/// the card or the sheet goes, so it can never come back on a later card or a fresh rating.
/// </summary>
public static class LeftOutRatings
{
    public const int MaxReason = 300;

    /// <summary>Where the secret behind each rating's key is kept.</summary>
    public const string KeySecretSetting = "server_rating_key_secret";

    /// <summary>How far, at least, a number must be from the other scouts' mean to be called far from it.</summary>
    public const double FarApart = 3;

    /// <summary>The reason, tidied (null for none), or why it cannot be saved.</summary>
    public static (string? Reason, string? Problem) CheckReason(string? reason)
    {
        var text = (reason ?? "").Trim();
        if (text.Length > MaxReason) return (null, $"Keep the reason under {MaxReason} characters.");
        return (text.Length == 0 ? null : text, null);
    }

    // ---- reading ----

    /// <summary>
    /// Clears marks whose card or rating has gone. The triggers do this as it happens; this
    /// catches anything they could not see (a table the hub rebuilt in an upgrade, say).
    /// </summary>
    public static void Sweep(SqliteConnection connection)
        => connection.Execute(
            """
            DELETE FROM server_left_out_ratings
            WHERE NOT EXISTS (SELECT 1 FROM scout_ratings sr
                              JOIN longlist_entries le ON le.entry_id = sr.entry_id
                              WHERE sr.entry_id = server_left_out_ratings.entry_id
                                AND sr.scout = server_left_out_ratings.scout);
            """);

    /// <summary>Whether anything on this franchise's longlist is left out.</summary>
    public static bool Any(SqliteConnection connection, string franchise)
        => connection.ExecuteScalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM server_left_out_ratings lo
                           JOIN longlist_entries le ON le.entry_id = lo.entry_id
                           JOIN scout_ratings sr ON sr.entry_id = lo.entry_id AND sr.scout = lo.scout
                           WHERE le.franchise_name = @franchise);
            """, new { franchise }) != 0;

    public static Dictionary<(long EntryId, string Scout), LeftOutMark> Marks(SqliteConnection connection, string franchise)
        => connection.Query<LeftOutMark>(
            """
            SELECT lo.entry_id AS EntryId, lo.scout AS Scout, lo.possession AS Possession,
                   lo.def_rotations AS DefRotations, lo.off_rotations AS OffRotations,
                   lo.personality AS Personality, lo.decision_making AS DecisionMaking,
                   lo.reason AS Reason, lo.left_out_by AS LeftOutBy, lo.left_out_by_name AS LeftOutByName,
                   lo.left_out_at AS LeftOutAt, lo.snapshot AS Snapshot
            FROM server_left_out_ratings lo
            JOIN longlist_entries le ON le.entry_id = lo.entry_id
            WHERE le.franchise_name = @franchise;
            """, new { franchise }).ToDictionary(m => (m.EntryId, m.Scout));

    /// <summary>The longlist with every scout counted, and as it counts now, over the criteria in use.</summary>
    public static CountedLonglist Read(SqliteConnection connection, string franchise)
    {
        Sweep(connection);
        var all = ScoutCriteria.All(connection);
        var active = all.Where(c => c.IsActive).ToList();
        var cards = LonglistRepository.List(connection, franchise);
        var sheets = ScoutCriteria.Sheets(connection, franchise, all);
        var marks = Marks(connection, franchise);

        // Every sheet, in the order the hub reads them, with habits measured across them all.
        var habits = new ScoutHabits(sheets, active.Count);
        var byEntry = sheets.ToLookup(s => s.EntryId);
        var everyone = cards.Select(c => new ScoredEntry
        {
            Card = c, Sheets = byEntry[c.EntryId].ToList(), Habits = habits, Criteria = active.Count,
        }).ToList();

        // Nothing left out: what counts is everything.
        var counted = everyone.ToDictionary(e => e.EntryId);
        if (marks.Count > 0)
        {
            // A scout's habits are measured across every player they rated, as the hub does, but
            // only from ratings that count: a rating left out says nothing about how they rate.
            var counting = everyone.SelectMany(e => e.Sheets).Where(s => !marks.ContainsKey((s.EntryId, s.Scout))).ToList();
            var countingHabits = new ScoutHabits(counting, active.Count);
            var countingByEntry = counting.ToLookup(s => s.EntryId);
            counted = everyone.ToDictionary(e => e.EntryId, e => new ScoredEntry
            {
                Card = e.Card, Sheets = countingByEntry[e.EntryId].ToList(), Habits = countingHabits, Criteria = active.Count,
            });
        }
        return new CountedLonglist { Criteria = active, AllCriteria = all, Everyone = everyone, Counted = counted, Marks = marks };
    }

    /// <summary>How many ratings are left out on each card that has any, for the page's cards.
    /// DND players' cards are not on the longlist, so they are not here either.</summary>
    public static Dictionary<long, int> Counts(SqliteConnection connection, string franchise)
    {
        Sweep(connection);
        var hidden = Dnd.HiddenCards(connection, franchise);
        var marks = Marks(connection, franchise);
        if (marks.Count == 0) return [];
        // Only a sheet with a number in a criterion in use, as the card counts its scouts.
        return ScoutCriteria.Sheets(connection, franchise, ScoutCriteria.All(connection))
            .Where(s => s.Rated && marks.ContainsKey((s.EntryId, s.Scout)) && !hidden.Contains(s.EntryId))
            .GroupBy(s => s.EntryId)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>
    /// True when this scout's number in a category is <see cref="FarApart"/> or more from the
    /// mean of the other scouts' numbers there (every other scout, counted or not), and at
    /// least two others rated it: one other scout is a disagreement, not a consensus.
    /// </summary>
    public static bool Far(IReadOnlyList<RatedSheet> sheets, RatedSheet sheet, int category)
    {
        if (sheet.Ratings[category] is not { } mine) return false;
        var others = sheets.Where(s => s.Scout != sheet.Scout && s.Ratings[category] is not null)
            .Select(s => (double)s.Ratings[category]!.Value).ToList();
        return others.Count >= 2 && Math.Abs(mine - others.Average()) >= FarApart;
    }

    /// <summary>The header a page names its own change in, so it knows that change's live word when it comes back.</summary>
    public const string ChangeHeader = "X-GMHub-Change";

    /// <summary>
    /// The page's name for one change (from <see cref="ChangeHeader"/>), passed on in the live
    /// word about it, or null when it sent none or one that is not a plain short name.
    /// </summary>
    public static string? ChangeId(string? header)
        => header is { Length: > 0 and <= 64 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? id : null;

    // ---- the key each rating goes by on the page ----

    /// <summary>
    /// The name the page uses for one scout's rating of one player. Not the scout's Discord id,
    /// which never goes to a browser, and good for that player alone: the same scout has a
    /// different key on every card, so a key says nothing about who it is.
    /// </summary>
    public static string Key(string secret, long entryId, string scout)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{entryId}\n{scout}"));
        return Convert.ToHexString(mac, 0, 12).ToLowerInvariant();
    }

    /// <summary>The server's secret for <see cref="Key"/>, made the first time it is needed.</summary>
    public static string Secret(SqliteConnection connection)
    {
        if (SettingsRepository.Get(connection, KeySecretSetting) is { Length: > 0 } kept) return kept;
        // Two first requests at once each make one; the first saved is the one both use.
        connection.Execute(
            "INSERT INTO app_settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO NOTHING;",
            new { key = KeySecretSetting, value = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) });
        return SettingsRepository.Get(connection, KeySecretSetting)!;
    }

    /// <summary>Whether a longlist card is this franchise's and on the longlist (not DND).</summary>
    public static bool OnLonglist(SqliteConnection connection, string franchise, long entryId)
        => connection.ExecuteScalar<long>(
               "SELECT count(*) FROM longlist_entries WHERE entry_id = @entryId AND franchise_name = @franchise;",
               new { entryId, franchise }) > 0
           && !Dnd.HiddenCards(connection, franchise).Contains(entryId);

    /// <summary>The scout whose rating on this card goes by <paramref name="key"/>, and their numbers.</summary>
    public static RatedSheet? Find(SqliteConnection connection, string franchise, long entryId, string key)
    {
        if (!OnLonglist(connection, franchise, entryId)) return null;
        var secret = Secret(connection);
        return ScoutCriteria.Sheets(connection, franchise, ScoutCriteria.All(connection))
            .FirstOrDefault(s => s.EntryId == entryId && Key(secret, entryId, s.Scout) == key);
    }

    // ---- changing ----

    /// <summary>
    /// Leaves a scout's rating out, with a snapshot of its numbers. One already left out keeps
    /// who left it out and when; only its reason changes, and only when <paramref name="setReason"/>
    /// (a null reason then clears it).
    /// </summary>
    public static void LeaveOut(SqliteConnection connection, RatedSheet sheet, bool setReason, string? reason, Member by)
    {
        var (entryId, scout) = (sheet.EntryId, sheet.Scout);
        var already = connection.ExecuteScalar<long>(
            "SELECT count(*) FROM server_left_out_ratings WHERE entry_id = @entryId AND scout = @scout;", new { entryId, scout }) > 0;
        if (already)
        {
            if (setReason) SetReason(connection, entryId, scout, reason);
            return;
        }
        // Every number on the sheet by criterion key, removed criteria included: one brought
        // back later must not read as "changed since". The original five go in their own
        // columns as well, which is where a server from before the criteria could change looks.
        var all = ScoutCriteria.All(connection);
        long? Original(string column)
            => all.FirstOrDefault(c => c.HubColumn == column) is { } c && sheet.Values.TryGetValue(c.Key, out var v) ? v : null;
        connection.Execute(
            """
            INSERT INTO server_left_out_ratings (entry_id, scout, possession, def_rotations, off_rotations, personality,
                                                 decision_making, reason, left_out_by, left_out_by_name, left_out_at, snapshot)
            VALUES (@entryId, @scout, @p, @d, @o, @pe, @dm, @reason, @by, @byName, @now, @snapshot)
            ON CONFLICT (entry_id, scout) DO NOTHING;
            """,
            new { entryId, scout, p = Original("possession"), d = Original("def_rotations"), o = Original("off_rotations"),
                  pe = Original("personality"), dm = Original("decision_making"), reason,
                  by = by.DiscordId, byName = by.DisplayName, now = DateTime.UtcNow.ToString("O"),
                  snapshot = JsonSerializer.Serialize(sheet.Values) });
    }

    /// <summary>
    /// Changes the reason of a rating that is left out (a null reason clears it). Never leaves
    /// one out: false, and nothing changes, when the rating counts (someone counted it again
    /// while the reason was being typed, say).
    /// </summary>
    public static bool SetReason(SqliteConnection connection, long entryId, string scout, string? reason)
        => connection.Execute(
               "UPDATE server_left_out_ratings SET reason = @reason WHERE entry_id = @entryId AND scout = @scout;",
               new { entryId, scout, reason }) > 0;

    /// <summary>Counts a left-out rating again. Nothing happens to one that already counts.</summary>
    public static void CountAgain(SqliteConnection connection, long entryId, string scout)
        => connection.Execute("DELETE FROM server_left_out_ratings WHERE entry_id = @entryId AND scout = @scout;", new { entryId, scout });

    // ---- what the page is sent ----
    /// <summary>
    /// Every scout's rating of one longlist player, for the GM's and AGMs' card. Null when the
    /// card is not this franchise's, or not on the longlist (a DND player's).
    /// </summary>
    public static object? Card(SqliteConnection connection, string franchise, long entryId)
    {
        if (!OnLonglist(connection, franchise, entryId)) return null;
        var list = Read(connection, franchise);
        if (list.Everyone.FirstOrDefault(e => e.EntryId == entryId) is not { } entry) return null;
        var now = list.Counted[entryId];

        var secret = Secret(connection);
        var ratedAt = connection.Query<(string Scout, string At)>(
            "SELECT scout, updated_at FROM scout_ratings WHERE entry_id = @entryId;", new { entryId })
            .ToDictionary(r => r.Scout, r => r.At);
        // A sheet's name is the hub's (the scouts table), falling back to the key itself. On a
        // server that key is a Discord id, which is not for the page: a member's name is used
        // in its place, or failing that, none.
        var members = connection.Query<(string Id, string Name)>("SELECT discord_id, display_name FROM server_members;")
            .ToDictionary(m => m.Id, m => m.Name);
        string NameOf(RatedSheet s) => s.ScoutName != s.Scout ? s.ScoutName
            : members.TryGetValue(s.Scout, out var name) ? name
            : s.Scout.All(char.IsDigit) ? "A scout" : s.ScoutName;

        // Only sheets with a number, as the card's scout count and its left-out count go: a
        // scout who cleared every number has no rating to show. A mark on it stays, and shows
        // again (as changed since left out) once they rate the player again.
        var shown = entry.Sheets.Where(s => s.Rated).ToList();
        return new
        {
            entryId,
            name = entry.Card.PlayerName,
            mmr = entry.Card.Mmr,
            tier = entry.Card.Tier,
            keeperRound = entry.Card.KeeperRound,
            contractStatus = entry.Card.ContractStatus,
            inPool = entry.Card.RscId is not null,
            // The criteria in use, which every row of numbers below is ordered by.
            categories = ScoutCriteria.View(list.Criteria),
            criteriaRev = ScoutCriteria.Rev(list.Criteria),
            scouts = shown.Select(s =>
            {
                var mark = list.Marks.GetValueOrDefault((entryId, s.Scout));
                return new
                {
                    key = Key(secret, entryId, s.Scout),
                    name = NameOf(s),
                    ratings = s.Ratings,
                    note = string.IsNullOrWhiteSpace(s.Note) ? null : s.Note,
                    ratedAt = ratedAt.GetValueOrDefault(s.Scout),
                    far = Enumerable.Range(0, list.Criteria.Count).Select(i => Far(shown, s, i)).ToArray(),
                    leftOut = mark is null ? null : new { byName = mark.LeftOutByName ?? "someone", at = mark.LeftOutAt, reason = mark.Reason },
                    // Only the numbers: a note changed since is not a different rating.
                    changedSinceLeftOut = mark is not null && ChangedSince(mark, s, list),
                };
            }),
            counted = ScoresOf(now),
            everyone = ScoresOf(entry),
            scoutCount = entry.ScoutCount,
            leftOut = list.LeftOutOn(entry),
        };
    }

    /// <summary>Whether the scout's numbers, in the criteria in use, differ from when the rating
    /// was left out. A number in a criterion added since is a change; a criterion removed since
    /// is not looked at.</summary>
    private static bool ChangedSince(LeftOutMark mark, RatedSheet sheet, CountedLonglist list)
    {
        var then = mark.Numbers(list.AllCriteria);
        for (var i = 0; i < list.Criteria.Count; i++)
        {
            long? was = then.TryGetValue(list.Criteria[i].Key, out var v) ? v : null;
            if (was != sheet.Ratings[i]) return true;
        }
        return false;
    }

    private static object ScoresOf(ScoredEntry e) => new
    {
        scores = e.Scores, overall = e.Overall, adjustedScores = e.AdjustedScores, adjustedOverall = e.AdjustedOverall,
    };

    /// <summary>
    /// A reply from the hub that carries scouting scores, with every one of them worked out
    /// here: over the criteria in use (the hub knows only its fixed five) and without the
    /// ratings left out.
    ///
    /// A longlist reply (its "entries", or "state.entries") has each card's scores, its count
    /// of scouts, and the asker's own ratings put in; each card says how many ratings are left
    /// out, and each note from a left-out rating says so. The Roster Planner's "scouting"
    /// (shortlist.get) has the adjusted scores, as the longlist shows by default. Either way
    /// the reply says which criteria its rows of numbers are ordered by, so a page never has
    /// to assume.
    /// </summary>
    public static object? Rescore(SqliteConnection connection, string franchise, string method, object? result,
        JsonSerializerOptions json, string? asker)
    {
        var reply = result as JsonObject ?? JsonSerializer.SerializeToNode(result, json) as JsonObject;
        if (reply is null) return result;
        return method == "shortlist.get"
            ? OnShortlist(connection, franchise, reply, result)
            : OnLonglistReply(connection, franchise, reply, result, asker);
    }

    private static void SayCriteria(JsonObject holder, CountedLonglist list)
    {
        // "categories" is the hub's name for the keys, kept for anything that still reads it.
        holder["categories"] = JsonSerializer.SerializeToNode(list.Criteria.Select(c => c.Key));
        holder["criteria"] = JsonSerializer.SerializeToNode(ScoutCriteria.View(list.Criteria));
        holder["criteriaRev"] = ScoutCriteria.Rev(list.Criteria);
    }

    private static object? OnLonglistReply(SqliteConnection connection, string franchise, JsonObject reply, object? result, string? asker)
    {
        var holder = reply["state"] as JsonObject ?? reply;
        if (holder["entries"] is not JsonArray cards) return result;

        var list = Read(connection, franchise);
        SayCriteria(holder, list);
        var everyone = list.Everyone.ToDictionary(e => e.EntryId);
        foreach (var card in cards.OfType<JsonObject>())
        {
            if (IdOf(card["entryId"]) is not { } id || !everyone.TryGetValue(id, out var entry)) continue;
            var now = list.Counted[id];
            card["scores"] = JsonSerializer.SerializeToNode(now.Scores);
            card["overall"] = now.Overall;
            card["adjustedScores"] = JsonSerializer.SerializeToNode(now.AdjustedScores);
            card["adjustedOverall"] = now.AdjustedOverall;
            // Everyone who rated them, left out or not: the scouts still rated them.
            card["scoutCount"] = entry.ScoutCount;
            // Only the asker's own sheet: nobody is shown another scout's numbers while they rate.
            var mine = asker is null ? null : entry.Sheets.FirstOrDefault(s => s.Scout == asker);
            card["myRatings"] = JsonSerializer.SerializeToNode(mine?.Ratings ?? new long?[list.Criteria.Count]);
            card["leftOut"] = list.LeftOutOn(entry);
            MarkNotes(card["notes"] as JsonArray, entry, list);
        }
        return reply;
    }

    private static object? OnShortlist(SqliteConnection connection, string franchise, JsonObject reply, object? result)
    {
        if (reply["scouting"] is not JsonObject scouting || reply["entries"] is not JsonArray entries) return result;

        var list = Read(connection, franchise);
        SayCriteria(reply, list);
        // Matched the way the hub matches the two lists: by RSC ID, or by name for someone
        // typed in by hand.
        var byPlayer = list.Everyone.GroupBy(e => e.Card.RscId ?? e.Card.PlayerName).ToDictionary(g => g.Key, g => g.First());
        foreach (var shortlisted in entries.OfType<JsonObject>())
        {
            if (IdOf(shortlisted["entryId"]) is not { } id || scouting[id.ToString()] is not JsonObject card) continue;
            var player = Text(shortlisted["rscId"]) ?? Text(shortlisted["playerName"]);
            if (player is null || !byPlayer.TryGetValue(player, out var entry)) continue;
            var now = list.Counted[entry.EntryId];
            card["scores"] = JsonSerializer.SerializeToNode(now.AdjustedScores);
            card["overall"] = now.AdjustedOverall;
            card["scoutCount"] = entry.ScoutCount;
            card["leftOut"] = list.LeftOutOn(entry);
            MarkNotes(card["notes"] as JsonArray, entry, list);
        }
        return reply;
    }

    /// <summary>
    /// Marks the notes that come from left-out ratings. The hub lists a card's notes in the
    /// order of its sheets, so each is matched to its sheet by place, and checked by name.
    /// </summary>
    private static void MarkNotes(JsonArray? notes, ScoredEntry entry, CountedLonglist list)
    {
        if (notes is null || list.Marks.Count == 0) return;
        var noted = entry.Sheets.Where(s => !string.IsNullOrWhiteSpace(s.Note)).ToList();
        for (var i = 0; i < notes.Count; i++)
        {
            if (notes[i] is not JsonObject note) continue;
            var scout = Text(note["scout"]);
            var sheet = i < noted.Count && noted[i].ScoutName == scout ? noted[i]
                : noted.FirstOrDefault(s => s.ScoutName == scout && s.Note == Text(note["note"]));
            if (sheet is not null && list.IsLeftOut(sheet)) note["leftOut"] = true;
        }
    }

    private static long? IdOf(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<long>(out var id) ? id
            : node is JsonValue n && n.TryGetValue<int>(out var small) ? small : null;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
