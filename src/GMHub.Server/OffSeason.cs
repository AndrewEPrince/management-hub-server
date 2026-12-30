using Dapper;
using GMHub.App;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>One of the franchise's players who is not on its roster next season: their contract
/// runs out with the season just ended, or they are still under contract but not playing (no
/// effective MMR). With their line for that season: the same fields as a squad row in the hub,
/// so the Current Rosters screen draws them like any other player.</summary>
public sealed class ExpiringPlayer
{
    public string RscId { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public string? TeamName { get; set; }
    public string? FormerStatus { get; set; }
    public long Returning { get; set; }       // 1 while still in the pool: has an effective MMR for next season
    public long SeasonsLeft { get; set; }     // 0 when the contract has run out; more for one still running
    public double? Sbv { get; set; }
    public long? GamesPlayed { get; set; }
    public long? Wins { get; set; }
    public long? Losses { get; set; }
    public double? WinPct { get; set; }
    public long? Goals { get; set; }
    public long? Assists { get; set; }
    public long? Saves { get; set; }
    public double? Idr { get; set; }
    public double? Rpv { get; set; }
    public double? Mmr { get; set; }
    public long FromRoster { get; set; }       // no stat line this season, as the hub's squads say it
    public string? StatTeams { get; set; }
}

/// <summary>The franchise's expiring contracts, and the season they run out with.</summary>
public sealed record ExpiringContracts(bool OffSeason, string? Season, IReadOnlyList<ExpiringPlayer> Players);

/// <summary>
/// What the off season (the Off season box in Settings, which makes the Tier Maker the source)
/// does to the player pool, so it looks like next season rather than the one that ended:
/// <list type="bullet">
/// <item>every signed player's contract counts down a season, and anyone whose contract runs
/// out becomes a free agent, off their team — and is still shown to the GM as expiring;</item>
/// <item>permanent free agents become Draft Eligible (Perm FA in Waiting does not: they are
/// not in the draft);</item>
/// <item>the players the Active Roster Status sheet names take the status it gives them, and
/// any it says are not rostered leave their team (see <see cref="RosterStatus"/>);</item>
/// <item>anyone with no effective MMR in the Tier Maker is left out, as they are not playing
/// next season.</item>
/// </list>
/// The contracts are counted down from a baseline: every signed player's contract as the sheet
/// showed it on the first good sync after the box was checked (server_offseason_baseline). A
/// player is counted down only while the sheet still shows that same contract, so applying this
/// again — after every sync, or after the draft page's quick read of the Contracts tab — changes
/// nothing further, and a contract signed since (a re-signing, a draft pick) is left alone.
/// Once the sheets move on to the next season, it stops.
///
/// Server only: the sync itself is the hub's and is left as it is.
/// </summary>
public static class OffSeason
{
    /// <summary>The hub's own setting behind the Off season box: "false" means the Tier Maker is
    /// current, which is the off season.</summary>
    public const string OutdatedKey = "tiermaker_outdated";

    public static bool IsOn(SqliteConnection connection)
        => SettingsRepository.Get(connection, OutdatedKey) == "false";

    /// <summary>Whether the pool's contracts have been counted down a season: the box is
    /// checked, a sync has taken the baseline, and the sheets are still on that season.</summary>
    public static bool CountedDown(SqliteConnection connection)
        => IsOn(connection) && BaselineSeason(connection) is { } season
           && string.Equals(season, AppConfig.SeasonOn(connection), StringComparison.OrdinalIgnoreCase);

    /// <summary>The season the baseline describes, or null when there is none.</summary>
    public static string? BaselineSeason(SqliteConnection connection, SqliteTransaction? tx = null)
        => connection.ExecuteScalar<string?>("SELECT season FROM server_offseason_baseline LIMIT 1;", transaction: tx);

    /// <summary>
    /// A pool row that still shows the contract the baseline recorded: the same franchise, and a
    /// length that is either the sheet's own or the one already counted down (the draft page's
    /// quick read restores everything but the length). A move to another of the franchise's
    /// teams, or on or off Inactive Reserve, is the same contract; being dropped is not.
    /// </summary>
    private const string Unchanged = """
        b.rsc_id = player_pool.rsc_id
        AND player_pool.franchise_name = b.franchise_name
        AND COALESCE(player_pool.contract_status, '') NOT IN ('Dropped', 'Free Agent')
        AND player_pool.contract_length IN (b.contract_length, MAX(b.contract_length - 1, 0))
        """;

