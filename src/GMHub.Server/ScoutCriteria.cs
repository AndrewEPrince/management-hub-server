using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>One thing scouts rate a player on.</summary>
public sealed class Criterion
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Short { get; set; } = "";
    public long Position { get; set; }
    /// <summary>For one of the original five, its column in the hub's scout_ratings. Null for one the GM added.</summary>
    public string? HubColumn { get; set; }
    public string? ArchivedAt { get; set; }
    public string? ArchivedByName { get; set; }

    public bool IsActive => ArchivedAt is null;
}

/// <summary>What one scout entered for one player, over the criteria in use now.</summary>
public sealed class RatedSheet
{
    public long EntryId { get; init; }
    public string Scout { get; init; } = "";
    /// <summary>The name to show for <see cref="Scout"/>, which may itself be an id.</summary>
    public string ScoutName { get; init; } = "";
    public string? Note { get; init; }

    /// <summary>The scout's numbers in the criteria in use, in the order every screen shows them.</summary>
    public long?[] Ratings { get; init; } = [];

    /// <summary>Every number on the sheet by criterion key, removed criteria included.</summary>
    public IReadOnlyDictionary<string, long> Values { get; init; } = new Dictionary<string, long>();

    /// <summary>A sheet with at least one number in a criterion in use. A note alone is not a
    /// rating, and neither is a number in a criterion the GM has removed.</summary>
    public bool Rated => Ratings.Any(r => r is not null);
}

/// <summary>
/// What a scout's number is worth, given how that scout usually rates: the hub's
/// ScoutTendencies, for however many criteria there are. The hub's own class reads a sheet of
/// exactly five, so it cannot be used once the GM adds a sixth. This is the same arithmetic in
/// the same order (a test holds the two to the same numbers, to the last digit).
/// </summary>
public sealed class ScoutHabits
{
    private readonly Dictionary<(string Scout, int Criterion), (double Mean, double Spread)> _scouts = [];
    private readonly Dictionary<int, (double Mean, double Spread)> _everyone = [];

    public ScoutHabits(IEnumerable<RatedSheet> sheets, int criteria)
    {
        var all = sheets.ToList();
        for (var c = 0; c < criteria; c++)
        {
            var criterion = c;
            var rated = all.Where(s => s.Ratings[criterion] is not null)
                .Select(s => (s.Scout, Value: (double)s.Ratings[criterion]!.Value))
                .ToList();
            if (rated.Count == 0) continue;

            _everyone[criterion] = Measure(rated.Select(r => r.Value));
            // Only where there is something to adjust with: a scout whose ratings here are all
            // one number has no spread, and neither has a criterion where everyone's are.
            if (_everyone[criterion].Spread == 0) continue;
            foreach (var scout in rated.GroupBy(r => r.Scout))
            {
                var own = Measure(scout.Select(r => r.Value));
                if (own.Spread > 0) _scouts[(scout.Key, criterion)] = own;
            }
        }
    }

    /// <summary>What <paramref name="rating"/> from this scout counts as in this criterion.</summary>
    public double Adjust(string scout, int criterion, double rating)
    {
        if (!_scouts.TryGetValue((scout, criterion), out var own)) return rating;
        var everyone = _everyone[criterion];
        return everyone.Mean + (rating - own.Mean) / own.Spread * everyone.Spread;
    }

    private static (double Mean, double Spread) Measure(IEnumerable<double> values)
    {
        var list = values.ToList();
        var mean = list.Average();
        return (mean, Math.Sqrt(list.Sum(v => (v - mean) * (v - mean)) / list.Count));
    }
}

/// <summary>A longlist card with its sheets and the scores they come to: the hub's LonglistEntry
/// arithmetic, over the criteria in use.</summary>
public sealed class ScoredEntry
{
    /// <summary>The hub's reading of the card: who the player is, their tier and so on. Its own
    /// scores are over the hub's fixed five and are not used.</summary>
    public required LonglistEntry Card { get; init; }
    public required IReadOnlyList<RatedSheet> Sheets { get; init; }
    public required ScoutHabits Habits { get; init; }
    public required int Criteria { get; init; }

    public long EntryId => Card.EntryId;

    /// <summary>One score per criterion: the mean of every scout who rated it.</summary>
    public double?[] Scores => ScoresUsing((_, _, rating) => rating);

