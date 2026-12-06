using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>One entry on the Scheduler, as the page is sent it.</summary>
public sealed record ScheduleEvent(
    long Id, string Kind, string? Title, string? Team, string? Opponent, string Audience,
    IReadOnlyList<string> Tiers, string FirstDay, string LastDay, IReadOnlyList<int>? Weekdays,
    string? Start, string? End, string Notes, long? TryoutSessionId,
    string CreatedBy, string CreatedAt, string? UpdatedBy, string? UpdatedAt);

/// <summary>One of the franchise's teams, with its tier.</summary>
public sealed class ScheduleTeam
{
    public string Team { get; set; } = "";
    public string Tier { get; set; } = "";
    public long TierId { get; set; }
}

/// <summary>A day the franchise plays, with each of its teams' games that day.</summary>
public sealed record ScheduleMatchDay(
    string Date, string Label, string MatchDay, int? MatchDayNum, bool Preseason, string Season,
    IReadOnlyList<ScheduleGame> Games);

public sealed record ScheduleGame(string Team, string Tier, string Opponent);

/// <summary>What the page sends to add or change an entry. Seen is the entry's updatedAt (or
/// createdAt) as the page was sent it, so a change made by someone else since is not overwritten.</summary>
public sealed record ScheduleInput(
    long? Id, string? Kind, string? Title, string? Team, string? Opponent, string? Audience,
    List<string>? Tiers, string? FirstDay, string? LastDay, List<int>? Weekdays,
    string? Start, string? End, string? Notes, string? Seen);

/// <summary>
/// The Scheduler: the franchise's scrims, tryouts, combines and other dates, beside its match
/// days. For the GM and AGMs; who may ask is decided at the endpoint.
///
/// Every time is Eastern and the same for everyone, kept as the wall-clock time it was typed
/// in ("19:30"). Match days are read from the season's schedule and never stored here. A
/// tryout made in Tryouts is linked to its session: its name and tier are the session's.
/// </summary>
public static partial class Schedule
{
    public static readonly string[] Kinds = ["scrim", "tryout", "combine", "other"];
    public const int MaxDays = 62;          // the longest an entry may run
    public const int MaxRange = 120;        // the most days the page may ask for at once
    public const int MaxTitle = 80, MaxNotes = 1000, MaxOpponent = 80;

    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d$")]
    private static partial Regex TimeOfDay();