    /// <param name="tierMakerOutdated">The Off season box unchecked.</param>
    /// <param name="contractsJustRead">This sync has just read the Contracts sheet into the pool,
    /// so the pool is the sheet as it is — the only time a baseline may be taken from it.</param>
    /// <param name="tierMakerRead">True when this sync has just read the Tier Maker onto the pool,
    /// false when its turn has passed without that, null when it is not known (part-way through a
    /// sync, or outside one). See <see cref="TierMakerKept"/>.</param>
    /// <returns>Something to add to the sync's warnings, or null.</returns>
    public static string? Apply(string connectionString, bool tierMakerOutdated, bool contractsJustRead, bool? tierMakerRead = null)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var tx = connection.BeginTransaction();

        // During the season everything is as the sheets have it.
        if (tierMakerOutdated)
        {
            connection.Execute("DELETE FROM server_offseason_baseline;", transaction: tx);
            RosterStatus.Forget(connection, tx);
            TierCaps.Forget(connection, tx);
            // In season an elevated scout's tiers are the pool's again (see Elevated.PlayerTier).
            RollingTiers.Forget(connection, tx);
            TierMakerKept.Forget(connection, tx);
            OffSeasonTiers.Forget(connection, tx);
            tx.Commit();
            return null;
        }

        // Next season's caps, from the Tier Maker (see TierCaps). Whatever else is done below:
        // the caps do not wait on the contracts' baseline.
        TierCaps.ApplyTo(connection, tx);

        // The Tier Maker itself: kept after a good read, and put back when this sync could not
        // read it, so the pool is never left as the Contracts sheet's last season.
        if (tierMakerRead == true) TierMakerKept.Keep(connection, tx);
        else if (tierMakerRead == false) TierMakerKept.PutBack(connection, tx);

        var season = AppConfig.SeasonOn(connection);
        var baseline = BaselineSeason(connection, tx);
        if (baseline is null)
        {
            // Nothing is changed until the baseline exists, so a pool just read from the sheet
            // is still exactly the sheet.
            if (!contractsJustRead) { tx.Commit(); return null; }
            // Only a season that has ended can be counted down from. Taken during a season, or
            // once the sheets are on the next one, every contract that ends with it would show as
            // run out, and new signings would be counted down too.
            if (NotEnded(connection, tx, season) is { } notEnded) { tx.Commit(); return notEnded; }
            connection.Execute(
                """
                INSERT OR REPLACE INTO server_offseason_baseline
                    (rsc_id, season, franchise_name, team_name, contract_status, contract_length, is_captain,
                     player_name, tier_id, mmr, taken_at)
                SELECT rsc_id, @season, franchise_name, team_name, contract_status, contract_length, is_captain,
                       player_name, tier_id, current_mmr, @now
                FROM player_pool
                WHERE franchise_name IS NOT NULL AND contract_length >= 1;
                """, new { season, now = DateTime.UtcNow.ToString("O") }, tx);
            baseline = season;
        }
        else if (!string.Equals(baseline, season, StringComparison.OrdinalIgnoreCase))
        {
            // The sheets now describe the next season: its contracts are the league's own, so
            // nothing more is counted down or marked as expiring.
            tx.Commit();
            return $"Off season: the Contracts sheet is now for {season}, so contracts are shown as it has them. "
                + "Uncheck Off season in Settings once the draft is done.";
        }

        KeepFixtures(connection, tx);

        // Ran out with the season just ended: a free agent now, off their team.
        connection.Execute(
            $"""
            UPDATE player_pool
            SET contract_length = 0, contract_status = 'Free Agent',
                franchise_name = NULL, team_name = NULL, is_captain = 0
            WHERE EXISTS (SELECT 1 FROM server_offseason_baseline b WHERE {Unchanged} AND b.contract_length <= 1);
            """, transaction: tx);
        // Another season to go: one fewer than the sheet says.
        connection.Execute(
            $"""
            UPDATE player_pool
            SET contract_length = (SELECT b.contract_length - 1 FROM server_offseason_baseline b WHERE b.rsc_id = player_pool.rsc_id)
            WHERE EXISTS (SELECT 1 FROM server_offseason_baseline b WHERE {Unchanged} AND b.contract_length > 1);
            """, transaction: tx);