    /// <summary>The mean of the criterion scores that exist. Null until somebody has rated something.</summary>
    public double? Overall => Mean(Scores);

    /// <summary>The same with each rating first restated for its scout's habits.</summary>
    public double?[] AdjustedScores => ScoresUsing((scout, criterion, rating) => Habits.Adjust(scout, criterion, rating));

    public double? AdjustedOverall => Mean(AdjustedScores);

    /// <summary>How many scouts have rated at least one criterion in use.</summary>
    public int ScoutCount => Sheets.Count(s => s.Rated);

    private double?[] ScoresUsing(Func<string, int, double, double> worth)
        => Enumerable.Range(0, Criteria)
            .Select(i =>
            {
                var given = Sheets.Where(s => s.Ratings[i] is not null)
                    .Select(s => worth(s.Scout, i, s.Ratings[i]!.Value)).ToList();
                return given.Count == 0 ? (double?)null : given.Average();
            })
            .ToArray();

    private static double? Mean(double?[] scores)
    {
        var have = scores.Where(v => v is not null).Select(v => v!.Value).ToList();
        return have.Count == 0 ? null : have.Average();
    }
}

/// <summary>A rating sent for a criterion the GM has since removed. The page that sent it is out
/// of date, which is not the same as a request that never made sense: it is answered 409.</summary>
public sealed class CriteriaChangedException()
    : Exception("The scouting criteria were changed. Your page has the new ones now.");

/// <summary>
/// The scouting criteria: what scouts rate a longlist player on. The GM chooses them (Settings
/// > Scouting): renames them, adds more, removes some, changes their order.
///
/// The hub's code knows five, fixed, as five columns of scout_ratings. Those five are still
/// stored there, untouched, and the hub's own code still writes them. A criterion the GM adds
/// is stored by the server (server_scout_scores). Every combined score is worked out here,
/// over whichever criteria are in use, and put over the hub's numbers in each reply (see
/// LeftOutRatings.Rescore).
///
/// Removing a criterion only puts it aside: it leaves the pages and the numbers, and its
/// ratings stay for when it is brought back. "Delete for good" is the one thing here that
/// destroys ratings, and it can only be done to a criterion already removed.
/// </summary>
public static class ScoutCriteria
{
    public const int MaxActive = 8;
    public const int MaxLabel = 40;
    public const int MinShort = 2, MaxShort = 4;

    /// <summary>The columns of scout_ratings an original criterion may name. A column's name is
    /// placed in SQL only after being found here, wherever it was read from.</summary>
    private static readonly Dictionary<string, Func<ScoutSheet, long?>> HubColumns = new()
    {
        ["possession"] = s => s.Possession,
        ["def_rotations"] = s => s.DefRotations,
        ["off_rotations"] = s => s.OffRotations,
        ["personality"] = s => s.Personality,
        ["decision_making"] = s => s.DecisionMaking,
    };

    // Changes to the list take turns, so two at once cannot both pass a limit.
    private static readonly object Turn = new();

    // ---- reading ----

    private const string Columns =
        "key AS Key, label AS Label, short AS Short, position AS Position, hub_column AS HubColumn, "
        + "archived_at AS ArchivedAt, archived_by_name AS ArchivedByName";

    /// <summary>Every criterion: those in use first, in their order, then the removed ones, newest removal first.</summary>
    public static IReadOnlyList<Criterion> All(SqliteConnection connection)
        => connection.Query<Criterion>(
            $"""
            SELECT {Columns} FROM server_scout_criteria
            ORDER BY archived_at IS NOT NULL, CASE WHEN archived_at IS NULL THEN position END, archived_at DESC, key;
            """).ToList();

    /// <summary>The criteria in use, in the order every screen shows them.</summary>
    public static IReadOnlyList<Criterion> Active(SqliteConnection connection)
        => All(connection).Where(c => c.IsActive).ToList();