    /// <summary>Today, in the East, where every time on the Scheduler is.</summary>
    public static string TodayEastern(DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, Eastern())).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static TimeZoneInfo Eastern()
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("ET", TimeSpan.FromHours(-5), "ET", "ET");
    }

    public static bool IsDay(string? s) => DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static DateOnly Day(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The franchise's teams, highest tier first.</summary>
    public static IReadOnlyList<ScheduleTeam> Teams(SqliteConnection connection, string franchise)
        => connection.Query<ScheduleTeam>(
            """
            SELECT tm.name AS Team, t.name AS Tier, t.tier_id AS TierId
            FROM teams tm
            JOIN franchises f ON f.franchise_id = tm.franchise_id
            JOIN tiers t ON t.tier_id = tm.tier_id
            WHERE f.franchise_name = @franchise COLLATE NOCASE AND tm.name IS NOT NULL
            ORDER BY t.rank_order;
            """, new { franchise }).ToList();

    private sealed class FixtureRow
    {
        public string PlayedOn { get; set; } = "";
        public string MatchDay { get; set; } = "";
        public int? MatchDayNum { get; set; }
        public long IsPreseason { get; set; }
        public string Tier { get; set; } = "";
        public long? TierNum { get; set; }
        public string Season { get; set; } = "";
        public string Team { get; set; } = "";
        public string Opponent { get; set; } = "";
    }

    /// <summary>
    /// Every day in the range the franchise plays, from the season's schedule. A season that has
    /// ended keeps its own (see <see cref="OffSeason.KeepFixtures"/>); what has been saved under
    /// its name since is next season's, and is shown too, on its own dates. A team is the
    /// franchise's by its name; its tier is the one the schedule gives, as tiers move between
    /// seasons.
    /// </summary>
    public static IReadOnlyList<ScheduleMatchDay> MatchDays(SqliteConnection connection, string franchise, string from, string to)
    {
        var rows = connection.Query<FixtureRow>(
            """
            WITH own(team) AS (
                SELECT tm.name FROM teams tm JOIN franchises f ON f.franchise_id = tm.franchise_id
                WHERE f.franchise_name = @franchise COLLATE NOCASE AND tm.name IS NOT NULL
                UNION
                SELECT team FROM standings WHERE franchise = @franchise COLLATE NOCASE),
            fx AS (
                SELECT season, tier, tier_num, match_day, match_day_num, is_preseason, played_on, team, opponent
                FROM server_season_fixtures
                UNION ALL
                SELECT f.season, f.tier, f.tier_num, f.match_day, f.match_day_num, f.is_preseason, f.played_on, f.team, f.opponent
                FROM season_fixtures f
                WHERE NOT EXISTS (SELECT 1 FROM server_season_fixtures k
                                  WHERE k.season = f.season COLLATE NOCASE AND k.played_on = f.played_on
                                    AND k.team = f.team COLLATE NOCASE))
            SELECT played_on AS PlayedOn, match_day AS MatchDay, match_day_num AS MatchDayNum,
                   is_preseason AS IsPreseason, tier AS Tier, tier_num AS TierNum, season AS Season,
                   team AS Team, opponent AS Opponent
            FROM fx
            WHERE played_on BETWEEN @from AND @to
              AND EXISTS (SELECT 1 FROM own o WHERE o.team = fx.team COLLATE NOCASE)
            ORDER BY played_on, COALESCE(tier_num, 99), tier;
            """, new { franchise, from, to }).ToList();

        // Tiers ranked as the league ranks them, for when the schedule gives no number.
        var rank = connection.Query<(string Name, long Rank)>("SELECT name, rank_order FROM tiers;")
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Rank, StringComparer.OrdinalIgnoreCase);

        return rows.GroupBy(r => r.PlayedOn)
            .Select(day =>
            {
                var first = day.First();
                var preseason = first.IsPreseason != 0;
                var label = preseason
                    ? Regex.Replace(first.MatchDay, "^Preseason", "Pre", RegexOptions.IgnoreCase)
                    : first.MatchDayNum is { } n ? $"MD {n}" : first.MatchDay;
                var games = day
                    .GroupBy(r => r.Team, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                    .OrderBy(r => rank.TryGetValue(r.Tier, out var k) ? k : 99)
                    .Select(r => new ScheduleGame(r.Team, r.Tier, r.Opponent)).ToList();
                return new ScheduleMatchDay(day.Key, label, first.MatchDay, first.MatchDayNum, preseason, first.Season, games);
            }).ToList();
    }

    private sealed class Row
    {
        public long EventId { get; set; }
        public string Kind { get; set; } = "";
        public string? Title { get; set; }
        public string? Team { get; set; }
        public string? Opponent { get; set; }
        public string Audience { get; set; } = "all";
        public string? Tiers { get; set; }
        public string FirstDay { get; set; } = "";
        public string LastDay { get; set; } = "";
        public string? Weekdays { get; set; }
        public string? StartTime { get; set; }
        public string? EndTime { get; set; }
        public string? Notes { get; set; }
        public long? TryoutSessionId { get; set; }
        public string? SessionName { get; set; }
        public string? SessionTier { get; set; }
        public long SessionGone { get; set; }
        public string? CreatedByName { get; set; }
        public string CreatedAt { get; set; } = "";
        public string? UpdatedByName { get; set; }
        public string? UpdatedAt { get; set; }
    }

    private const string Select =
        """
        SELECT e.event_id AS EventId, e.kind AS Kind, e.title AS Title, e.team AS Team, e.opponent AS Opponent,
               e.audience AS Audience, e.tiers AS Tiers, e.first_day AS FirstDay, e.last_day AS LastDay,
               e.weekdays AS Weekdays, e.start_time AS StartTime, e.end_time AS EndTime, e.notes AS Notes,
               e.tryout_session_id AS TryoutSessionId, s.name AS SessionName, s.tier AS SessionTier,
               CASE WHEN e.tryout_session_id IS NOT NULL AND s.session_id IS NULL THEN 1 ELSE 0 END AS SessionGone,
               e.created_by_name AS CreatedByName, e.created_at AS CreatedAt,
               e.updated_by_name AS UpdatedByName, e.updated_at AS UpdatedAt
        FROM server_schedule_events e
        LEFT JOIN tryout_sessions s ON s.session_id = e.tryout_session_id
        """;

    private static ScheduleEvent View(Row r)
    {
        var linked = r.TryoutSessionId is not null;
        var tiers = linked
            ? (string.IsNullOrWhiteSpace(r.SessionTier) ? [] : new List<string> { r.SessionTier! })
            : (r.Tiers ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var audience = linked ? (tiers.Count > 0 ? "tiers" : "all") : r.Audience;
        IReadOnlyList<int>? weekdays = string.IsNullOrEmpty(r.Weekdays) ? null : r.Weekdays.Select(c => c - '0').ToList();
        return new ScheduleEvent(
            r.EventId, r.Kind, linked ? r.SessionName ?? r.Title : r.Title, r.Team, r.Opponent, audience,
            tiers, r.FirstDay, r.LastDay, weekdays, r.StartTime, r.EndTime, r.Notes ?? "", r.TryoutSessionId,
            r.CreatedByName ?? "someone", r.CreatedAt, r.UpdatedByName, r.UpdatedAt);
    }

    /// <summary>Every entry on any day of the range. A tryout whose session has gone is left out.</summary>
    public static IReadOnlyList<ScheduleEvent> Range(SqliteConnection connection, string franchise, string from, string to)
        => connection.Query<Row>(
                Select + "\n" + """
                 WHERE e.franchise_name = @franchise COLLATE NOCASE AND e.deleted_at IS NULL
                   AND e.first_day <= @to AND e.last_day >= @from
                 ORDER BY e.first_day, COALESCE(e.start_time, ''), e.event_id;
                 """, new { franchise, from, to })
            .Where(r => r.SessionGone == 0).Select(View).ToList();

    /// <summary>One entry, deleted or not.</summary>
    public static ScheduleEvent? Get(SqliteConnection connection, string franchise, long id)
        => connection.Query<Row>(Select + " WHERE e.event_id = @id AND e.franchise_name = @franchise COLLATE NOCASE;", new { id, franchise })
            .Select(View).FirstOrDefault();



    /// <summary>The checked, tidied form of what the page sent, or why it cannot be saved.</summary>
    public sealed record Checked(
        string Kind, string? Title, string? Team, string? Opponent, string Audience, string? Tiers,
        string FirstDay, string LastDay, string? Weekdays, string? Start, string? End, string? Notes);

    /// <summary>Checks an entry against the rules each kind has. A clash with a match day or
    /// another entry is never a reason to refuse: the page warns, and the person decides.</summary>
    public static (Checked? Ok, string? Problem) Check(SqliteConnection connection, string franchise, ScheduleInput input, bool linkedTryout = false)
    {
        var kind = (input.Kind ?? "").Trim().ToLowerInvariant();
        if (!Kinds.Contains(kind)) return (null, "Pick what kind of entry this is.");

        var notes = Trim(input.Notes);
        if (notes?.Length > MaxNotes) return (null, "Those notes are too long.");
        if (!IsDay(input.FirstDay)) return (null, "Pick a date.");
        var first = input.FirstDay!;
        var start = Trim(input.Start);
        var end = Trim(input.End);
        if (start is not null && !TimeOfDay().IsMatch(start)) return (null, "That start time isn't a time of day.");
        if (end == "00:00") end = "24:00";   // until midnight
        if (end is not null && end != "24:00" && !TimeOfDay().IsMatch(end)) return (null, "That end time isn't a time of day.");

        if (kind == "scrim")
        {
            var team = Teams(connection, franchise)
                .FirstOrDefault(t => string.Equals(t.Team, Trim(input.Team), StringComparison.OrdinalIgnoreCase));
            if (team is null) return (null, "Pick which of your teams is playing.");
            if (start is null) return (null, "Give the scrim a start time.");
            var opponent = Trim(input.Opponent);
            if (opponent?.Length > MaxOpponent) return (null, "That opponent's name is too long.");
            return (new Checked(kind, null, team.Team, opponent, "tiers", team.Tier, first, first, null, start, null, notes), null);
        }

        var title = Trim(input.Title);
        if (title?.Length > MaxTitle) return (null, "That title is too long.");
        if (title is null && kind != "tryout") return (null, "Give it a title.");
        if ((start is null) != (end is null)) return (null, "Give both a start and an end time, or tick All day.");
        if (start is not null && end == start) return (null, "The end time must be after the start.");
        // An end before the start would run into the next day, which an entry can't do yet.
        if (start is not null && string.CompareOrdinal(end, start) < 0) return (null, "An entry can't run past midnight ET. End it at 12 AM.");

        var tierNames = Team.FranchiseTiers(connection).Select(t => t.Name).ToList();
        var audience = (input.Audience ?? "all").Trim().ToLowerInvariant();
        if (audience is not ("all" or "staff" or "tiers")) return (null, "Pick who it is for.");
        var tiers = audience == "tiers"
            ? (input.Tiers ?? []).Select(t => tierNames.FirstOrDefault(n => string.Equals(n, t?.Trim(), StringComparison.OrdinalIgnoreCase)))
                .Where(t => t is not null).Distinct().ToList()
            : [];
        if (audience == "tiers" && tiers.Count == 0 && !linkedTryout) return (null, "Pick at least one tier.");

        if (kind == "tryout")
        {
            if (!linkedTryout && tiers.Count != 1) return (null, "A tryout is for one tier.");
            if (start is null) return (null, "Give the tryout a start and an end time.");
            return (new Checked(kind, title, null, null, "tiers", tiers.FirstOrDefault(), first, first, null, start, end, notes), null);
        }

        var last = string.IsNullOrWhiteSpace(input.LastDay) ? first : input.LastDay!.Trim();
        if (!IsDay(last)) return (null, "Pick a last day.");
        var span = Day(last).DayNumber - Day(first).DayNumber;
        if (span < 0) return (null, "The last day can't be before the first.");
        if (span >= MaxDays) return (null, $"An entry can run for {MaxDays} days at most.");

        string? weekdays = null;
        if (span > 0 && input.Weekdays is { Count: > 0 } chosen)
        {
            var days = chosen.Where(d => d is >= 1 and <= 7).Distinct().Order().ToList();
            if (days.Count == 0) return (null, "Pick at least one day of the week.");
            // Some day in the range has to be one of them, or the entry would never show.
            var any = Enumerable.Range(0, span + 1).Any(i => days.Contains(Iso(Day(first).AddDays(i))));
            if (!any) return (null, "None of those days of the week fall between the first and last day.");
            if (days.Count < 7) weekdays = string.Concat(days);
        }
        return (new Checked(kind, title, null, null, audience, tiers.Count > 0 ? string.Join('|', tiers) : null,
            first, last, weekdays, start, end, notes), null);
    }

    private static int Iso(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Adds an entry. Returns its id.</summary>
    public static long Add(SqliteConnection connection, string franchise, Checked c, Member by, long? tryoutSessionId = null)
        => connection.ExecuteScalar<long>(
            """
            INSERT INTO server_schedule_events
                (franchise_name, kind, title, team, opponent, audience, tiers, first_day, last_day, weekdays,
                 start_time, end_time, notes, tryout_session_id, created_by, created_by_name, created_at)
            VALUES (@franchise, @Kind, @Title, @Team, @Opponent, @Audience, @Tiers, @FirstDay, @LastDay, @Weekdays,
                    @Start, @End, @Notes, @session, @by, @name, @now);
            SELECT last_insert_rowid();
            """, new
            {
                franchise, c.Kind, c.Title, c.Team, c.Opponent, c.Audience, c.Tiers, c.FirstDay, c.LastDay, c.Weekdays,
                c.Start, c.End, c.Notes, session = tryoutSessionId, by = by.DiscordId, name = by.DisplayName,
                now = DateTime.UtcNow.ToString("O"),
            });

    /// <summary>Changes an entry. A linked tryout keeps its link and its tier (the session's).
    /// Given what the page saw, it changes nothing if the entry has changed since. Returns
    /// whether it was changed.</summary>
    public static bool Update(SqliteConnection connection, string franchise, long id, Checked c, Member by, string? seen = null)
        => connection.Execute(
            """
            UPDATE server_schedule_events
            SET kind = @Kind, title = @Title, team = @Team, opponent = @Opponent,
                audience = CASE WHEN tryout_session_id IS NULL THEN @Audience ELSE audience END,
                tiers = CASE WHEN tryout_session_id IS NULL THEN @Tiers ELSE tiers END,
                first_day = @FirstDay, last_day = @LastDay, weekdays = @Weekdays,
                start_time = @Start, end_time = @End, notes = @Notes,
                updated_by = @by, updated_by_name = @name, updated_at = @now
            WHERE event_id = @id AND franchise_name = @franchise COLLATE NOCASE AND deleted_at IS NULL
              AND (@seen IS NULL OR COALESCE(updated_at, created_at) = @seen);
            """, new
            {
                id, franchise, c.Kind, c.Title, c.Team, c.Opponent, c.Audience, c.Tiers, c.FirstDay, c.LastDay, c.Weekdays,
                c.Start, c.End, c.Notes, by = by.DiscordId, name = by.DisplayName, now = DateTime.UtcNow.ToString("O"), seen,
            }) > 0;

    /// <summary>An entry as it is stored, for checking a change to it against.</summary>
    public sealed class Stored
    {
        public string Kind { get; set; } = "";
        public long? TryoutSessionId { get; set; }
        public long SessionGone { get; set; }
        public string Stamp { get; set; } = "";       // when it was last changed (or made)
        public string? ChangedBy { get; set; }        // who last changed it
    }

    /// <summary>An entry that is on the Scheduler, as stored, or null if it isn't.</summary>
    public static Stored? Find(SqliteConnection connection, string franchise, long id)
        => connection.Query<Stored>(
            """
            SELECT e.kind AS Kind, e.tryout_session_id AS TryoutSessionId,
                   CASE WHEN e.tryout_session_id IS NOT NULL AND s.session_id IS NULL THEN 1 ELSE 0 END AS SessionGone,
                   COALESCE(e.updated_at, e.created_at) AS Stamp, e.updated_by_name AS ChangedBy
            FROM server_schedule_events e
            LEFT JOIN tryout_sessions s ON s.session_id = e.tryout_session_id
            WHERE e.event_id = @id AND e.franchise_name = @franchise COLLATE NOCASE AND e.deleted_at IS NULL;
            """, new { id, franchise }).FirstOrDefault();

    /// <summary>Why a change is refused when someone else changed the entry first.</summary>
    public static string ChangedSince(string? by)
        => $"{(string.IsNullOrWhiteSpace(by) ? "Someone" : by)} changed this entry since you opened it. Close it and open it again to see their change.";

    /// <summary>A session renamed in Tryouts changes its entry here, so an edit opened before
    /// the rename doesn't put the old name back.</summary>
    public static void SessionRenamed(SqliteConnection connection, long sessionId, Member by)
        => connection.Execute(
            """
            UPDATE server_schedule_events SET updated_by = @by, updated_by_name = @name, updated_at = @now
            WHERE tryout_session_id = @sessionId AND deleted_at IS NULL;
            """, new { sessionId, by = by.DiscordId, name = by.DisplayName, now = DateTime.UtcNow.ToString("O") });

    /// <summary>Whether an entry is a Tryouts session's (deleted with the session, not here).</summary>
    public static long? LinkedSession(SqliteConnection connection, string franchise, long id)
        => connection.ExecuteScalar<long?>(
            "SELECT tryout_session_id FROM server_schedule_events WHERE event_id = @id AND franchise_name = @franchise COLLATE NOCASE;",
            new { id, franchise });

    public static bool Exists(SqliteConnection connection, string franchise, long id, bool deleted)
        => connection.ExecuteScalar<long>(
            $"SELECT COUNT(*) FROM server_schedule_events WHERE event_id = @id AND franchise_name = @franchise COLLATE NOCASE AND deleted_at IS {(deleted ? "NOT " : "")}NULL;",
            new { id, franchise }) > 0;

    /// <summary>Marks an entry deleted, so Undo can bring it back.</summary>
    public static bool Delete(SqliteConnection connection, string franchise, long id)
        => connection.Execute(
            "UPDATE server_schedule_events SET deleted_at = @now WHERE event_id = @id AND franchise_name = @franchise COLLATE NOCASE AND deleted_at IS NULL AND tryout_session_id IS NULL;",
            new { id, franchise, now = DateTime.UtcNow.ToString("O") }) > 0;

    public static bool Restore(SqliteConnection connection, string franchise, long id)
        => connection.Execute(
            "UPDATE server_schedule_events SET deleted_at = NULL WHERE event_id = @id AND franchise_name = @franchise COLLATE NOCASE AND deleted_at IS NOT NULL;",
            new { id, franchise }) > 0;

    // ---- tryout sessions ----

    /// <summary>Sets (or changes) the day and times of a Tryouts session, which puts it on the
    /// Scheduler. Returns the entry's id, or why not.</summary>
    public static (long? Id, string? Problem) SetTryoutTime(
        SqliteConnection connection, string franchise, long sessionId, string? date, string? start, string? end, Member by)
    {
        var found = connection.Query<(string Name, string? Tier)>(
            "SELECT name, tier FROM tryout_sessions WHERE session_id = @sessionId AND franchise_name = @franchise COLLATE NOCASE;",
            new { sessionId, franchise }).ToList();
        if (found.Count == 0) return (null, "That tryout session no longer exists.");
        var session = found[0];

        var existing = connection.ExecuteScalar<long?>(
            "SELECT event_id FROM server_schedule_events WHERE tryout_session_id = @sessionId;", new { sessionId });
        var input = new ScheduleInput(existing, "tryout", session.Name, null, null, "tiers",
            session.Tier is { } t ? [t] : [], date, date, null, start, end, null, null);
        var (ok, problem) = Check(connection, franchise, input, linkedTryout: true);
        if (ok is null) return (null, problem);

        if (existing is { } id)
        {
            // Notes typed on the Scheduler stay; only the day and times change, and the entry
            // comes back if it had been deleted.
            connection.Execute(
                """
                UPDATE server_schedule_events
                SET first_day = @FirstDay, last_day = @FirstDay, start_time = @Start, end_time = @End, deleted_at = NULL,
                    updated_by = @by, updated_by_name = @name, updated_at = @now
                WHERE event_id = @id;
                """, new { id, ok.FirstDay, ok.Start, ok.End, by = by.DiscordId, name = by.DisplayName, now = DateTime.UtcNow.ToString("O") });
            return (id, null);
        }
        return (Add(connection, franchise, ok, by, sessionId), null);
    }

    /// <summary>The day and times of each dated session, by session id.</summary>
    public static IReadOnlyDictionary<long, (long EventId, string Date, string? Start, string? End)> SessionTimes(SqliteConnection connection, string franchise)
        => connection.Query<(long SessionId, long EventId, string Date, string? Start, string? End)>(
                """
                SELECT tryout_session_id, event_id, first_day, start_time, end_time FROM server_schedule_events
                WHERE tryout_session_id IS NOT NULL AND deleted_at IS NULL AND franchise_name = @franchise COLLATE NOCASE;
                """, new { franchise })
            .ToDictionary(r => r.SessionId, r => (r.EventId, r.Date, r.Start, r.End));

    /// <summary>A session deleted in Tryouts leaves the Scheduler with it.</summary>
    public static void ForgetSession(SqliteConnection connection, long sessionId)
        => connection.Execute("DELETE FROM server_schedule_events WHERE tryout_session_id = @sessionId;", new { sessionId });
}