        connection.Execute(
            "UPDATE player_pool SET contract_status = 'Draft Eligible' WHERE contract_status = 'Permanent Free Agent';",
            transaction: tx);

        // The league's own word on each player's status, as last read (see RosterStatus). After
        // the countdown, so it has the final say for the players it names.
        RosterStatus.ApplyTo(connection, tx);

        // A Tier Maker that failed to read, or came back without a single effective MMR, says
        // nothing about who is playing. Taking everyone out on its word would empty the pool.
        string? problem = null;
        if (connection.ExecuteScalar<long>("SELECT COUNT(*) FROM player_pool WHERE effective_mmr IS NOT NULL;", transaction: tx) > 0)
            connection.Execute("DELETE FROM player_pool WHERE effective_mmr IS NULL;", transaction: tx);
        else
            problem = "Off season: the Tier Maker gave no effective MMRs, so nobody was left out for not playing.";

        tx.Commit();
        return problem;
    }

    /// <summary>
    /// Puts the off season back after something other than a sync has written the sheet's values
    /// into the pool — the draft page's quick read of the Contracts tab. Changes nothing while
    /// the box is unchecked or before a sync has taken the baseline.
    /// </summary>
    public static void Reapply(string connectionString)
    {
        bool on;
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            on = IsOn(connection);
        }
        if (on) Apply(connectionString, tierMakerOutdated: false, contractsJustRead: false);
    }

    /// <summary>The players the draft page is already following for the franchise, taken before
    /// its quick read so <see cref="AfterDraftPoll"/> can tell what that read added.</summary>
    public static HashSet<string> TrackedInvites(SqliteConnection connection, string franchise)
        => connection.Query<string>("SELECT rsc_id FROM draft_invites WHERE franchise_name = @franchise;", new { franchise })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// After the draft page's quick read of the Contracts tab. That read puts the sheet's
    /// franchise, team and status back on every player — so for a moment the franchise's own
    /// expiring players look signed again, and the draft page files them as new picks. This
    /// puts the off season back and takes those back out.
    /// </summary>
    /// <returns>How many of the read's new picks were only the franchise's own expiring players.</returns>
    public static int AfterDraftPoll(string connectionString, string franchise, IReadOnlySet<string> trackedBefore)
    {
        Reapply(connectionString);

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        // That read also wrote the Contracts sheet's tier, last season's, over the Tier Maker's.
        if (IsOn(connection)) TierMakerKept.PutTiersBack(connection);
        var notPicks = Expiring(connection, franchise).Players
            .Select(p => p.RscId)
            .Where(id => !trackedBefore.Contains(id))
            .ToList();
        var removed = notPicks.Count == 0 ? 0 : connection.Execute(
            "DELETE FROM draft_invites WHERE franchise_name = @franchise AND rsc_id IN @notPicks AND round IS NULL;",
            new { franchise, notPicks });
        return removed + DropFromPicks(connection, franchise);
    }

    /// <summary>
    /// Takes the franchise's expiring players back out of the draft page's picks, however they
    /// got there: the draft page files anyone it sees signed to the franchise, and for a few
    /// seconds of every sync (between reading Contracts and the off season being put back) the
    /// pool shows them signed. Only picks filed since the off season began: one from before was
    /// filed when they really did sign, and may carry the GM's invited and joined ticks. And only
    /// those the draft board has not given a round, which a real pick would have.
    /// </summary>
    /// <returns>How many were taken out.</returns>
    public static int DropFromPicks(SqliteConnection connection, string franchise)
    {
        var ids = Expiring(connection, franchise).Players.Select(p => p.RscId).ToList();
        if (ids.Count == 0) return 0;
        return connection.Execute(
            """
            DELETE FROM draft_invites
            WHERE franchise_name = @franchise AND rsc_id IN @ids AND is_pick = 1 AND round IS NULL
              AND first_seen > (SELECT MIN(taken_at) FROM server_offseason_baseline);
            """,
            new { franchise, ids });
    }

    /// <summary>Why the season the Contracts sheet names has not ended, or null when it has:
    /// it has results, and its schedule has no match day still to come.</summary>
    private static string? NotEnded(SqliteConnection connection, SqliteTransaction tx, string? season)
    {
        if (string.IsNullOrWhiteSpace(season)) return "Off season: the Contracts sheet names no season, so contracts are shown as it has them.";
        if (connection.ExecuteScalar<long>("SELECT COUNT(*) FROM standings WHERE season = @season COLLATE NOCASE;", new { season }, tx) == 0)
            return $"Off season: {season} has no results yet, so it has not ended. Contracts are shown as the sheet has them. "
                + "If the season is over, run a sync again once its results are in. If it has just begun, uncheck Off season in Settings.";
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        if (connection.ExecuteScalar<long>("SELECT COUNT(*) FROM season_fixtures WHERE season = @season COLLATE NOCASE AND played_on > @today;", new { season, today }, tx) > 0)
            return $"Off season: {season}'s schedule still has match days to come, so contracts are shown as the sheet has them. "
                + "If that schedule is already next season's, set Settings back to this season's schedule and sync again.";
        return null;
    }

    /// <summary>
    /// Keeps the schedule of the season that ended (server_season_fixtures), once. The hub
    /// saves the schedule sheet under the season the Contracts sheet names, which in the off
    /// season is still the one that ended, so next season's schedule would be saved over it.
    /// A schedule with a match day after the off season began is already next season's, so it
    /// is not kept as this one's.
    /// </summary>
    public static void KeepFixtures(SqliteConnection connection, SqliteTransaction? tx = null)
        => connection.Execute(
            """
            INSERT INTO server_season_fixtures
                (season, tier, tier_num, conference, match_day, match_day_num, is_preseason, played_on, team, opponent, kept_at)
            SELECT f.season, f.tier, f.tier_num, f.conference, f.match_day, f.match_day_num, f.is_preseason, f.played_on,
                   f.team, f.opponent, @now
            FROM season_fixtures f
            WHERE f.season = (SELECT season FROM server_offseason_baseline LIMIT 1)
              AND NOT EXISTS (SELECT 1 FROM server_season_fixtures k WHERE k.season = f.season)
              AND NOT EXISTS (SELECT 1 FROM season_fixtures g
                              WHERE g.season = f.season
                                AND g.played_on > substr((SELECT MIN(taken_at) FROM server_offseason_baseline), 1, 10));
            """, new { now = DateTime.UtcNow.ToString("O") }, tx);

    /// <summary>A season's schedule for one team as it was kept when the season ended, or null
    /// when none was kept for it.</summary>
    public static IReadOnlyList<FixtureRow>? KeptFixtures(SqliteConnection connection, string season, string team)
    {
        if (connection.ExecuteScalar<long>("SELECT COUNT(*) FROM server_season_fixtures WHERE season = @season COLLATE NOCASE;", new { season }) == 0)
            return null;
        return connection.Query<FixtureRow>(
            """
            SELECT tier AS Tier, tier_num AS TierNum, conference AS Conference,
                   match_day AS MatchDay, match_day_num AS MatchDayNum,
                   is_preseason AS IsPreseason, played_on AS PlayedOn,
                   team AS Team, opponent AS Opponent
            FROM server_season_fixtures
            WHERE season = @season COLLATE NOCASE AND team = @team COLLATE NOCASE
            ORDER BY COALESCE(match_day_num, 9999), match_day;
            """, new { season, team }).ToList();
    }

    /// <summary>
    /// A team's squad in the season that just ended, as it was then — for the Season screen,
    /// which keeps showing that season while the pool looks like the next one. The squad is
    /// everyone the baseline has on the team: those whose contract has run out, and those left
    /// out of the pool, are still on it. Their stats are found the way the hub finds a squad's.
    /// Their MMR is the season's own, from its RPV sheet (the pool's may already be next
    /// season's), or else the one recorded with the baseline.
    ///
    /// Null when the hub's own answer is already the season as it was: during the season,
    /// before a sync has counted the contracts down, for any other season, and once the sheets
    /// have moved on to the next season.
    /// </summary>
    public static IReadOnlyList<StandingsRepository.TeamPlayerRow>? SquadThen(SqliteConnection connection, string season, string team)
    {
        if (!CountedDown(connection) || !string.Equals(season, BaselineSeason(connection), StringComparison.OrdinalIgnoreCase))
            return null;

        return connection.Query<StandingsRepository.TeamPlayerRow>(
            """
            SELECT COALESCE(ps.player_name, b.player_name) AS PlayerName,
                   b.rsc_id AS RscId,
                   COALESCE(ps.sbv, sbv.sbv) AS Sbv,
                   ps.games_played AS GamesPlayed, ps.wins AS Wins, ps.losses AS Losses, ps.win_pct AS WinPct,
                   ps.goals AS Goals, ps.assists AS Assists, ps.saves AS Saves, ps.idr AS Idr, ps.rpv AS Rpv,
                   CAST(ROUND(COALESCE(m.mmr, b.mmr)) AS INTEGER) AS Mmr,
                   CASE WHEN ps.rsc_id IS NULL THEN 1 ELSE 0 END AS FromRoster,
                   ps.team AS StatTeams
            FROM server_offseason_baseline b
            LEFT JOIN player_stats ps
                   ON ps.rsc_id = b.rsc_id AND ps.season = b.season
                  AND instr(lower(' / ' || ps.team || ' / '), lower(' / ' || @team || ' / ')) > 0
            LEFT JOIN sbv_snapshots sbv ON sbv.rsc_id = b.rsc_id AND sbv.season = b.season
            LEFT JOIN player_season_mmr m ON m.rsc_id = b.rsc_id AND m.season = b.season
            WHERE b.team_name = @team COLLATE NOCASE
            ORDER BY COALESCE(ps.games_played, -1) DESC, PlayerName;
            """, new { team }).ToList();
    }

    /// <summary>
    /// The franchise's players who will not be on its roster next season, with their line for
    /// the season the baseline describes: those whose contract runs out with it, and those still
    /// under contract but left out for having no effective MMR, and those the Active Roster
    /// Status sheet says are no longer rostered (see RosterStatus). Anyone signed again since
    /// (anywhere) is no longer expiring. Empty unless it is the off season and the sheets still
    /// describe that season.
    /// </summary>
    public static ExpiringContracts Expiring(SqliteConnection connection, string franchise)
    {
        if (!IsOn(connection)) return new(false, null, []);
        var season = BaselineSeason(connection);
        if (season is null || !string.Equals(season, AppConfig.SeasonOn(connection), StringComparison.OrdinalIgnoreCase))
            return new(true, season, []);

        var freed = RosterStatus.FreedBySheet("b");
        var players = connection.Query<ExpiringPlayer>(
            $"""
            SELECT b.rsc_id AS RscId,
                   COALESCE(ps.player_name, b.player_name) AS PlayerName,
                   b.team_name AS TeamName,
                   b.contract_status AS FormerStatus,
                   CASE WHEN pool.rsc_id IS NULL THEN 0 ELSE 1 END AS "Returning",   -- quoted: RETURNING is a keyword
                   CASE WHEN {freed} THEN 0 ELSE MAX(b.contract_length - 1, 0) END AS SeasonsLeft,   -- the sheet ended it
                   COALESCE(ps.sbv, sbv.sbv) AS Sbv,
                   ps.games_played AS GamesPlayed, ps.wins AS Wins, ps.losses AS Losses, ps.win_pct AS WinPct,
                   ps.goals AS Goals, ps.assists AS Assists, ps.saves AS Saves, ps.idr AS Idr, ps.rpv AS Rpv,
                   COALESCE(pool.current_mmr, b.mmr) AS Mmr,
                   CASE WHEN ps.rsc_id IS NULL THEN 1 ELSE 0 END AS FromRoster,
                   ps.team AS StatTeams
            FROM server_offseason_baseline b
            -- Their stat line for the team they were on, found the way the hub finds a squad's:
            -- the sheet can name several teams on one line ("Forge Defenders / Kirin").
            LEFT JOIN player_stats ps
                   ON ps.rsc_id = b.rsc_id AND ps.season = b.season
                  AND instr(lower(' / ' || ps.team || ' / '), lower(' / ' || b.team_name || ' / ')) > 0
            LEFT JOIN sbv_snapshots sbv ON sbv.rsc_id = b.rsc_id AND sbv.season = b.season
            LEFT JOIN player_pool pool ON pool.rsc_id = b.rsc_id
            WHERE b.franchise_name = @franchise COLLATE NOCASE
              -- Out of contract, under contract but not playing next season (no effective MMR),
              -- or no longer rostered as the league has it
              AND (b.contract_length <= 1 OR pool.rsc_id IS NULL OR {freed})
              AND COALESCE(b.contract_status, '') <> 'Dropped'   -- not on the roster, so not theirs to lose
              AND (pool.rsc_id IS NULL OR pool.franchise_name IS NULL)
            ORDER BY b.team_name, COALESCE(ps.games_played, -1) DESC, PlayerName;
            """, new { franchise }).ToList();
        return new(true, season, players);
    }
}