    /// <summary>
    /// A short name for one arrangement of the criteria in use: their keys, order and names. A
    /// page compares it with the one it drew from to know its rows are out of date.
    /// </summary>
    public static string Rev(IEnumerable<Criterion> active)
    {
        var text = string.Join("\n", active.Select(c => $"{c.Key}\t{c.Label}\t{c.Short}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 6).ToLowerInvariant();
    }

    /// <summary>The criteria as a page is sent them: what to call each, and the key to rate it by.</summary>
    public static object[] View(IEnumerable<Criterion> active)
        => active.Select(c => (object)new { key = c.Key, label = c.Label, @short = c.Short }).ToArray();

    /// <summary>
    /// Every scout's sheet on a franchise's longlist (or, with no franchise, every sheet there
    /// is), in the order the hub reads them: the order matters to the last digit of a score.
    /// </summary>
    public static List<RatedSheet> Sheets(SqliteConnection connection, string? franchise, IReadOnlyList<Criterion> all)
    {
        // The hub's own query (LonglistRepository.List), word for word, so the rows come in its order.
        var hub = franchise is null
            ? connection.Query<ScoutSheet>(
                """
                SELECT sr.entry_id AS EntryId, sr.scout AS Scout,
                       COALESCE(sc.display_name, sr.scout) AS ScoutName, sr.possession AS Possession,
                       sr.def_rotations AS DefRotations, sr.off_rotations AS OffRotations,
                       sr.personality AS Personality, sr.decision_making AS DecisionMaking,
                       sr.note AS Note
                FROM scout_ratings sr
                LEFT JOIN scouts sc ON sc.scout = sr.scout
                ORDER BY ScoutName;
                """).ToList()
            : connection.Query<ScoutSheet>(
                """
                SELECT sr.entry_id AS EntryId, sr.scout AS Scout,
                       COALESCE(sc.display_name, sr.scout) AS ScoutName, sr.possession AS Possession,
                       sr.def_rotations AS DefRotations, sr.off_rotations AS OffRotations,
                       sr.personality AS Personality, sr.decision_making AS DecisionMaking,
                       sr.note AS Note
                FROM scout_ratings sr
                JOIN longlist_entries le ON le.entry_id = sr.entry_id
                LEFT JOIN scouts sc ON sc.scout = sr.scout
                WHERE le.franchise_name = @franchiseName
                ORDER BY ScoutName;
                """, new { franchiseName = franchise }).ToList();

        var added = all.Any(c => c.HubColumn is null)
            ? connection.Query<(long EntryId, string Scout, string Criterion, long Value)>(
                    "SELECT entry_id, scout, criterion, value FROM server_scout_scores;")
                .ToLookup(r => (r.EntryId, r.Scout))
            : null;
        var active = all.Where(c => c.IsActive).ToList();

        return hub.Select(s =>
        {
            var values = new Dictionary<string, long>();
            foreach (var c in all)
                if (c.HubColumn is { } column && HubColumns.TryGetValue(column, out var read) && read(s) is { } number)
                    values[c.Key] = number;
            if (added is not null)
                foreach (var score in added[(s.EntryId, s.Scout)])
                    values[score.Criterion] = score.Value;
            return new RatedSheet
            {
                EntryId = s.EntryId, Scout = s.Scout, ScoutName = s.ScoutName, Note = s.Note,
                Values = values,
                Ratings = active.Select(c => values.TryGetValue(c.Key, out var v) ? v : (long?)null).ToArray(),
            };
        }).ToList();
    }

    /// <summary>One scout's numbers for each of their sheets, in the criteria in use: what the
    /// scouting page shows a person of their own work.</summary>
    public static Dictionary<long, long?[]> Mine(SqliteConnection connection, string scout, IReadOnlyList<Criterion> active)
    {
        var hub = connection.Query<ScoutSheet>(
            """
            SELECT entry_id AS EntryId, scout AS Scout, possession AS Possession, def_rotations AS DefRotations,
                   off_rotations AS OffRotations, personality AS Personality, decision_making AS DecisionMaking
            FROM scout_ratings WHERE scout = @scout;
            """, new { scout }).ToList();
        var added = connection.Query<(long EntryId, string Criterion, long Value)>(
                "SELECT entry_id, criterion, value FROM server_scout_scores WHERE scout = @scout;", new { scout })
            .ToLookup(r => r.EntryId);
        return hub.ToDictionary(s => s.EntryId, s => active.Select(c =>
            c.HubColumn is { } column
                ? HubColumns.TryGetValue(column, out var read) ? read(s) : null
                : added[s.EntryId].Where(a => a.Criterion == c.Key).Select(a => (long?)a.Value).FirstOrDefault()).ToArray());
    }

    /// <summary>How many ratings each criterion holds, and from how many scouts: what the GM is
    /// told before removing or deleting one.</summary>
    public static Dictionary<string, (int Ratings, int Scouts)> Counts(SqliteConnection connection)
        => Counts(connection, All(connection));

    /// <summary>The same, for a list of criteria already read: every one of them is in the
    /// answer, whatever has been deleted since the list was read.</summary>
    public static Dictionary<string, (int Ratings, int Scouts)> Counts(SqliteConnection connection, IReadOnlyList<Criterion> all)
    {
        var counts = all.ToDictionary(c => c.Key, _ => (Ratings: 0, Scouts: 0));
        var scouts = all.ToDictionary(c => c.Key, _ => new HashSet<string>());
        foreach (var sheet in Sheets(connection, null, all))
            foreach (var key in sheet.Values.Keys)
            {
                if (!counts.TryGetValue(key, out var n)) continue;   // a score whose criterion was deleted for good
                scouts[key].Add(sheet.Scout);
                counts[key] = (n.Ratings + 1, scouts[key].Count);
            }
        return counts;
    }

    // ---- rating ----

    /// <summary>
    /// Sets, or with a null clears, one scout's rating in one criterion. An original criterion's
    /// rating is written by the hub's own code to the hub's own column, as it always was.
    /// </summary>
    /// <exception cref="CriteriaChangedException">The criterion has been removed.</exception>
    /// <exception cref="ArgumentException">There never was such a criterion.</exception>
    public static void SetRating(SqliteConnection connection, long entryId, string scout, string key, long? value)
    {
        var criterion = Find(connection, key);
        if (criterion is null)
        {
            if (WasDeleted(connection, key)) throw new CriteriaChangedException();
            throw new ArgumentException($"Unknown category '{key}'.", "category");
        }
        if (!criterion.IsActive) throw new CriteriaChangedException();
        if (value is < LonglistRepository.MinRating or > LonglistRepository.MaxRating)
            throw new ArgumentOutOfRangeException(nameof(value), value,
                $"A rating is {LonglistRepository.MinRating} to {LonglistRepository.MaxRating}.");

        if (criterion.HubColumn is not null)
        {
            LonglistRepository.SetRating(connection, entryId, scout, key, value);
            return;
        }

        var now = DateTime.UtcNow.ToString("O");
        using var tx = connection.BeginTransaction();
        // The scout's sheet on this player, made if this is the first thing they entered: the
        // note, "rated at" and leaving a rating out all hang on that row.
        connection.Execute(
            """
            INSERT INTO scout_ratings (entry_id, scout, updated_at) VALUES (@entryId, @scout, @now)
            ON CONFLICT(entry_id, scout) DO UPDATE SET updated_at = excluded.updated_at;
            """, new { entryId, scout, now }, tx);
        if (value is null)
            connection.Execute(
                "DELETE FROM server_scout_scores WHERE entry_id = @entryId AND scout = @scout AND criterion = @key;",
                new { entryId, scout, key }, tx);
        else
            connection.Execute(
                """
                INSERT INTO server_scout_scores (entry_id, scout, criterion, value, updated_at)
                VALUES (@entryId, @scout, @key, @value, @now)
                ON CONFLICT(entry_id, scout, criterion) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                """, new { entryId, scout, key, value, now }, tx);
        tx.Commit();
    }

    /// <summary>Why a rating in this criterion cannot be taken, for a page that asks before
    /// writing: "gone" (removed or deleted: the page is out of date), "unknown", or null.</summary>
    public static string? WhyNot(SqliteConnection connection, string? key)
    {
        if (string.IsNullOrEmpty(key)) return "unknown";
        if (Find(connection, key) is { } criterion) return criterion.IsActive ? null : "gone";
        return WasDeleted(connection, key) ? "gone" : "unknown";
    }

    private static Criterion? Find(SqliteConnection connection, string key, SqliteTransaction? tx = null)
        => connection.QuerySingleOrDefault<Criterion>(
            $"SELECT {Columns} FROM server_scout_criteria WHERE key = @key;", new { key }, tx);

    private static bool WasDeleted(SqliteConnection connection, string key)
        => connection.ExecuteScalar<long>("SELECT count(*) FROM server_scout_criteria_trash WHERE key = @key;", new { key }) > 0;

    // ---- the GM's changes ----

    /// <summary>The name, tidied: trimmed, with any run of spaces made one. Or why it cannot be used.</summary>
    public static (string? Label, string? Problem) CheckLabel(string? label)
    {
        var text = string.Join(' ', (label ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) return (null, "Give the criterion a name.");
        if (text.Any(c => char.IsControl(c) || Unseen(c))) return (null, "That name has characters that cannot be shown.");
        // Something of it has to be seen: a letter, a number, a sign or an emoji. Read a whole
        // character at a time, so an emoji (two halves to a char) counts as the sign it is.
        if (!text.EnumerateRunes().Any(r => Rune.IsLetterOrDigit(r) || Rune.IsNumber(r) || Rune.IsSymbol(r) || Rune.IsPunctuation(r)))
            return (null, "Give the criterion a name.");
        if (new StringInfo(text).LengthInTextElements > MaxLabel || text.Length > MaxLabel * 2)
            return (null, $"Keep the name to {MaxLabel} characters.");
        return (text, null);
    }

    /// <summary>Characters that show nothing, or turn the text after them around: the zero-width
    /// space, the direction marks and overrides, the word joiner and the byte-order mark. The
    /// joiners that emoji and some scripts are written with (U+200C, U+200D) are not among them.</summary>
    private static bool Unseen(char c)
        => c is '​' or '‎' or '‏' or (>= '‪' and <= '‮') or '⁠' or (>= '⁦' and <= '⁩') or '﻿';

    /// <summary>The short name the cards use, in capitals. Or why it cannot be used.</summary>
    public static (string? Short, string? Problem) CheckShort(string? @short)
    {
        var text = (@short ?? "").Trim().ToUpperInvariant();
        if (text.Length < MinShort || text.Length > MaxShort || !text.All(char.IsLetterOrDigit))
            return (null, $"The short name is {MinShort} to {MaxShort} letters or digits.");
        return (text, null);
    }

    /// <summary>A short name from the full one that no criterion in use has: its first three
    /// letters ("Possession" gives POS), or failing that two and a digit.</summary>
    public static string SuggestShort(string label, IEnumerable<string> taken)
    {
        var used = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var letters = new string(label.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (letters.Length < 2) letters = (letters + "CR")[..2];
        var first = letters[..Math.Min(3, letters.Length)];
        if (!used.Contains(first)) return first;
        // The first letters of each word next ("Defensive awareness" gives DA).
        var initials = new string(label.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.FirstOrDefault(char.IsLetterOrDigit)).Where(c => c != default).Take(MaxShort).ToArray()).ToUpperInvariant();
        if (initials.Length >= MinShort && !used.Contains(initials)) return initials;
        for (var n = 2; n < 100; n++)
        {
            var numbered = letters[..2] + n.ToString(CultureInfo.InvariantCulture);
            if (numbered.Length <= MaxShort && !used.Contains(numbered)) return numbered;
        }
        return first;
    }

    public sealed record Change(bool Ok, string? Problem = null, string? Key = null,
        string? ArchivedMatch = null, string? MatchLabel = null, int Ratings = 0, int Scouts = 0);

    /// <summary>
    /// Adds a criterion at the end. Nobody has a rating in it, so every player is unrated there.
    /// When the name is that of a removed criterion, nothing is added unless
    /// <paramref name="fresh"/>: the answer names the removed one, so the GM can bring that
    /// back with its ratings instead.
    /// </summary>
    public static Change Add(SqliteConnection connection, string? label, string? @short, bool fresh)
    {
        lock (Turn)
        {
            var (name, problem) = CheckLabel(label);
            if (problem is not null) return new Change(false, problem);
            var all = All(connection);
            var active = all.Where(c => c.IsActive).ToList();
            if (active.Count >= MaxActive)
                return new Change(false, $"There can be {MaxActive} criteria at most. Remove one first.");
            if (active.Any(c => Same(c.Label, name!)))
                return new Change(false, $"There is already a criterion called {name}.");

            if (!fresh && all.FirstOrDefault(c => !c.IsActive && Same(c.Label, name!)) is { } removed)
            {
                var held = Counts(connection)[removed.Key];
                return new Change(false, ArchivedMatch: removed.Key, MatchLabel: removed.Label, Ratings: held.Ratings, Scouts: held.Scouts);
            }

            string? code;
            if (string.IsNullOrWhiteSpace(@short)) code = SuggestShort(name!, active.Select(c => c.Short));
            else
            {
                (code, problem) = CheckShort(@short);
                if (problem is not null) return new Change(false, problem);
            }
            if (active.Any(c => Same(c.Short, code!)))
                return new Change(false, $"There is already a criterion with the short name {code}.");

            var key = "c_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            connection.Execute(
                """
                INSERT INTO server_scout_criteria (key, label, short, position, created_at)
                VALUES (@key, @name, @code, @position, @now);
                """, new { key, name, code, position = active.Count == 0 ? 0 : active.Max(c => c.Position) + 1, now = Now() });
            return new Change(true, Key: key);
        }
    }

    /// <summary>Changes what a criterion in use is called. Its key, and so every rating in it, stays.</summary>
    public static Change Rename(SqliteConnection connection, string key, string? label, string? @short)
    {
        lock (Turn)
        {
            if (Find(connection, key) is not { IsActive: true } criterion)
                return new Change(false, "That criterion is not in use any more.");
            var (name, problem) = CheckLabel(label ?? criterion.Label);
            if (problem is not null) return new Change(false, problem);
            var (code, shortProblem) = CheckShort(@short ?? criterion.Short);
            if (shortProblem is not null) return new Change(false, shortProblem);

            var others = Active(connection).Where(c => c.Key != key).ToList();
            if (others.Any(c => Same(c.Label, name!)))
                return new Change(false, $"There is already a criterion called {name}.");
            if (others.Any(c => Same(c.Short, code!)))
                return new Change(false, $"There is already a criterion with the short name {code}.");

            connection.Execute(
                "UPDATE server_scout_criteria SET label = @name, short = @code, updated_at = @now WHERE key = @key;",
                new { key, name, code, now = Now() });
            return new Change(true, Key: key);
        }
    }

    /// <summary>Removes a criterion from use. Its ratings are kept, out of sight and out of every number.</summary>
    public static Change Archive(SqliteConnection connection, string key, string? byName)
    {
        lock (Turn)
        {
            if (Find(connection, key) is not { IsActive: true })
                return new Change(false, "That criterion is not in use any more.");
            if (Active(connection).Count <= 1)
                return new Change(false, "This is the only criterion left, and scouts need at least one. Add another first.");
            using var tx = connection.BeginTransaction();
            connection.Execute(
                "UPDATE server_scout_criteria SET archived_at = @now, archived_by_name = @byName, updated_at = @now WHERE key = @key;",
                new { key, byName, now = Now() }, tx);
            Renumber(connection, tx);
            tx.Commit();
            return new Change(true, Key: key);
        }
    }

    /// <summary>Brings a removed criterion back, at the end, with every rating it held.</summary>
    public static Change Restore(SqliteConnection connection, string key)
    {
        lock (Turn)
        {
            if (Find(connection, key) is not { IsActive: false } criterion)
                return new Change(false, "That criterion is not among the removed ones any more.");
            var active = Active(connection);
            if (active.Count >= MaxActive)
                return new Change(false, $"There can be {MaxActive} criteria at most. Remove one first.");
            if (active.Any(c => Same(c.Label, criterion.Label)))
                return new Change(false, $"There is a criterion called {criterion.Label} in use. Rename that one first.");
            if (active.Any(c => Same(c.Short, criterion.Short)))
                return new Change(false, $"A criterion in use has the short name {criterion.Short} too. Give that one another short name first.");
            connection.Execute(
                """
                UPDATE server_scout_criteria
                SET archived_at = NULL, archived_by_name = NULL, updated_at = @now, position = @position
                WHERE key = @key;
                """, new { key, now = Now(), position = active.Count == 0 ? 0 : active.Max(c => c.Position) + 1 });
            return new Change(true, Key: key);
        }
    }

    /// <summary>
    /// Deletes a removed criterion and every rating in it. The one change here that cannot be
    /// undone from a page, so what goes is written to server_scout_criteria_trash first.
    /// </summary>
    public static Change Delete(SqliteConnection connection, string key, string? byName)
    {
        lock (Turn)
        {
            if (Find(connection, key) is not { } criterion)
                return new Change(false, "That criterion is already gone.");
            if (criterion.IsActive)
                return new Change(false, "Remove the criterion first. Only a removed one can be deleted for good.");

            using var tx = connection.BeginTransaction();
            IEnumerable<object> held;
            string? column = null;
            if (criterion.HubColumn is { } named)
            {
                // Found in the fixed list before it goes anywhere near a statement.
                column = HubColumns.Keys.FirstOrDefault(c => c == named)
                    ?? throw new InvalidOperationException("That criterion's ratings cannot be found.");
                held = connection.Query<(long EntryId, string Scout, long Value)>(
                        $"SELECT entry_id, scout, {column} FROM scout_ratings WHERE {column} IS NOT NULL;", transaction: tx)
                    .Select(r => (object)new { entryId = r.EntryId, scout = r.Scout, value = r.Value });
            }
            else
            {
                held = connection.Query<(long EntryId, string Scout, long Value)>(
                        "SELECT entry_id, scout, value FROM server_scout_scores WHERE criterion = @key;", new { key }, tx)
                    .Select(r => (object)new { entryId = r.EntryId, scout = r.Scout, value = r.Value });
            }
            var ratings = held.ToList();
            connection.Execute(
                """
                INSERT INTO server_scout_criteria_trash (key, label, short, hub_column, deleted_at, deleted_by_name, ratings_json)
                VALUES (@key, @label, @code, @column, @now, @byName, @json);
                """,
                new { key, label = criterion.Label, code = criterion.Short, column = criterion.HubColumn, now = Now(), byName,
                      json = JsonSerializer.Serialize(ratings) }, tx);

            if (column is not null)
                connection.Execute($"UPDATE scout_ratings SET {column} = NULL WHERE {column} IS NOT NULL;", transaction: tx);
            else
                connection.Execute("DELETE FROM server_scout_scores WHERE criterion = @key;", new { key }, tx);
            connection.Execute("DELETE FROM server_scout_criteria WHERE key = @key;", new { key }, tx);
            tx.Commit();
            return new Change(true, Key: key, Ratings: ratings.Count);
        }
    }

    /// <summary>Puts the criteria in use in a new order. <paramref name="keys"/> must be exactly
    /// the ones in use: a list made from an out-of-date page is refused rather than half applied.</summary>
    public static Change Reorder(SqliteConnection connection, IReadOnlyList<string>? keys)
    {
        lock (Turn)
        {
            var active = Active(connection).Select(c => c.Key).ToList();
            if (keys is null || keys.Count != active.Count || keys.Distinct().Count() != keys.Count || keys.Any(k => !active.Contains(k)))
                return new Change(false, "The criteria were changed meanwhile. Look at the list again and try once more.");
            using var tx = connection.BeginTransaction();
            for (var i = 0; i < keys.Count; i++)
                connection.Execute("UPDATE server_scout_criteria SET position = @i, updated_at = @now WHERE key = @key;",
                    new { i, key = keys[i], now = Now() }, tx);
            tx.Commit();
            return new Change(true);
        }
    }

    // The criteria in use numbered 0, 1, 2… again in their order, after one has left.
    private static void Renumber(SqliteConnection connection, SqliteTransaction tx)
    {
        var keys = connection.Query<string>(
            "SELECT key FROM server_scout_criteria WHERE archived_at IS NULL ORDER BY position, key;", transaction: tx).ToList();
        for (var i = 0; i < keys.Count; i++)
            connection.Execute("UPDATE server_scout_criteria SET position = @i WHERE key = @key;", new { i, key = keys[i] }, tx);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Now() => DateTime.UtcNow.ToString("O");

    /// <summary>The Settings section's list: the criteria in use, the removed ones, and how many
    /// ratings each holds.</summary>
    public static object State(SqliteConnection connection)
    {
        // Read once: a criterion deleted for good between two reads would be in one and not
        // the other.
        var all = All(connection);
        var counts = Counts(connection, all);
        var active = all.Where(c => c.IsActive).ToList();
        object One(Criterion c) => new
        {
            key = c.Key, label = c.Label, @short = c.Short, original = c.HubColumn is not null,
            ratings = counts[c.Key].Ratings, scouts = counts[c.Key].Scouts,
            removedAt = c.ArchivedAt, removedBy = c.ArchivedByName,
        };
        return new
        {
            criteria = active.Select(One),
            removed = all.Where(c => !c.IsActive).Select(One),
            rev = Rev(active),
            max = MaxActive, maxLabel = MaxLabel, minShort = MinShort, maxShort = MaxShort,
        };
    }
}
