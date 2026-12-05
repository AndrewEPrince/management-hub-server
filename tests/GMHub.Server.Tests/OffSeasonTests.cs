using Dapper;

namespace GMHub.Server.Tests;

public class OffSeasonTests : IDisposable
{
    private readonly TempServer _server = new();

    /// <summary>The Contracts sheet and the Tier Maker, as a sync reads them into the pool.</summary>
    private const string Sheet = """
        INSERT INTO player_pool (rsc_id, player_name, franchise_name, team_name, contract_status, contract_length, is_captain, effective_mmr, synced_at) VALUES
            ('R1', 'Last Season',   'Art Club', 'Pixels', 'Rostered',             1, 1, 1500, 'now'),
            ('R2', 'Another Year',  'Art Club', 'Pixels', 'Rostered',             2, 0, 1480, 'now'),
            ('R3', 'On IR',         'Art Club', 'Pixels', 'Inactive Reserve',     1, 0, 1400, 'now'),
            ('R4', 'Pat Perm',      NULL,       NULL,     'Permanent Free Agent', 0, 0, 1250, 'now'),
            ('R5', 'Wendy Waiting', NULL,       NULL,     'Perm FA in Waiting.',  0, 0, 1240, 'now'),
            ('R6', 'Retired Rita',  'Art Club', 'Pixels', 'Rostered',             2, 0, NULL, 'now'),
            ('R7', 'Gone Gary',     NULL,       NULL,     'Free Agent',           0, 0, NULL, 'now'),
            ('R8', 'Leaving Lou',   'Art Club', 'Kirin',  'Rostered',             1, 0, NULL, 'now'),
            ('R9', 'Other Olly',    'Buggin',   'Widows', 'Rostered',             1, 0, 1300, 'now');
        UPDATE player_pool SET current_mmr = COALESCE(effective_mmr, 1350);
        """;

    public OffSeasonTests()
    {
        ServerDb.Upgrade(_server.Paths);
        using var db = _server.Open();
        db.Execute(Sheet);
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('current_season', 'S27');");
        // S27 has been played: it has results.
        db.Execute("INSERT INTO standings (season, season_num, tier, team, synced_at) VALUES ('S27', 27, 'Elite', 'Pixels', 'now');");
        // The Off season box, checked.
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('tiermaker_outdated', 'false');");
    }

    public void Dispose() => _server.Dispose();

    private string Cs => _server.Paths.ConnectionString;

    /// <summary>A sync: the pool rebuilt from the sheets, then the off season applied.</summary>
    private string? Sync(string? alsoOnTheSheet = null)
    {
        using (var db = _server.Open())
        {
            db.Execute("DELETE FROM player_pool;");
            db.Execute(Sheet);
            if (alsoOnTheSheet is not null) db.Execute(alsoOnTheSheet);
        }
        return OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: true);
    }

    /// <summary>The draft page's quick read: the sheet's franchise, team and status put back on
    /// everyone still in the pool, but not their contract length.</summary>
    private void DraftPageRead(string? alsoOnTheSheet = null)
    {
        using var db = _server.Open();
        db.Execute("""
            UPDATE player_pool SET franchise_name = 'Art Club', team_name = 'Pixels', contract_status = 'Rostered' WHERE rsc_id = 'R1';
            UPDATE player_pool SET franchise_name = 'Art Club', team_name = 'Pixels', contract_status = 'Inactive Reserve' WHERE rsc_id = 'R3';
            UPDATE player_pool SET contract_status = 'Permanent Free Agent' WHERE rsc_id = 'R4';
            UPDATE player_pool SET franchise_name = 'Buggin', team_name = 'Widows', contract_status = 'Rostered' WHERE rsc_id = 'R9';
            """);
        if (alsoOnTheSheet is not null) db.Execute(alsoOnTheSheet);
    }

    private (string? Franchise, string? Team, string? Status, long? Length, long Captain)? Player(string id)
    {
        using var db = _server.Open();
        return db.QuerySingleOrDefault<(string?, string?, string?, long?, long)?>(
            "SELECT franchise_name, team_name, contract_status, contract_length, is_captain FROM player_pool WHERE rsc_id = @id;", new { id });
    }

    private IReadOnlyList<ExpiringPlayer> Expiring(string franchise = "Art Club")
    {
        using var db = _server.Open();
        return OffSeason.Expiring(db, franchise).Players;
    }

    [Fact]
    public void InTheOffSeason_TheLastSeasonOfAContractRunsOut_AndTheRestCountDown()
    {
        Assert.Null(Sync());

        Assert.Equal((null, null, "Free Agent", 0L, 0L), Player("R1"));      // and no longer captain
        Assert.Equal((null, null, "Free Agent", 0L, 0L), Player("R3"));
        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 0L), Player("R2"));
    }

    [Fact]
    public void InTheOffSeason_PermanentFreeAgentsAreDraftEligible_ButNotThoseStillWaiting()
    {
        Sync();

        Assert.Equal("Draft Eligible", Player("R4")!.Value.Status);
        Assert.Equal("Perm FA in Waiting.", Player("R5")!.Value.Status);
    }

    [Fact]
    public void InTheOffSeason_NobodyWithoutAnEffectiveMmrIsLeft()
    {
        Sync();

        Assert.Null(Player("R6"));
        Assert.Null(Player("R7"));
        using var db = _server.Open();
        Assert.Equal(6, db.ExecuteScalar<long>("SELECT COUNT(*) FROM player_pool;"));
    }

    [Fact]
    public void DuringTheSeason_NothingChanges()
    {
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);

        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 1L), Player("R1"));
        Assert.Equal("Permanent Free Agent", Player("R4")!.Value.Status);
        Assert.NotNull(Player("R7"));
    }

    /// <summary>Applied again and again — every sync, and the draft page's every read — the
    /// contracts still count down only the once.</summary>
    [Fact]
    public void AppliedAgain_NothingIsCountedDownTwice()
    {
        Sync();
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: false);   // Contracts failed
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: true);    // or a sync's mid-way pass
        Sync();

        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 0L), Player("R2"));
        Assert.Equal((null, null, "Free Agent", 0L, 0L), Player("R1"));
    }

    /// <summary>Until a sync has read Contracts, the pool could be anything — so nothing is
    /// taken from it, and nothing changed.</summary>
    [Fact]
    public void WithoutAFreshReadOfContracts_NoBaselineIsTaken()
    {
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: false);

        Assert.Equal(("Art Club", "Pixels", "Rostered", 2L, 0L), Player("R2"));
        Assert.Empty(Expiring());
    }

    /// <summary>A contract signed in the off season is the league's own: it is left as the
    /// sheet has it, even for a player whose old contract was running out.</summary>
    [Fact]
    public void ANewContractIsLeftAsTheSheetHasIt()
    {
        Sync();
        // R1 re-signed with Buggin for two seasons; R2 moved to another of Art Club's teams.
        Sync(alsoOnTheSheet: """
            UPDATE player_pool SET franchise_name = 'Buggin', team_name = 'Widows', contract_length = 2 WHERE rsc_id = 'R1';
            UPDATE player_pool SET team_name = 'Kirin', contract_length = 3 WHERE rsc_id = 'R2';
            """);

        Assert.Equal(("Buggin", "Widows", "Rostered", 2L, 1L), Player("R1"));
        Assert.Equal(("Art Club", "Kirin", "Rostered", 3L, 0L), Player("R2"));
        // And R1 is no longer one of Art Club's expiring contracts.
        Assert.DoesNotContain(Expiring(), e => e.RscId == "R1");
    }

    /// <summary>The draft page's quick read puts the sheet's franchise and status back on
    /// everyone. Putting the off season back afterwards undoes exactly that.</summary>
    [Fact]
    public void AfterTheDraftPagesRead_TheOffSeasonIsPutBack()
    {
        Sync();
        DraftPageRead();
        OffSeason.Reapply(Cs);

        Assert.Equal((null, null, "Free Agent", 0L, 0L), Player("R1"));
        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 0L), Player("R2"));
        Assert.Equal("Draft Eligible", Player("R4")!.Value.Status);
        Assert.Equal(4, Expiring().Count);
    }

    /// <summary>The draft page files anyone newly signed to the franchise as a pick. Its read
    /// makes the franchise's own expiring players look signed, so they are taken back out —
    /// but a real pick, and anyone it was already following, stay.</summary>
    [Fact]
    public void AfterTheDraftPagesRead_ExpiringPlayersAreNotPicks()
    {
        Sync();
        using (var db = _server.Open())
            db.Execute("""
                INSERT INTO draft_invites (rsc_id, franchise_name, player_name, first_seen, is_pick) VALUES
                    ('R2', 'Art Club', 'Another Year', 'then', 0),
                    ('R3', 'Art Club', 'On IR', 'then', 0);
                """);
        using (var db = _server.Open())
        {
            var before = OffSeason.TrackedInvites(db, "Art Club");
            DraftPageRead();
            // What the draft page then does: everyone signed to the franchise it was not
            // following is a new pick — R1 (only looking signed) and R4 (really drafted).
            db.Execute("""
                UPDATE player_pool SET franchise_name = 'Art Club', team_name = 'Pixels', contract_status = 'Rostered', contract_length = 2 WHERE rsc_id = 'R4';
                INSERT INTO draft_invites (rsc_id, franchise_name, player_name, first_seen, is_pick) VALUES
                    ('R1', 'Art Club', 'Last Season', 'now', 1),
                    ('R4', 'Art Club', 'Pat Perm', 'now', 1);
                """);

            Assert.Equal(1, OffSeason.AfterDraftPoll(Cs, "Art Club", before));
        }

        using var after = _server.Open();
        Assert.Equal(["R2", "R3", "R4"], after.Query<string>("SELECT rsc_id FROM draft_invites ORDER BY rsc_id;"));
        Assert.Equal(("Art Club", "Pixels", "Rostered", 2L, 0L), Player("R4"));
    }

    /// <summary>A Tier Maker that failed, or came back with no MMRs, must not empty the pool.</summary>
    [Fact]
    public void WhenTheTierMakerDidNotGiveMmrs_NobodyIsTakenOut()
    {
        var said = Sync(alsoOnTheSheet: "UPDATE player_pool SET effective_mmr = NULL;");

        Assert.NotNull(said);
        Assert.NotNull(Player("R7"));
    }

    /// <summary>Once the sheets are for the next season, their contracts are the league's: the
    /// off season stops counting them down, and nothing is shown as expiring.</summary>
    [Fact]
    public void OnceTheSheetsMoveToTheNextSeason_ContractsAreLeftAlone()
    {
        Sync();
        using (var db = _server.Open()) db.Execute("UPDATE app_settings SET value = 'S28' WHERE key = 'current_season';");
        var said = Sync();

        Assert.NotNull(said);
        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 1L), Player("R1"));
        Assert.Equal(("Art Club", "Pixels", "Rostered", 2L, 0L), Player("R2"));
        Assert.Empty(Expiring());
        using var after = _server.Open();
        Assert.False(OffSeason.CountedDown(after));
    }

    [Fact]
    public void ContractsAreCountedDown_OnlyOnceASyncHasTakenTheBaseline()
    {
        using (var db = _server.Open()) Assert.False(OffSeason.CountedDown(db));
        Sync();
        using (var db = _server.Open()) Assert.True(OffSeason.CountedDown(db));
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);
        using (var db = _server.Open()) Assert.False(OffSeason.CountedDown(db));
    }

    // ---- who was on the roster with an expiring contract ----

    [Fact]
    public void TheFranchisesExpiringContractsAreKept_WithTheTeamTheyWereOn()
    {
        Sync();

        var ending = Expiring();
        Assert.Equal(["R1", "R3", "R6", "R8"], ending.Select(e => e.RscId).Order());
        Assert.All(ending.Where(e => e.RscId != "R8"), e => Assert.Equal("Pixels", e.TeamName));
        Assert.Equal("Inactive Reserve", ending.Single(e => e.RscId == "R3").FormerStatus);

        // Still in the pool, as a free agent, so returning; Lou had no effective MMR and is
        // gone from the pool, so he is leaving, and his MMR is the one recorded.
        Assert.Equal(1, ending.Single(e => e.RscId == "R1").Returning);
        var lou = ending.Single(e => e.RscId == "R8");
        Assert.Equal((0L, "Kirin", 1350.0), (lou.Returning, lou.TeamName, lou.Mmr));

        // Another franchise's are kept too, but are theirs.
        Assert.Equal("R9", Assert.Single(Expiring("Buggin")).RscId);

        // Run out: no seasons left.
        Assert.All(ending.Where(e => e.RscId != "R6"), e => Assert.Equal(0, e.SeasonsLeft));
    }

    /// <summary>Still under contract, but with no effective MMR, so out of the pool: shown with
    /// the rest who are not on the roster next season, with the season their contract still has.</summary>
    [Fact]
    public void APlayerUnderContractButNotPlaying_IsShownAsLeaving_WithTheirSeasonsLeft()
    {
        Sync();

        Assert.Null(Player("R6"));
        var rita = Expiring().Single(e => e.RscId == "R6");
        Assert.Equal((1L, 0L, "Pixels"), (rita.SeasonsLeft, rita.Returning, rita.TeamName));
    }

    /// <summary>Moving to another of the franchise's teams, or onto Inactive Reserve, is the
    /// same contract, so it still counts down.</summary>
    [Fact]
    public void AMoveWithinTheFranchise_StillCountsDown()
    {
        Sync();
        Sync(alsoOnTheSheet: """
            UPDATE player_pool SET team_name = 'Kirin' WHERE rsc_id = 'R2';
            UPDATE player_pool SET contract_status = 'Inactive Reserve' WHERE rsc_id = 'R1';
            """);

        Assert.Equal(("Art Club", "Kirin", "Rostered", 1L, 0L), Player("R2"));
        Assert.Equal((null, null, "Free Agent", 0L, 0L), Player("R1"));
        Assert.Contains(Expiring(), e => e.RscId == "R1");
    }

    /// <summary>However the draft page came to file an expiring player as a pick — for a moment
    /// in a sync the pool shows them signed — they are taken back out. A real pick, with a
    /// round, and the players it was following before, stay.</summary>
    [Fact]
    public void ExpiringPlayersAreTakenOutOfTheDraftPagesPicks()
    {
        Sync();
        using var db = _server.Open();
        db.Execute("""
            INSERT INTO draft_invites (rsc_id, franchise_name, player_name, first_seen, is_pick, round) VALUES
                ('R1', 'Art Club', 'Last Season',  'now',  1, NULL),
                ('R3', 'Art Club', 'On IR',        'then', 0, NULL),
                ('R8', 'Art Club', 'Leaving Lou',  'now',  1, 2),
                ('R2', 'Art Club', 'Another Year', 'now',  1, NULL);
            """);

        Assert.Equal(1, OffSeason.DropFromPicks(db, "Art Club"));
        Assert.Equal(["R2", "R3", "R8"], db.Query<string>("SELECT rsc_id FROM draft_invites ORDER BY rsc_id;"));
    }

    [Fact]
    public void ASecondSyncKeepsTheSameExpiringContracts_EvenWhenContractsFails()
    {
        Sync();
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: false);

        Assert.Equal(4, Expiring().Count);
        using var db = _server.Open();
        Assert.Equal("S27", OffSeason.Expiring(db, "Art Club").Season);
    }

    // ---- the Season screen: the season that ended, as it was ----

    /// <summary>The season that ended, as its own sheets have it: two of Pixels' players played,
    /// one has an MMR on that season's RPV sheet, and the schedule is out for it and the next.</summary>
    private void SeasonSheets()
    {
        using var db = _server.Open();
        db.Execute("""
            INSERT INTO player_stats (rsc_id, season, tier_id, player_name, team, games_played, wins, losses, goals, synced_at) VALUES
                ('R1', 'S27', 1, 'Last Season',  'Pixels', 20, 12, 8, 30, 'now'),
                ('R2', 'S27', 1, 'Another Year', 'Pixels', 18, 10, 8, 20, 'now');
            INSERT INTO player_season_mmr (rsc_id, season, mmr, synced_at) VALUES ('R1', 'S27', 1455, 'now');
            INSERT INTO season_fixtures (season, tier, match_day, match_day_num, played_on, team, opponent, synced_at) VALUES
                ('S27', 'Elite', 'Match Day 1', 1, '2026-09-01', 'Pixels', 'Widows', 'now'),
                ('S28', 'Elite', 'Match Day 1', 1, '2027-01-12', 'Pixels', 'Kirin',  'now');
            """);
    }

    private SeasonSchedule.Answer Season(string season, bool now = false)
    {
        using var db = _server.Open();
        return SeasonSchedule.For(db, season, "Elite", "Pixels", now);
    }

    /// <summary>The off season makes the pool look like next season, but the Season screen
    /// still shows the season that ended with the squad it had: those whose contract ran out
    /// and those left out of the pool included, played first, with that season's MMR.</summary>
    [Fact]
    public void TheSeasonScreen_ShowsTheSeasonThatEnded_WithItsSquadAsItWas()
    {
        Sync();
        SeasonSheets();

        var squad = Season("S27").Players;
        Assert.Equal(["R1", "R2", "R3", "R6"], squad.Select(p => p.RscId));
        var (r1, r6) = (squad.Single(p => p.RscId == "R1"), squad.Single(p => p.RscId == "R6"));
        Assert.Equal((20L, 1455L, 0L), (r1.GamesPlayed!.Value, r1.Mmr!.Value, r1.FromRoster));   // the season's own MMR
        Assert.Equal((1350L, 1L), (r6.Mmr!.Value, r6.FromRoster));                          // the one the baseline recorded
    }

    /// <summary>Current Rosters asks for the squads as they are now: next season's.</summary>
    [Fact]
    public void CurrentRosters_StillShowsTheSquadAsItIsNow()
    {
        Sync();
        SeasonSheets();

        Assert.Equal(["R2"], Season("S27", now: true).Players.Select(p => p.RscId));
    }

    /// <summary>During the season, and once the sheets are on the next season, the squads are
    /// the hub's own: the pool's for the current season, whoever played for a past one.</summary>
    [Fact]
    public void OutsideTheOffSeason_TheSquadsAreTheHubsOwn()
    {
        SeasonSheets();
        using (var db = _server.Open()) db.Execute("UPDATE app_settings SET value = 'true' WHERE key = 'tiermaker_outdated';");
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);
        Assert.Equal(["R1", "R2", "R3", "R6"], Season("S27").Players.Select(p => p.RscId).Order());

        using (var db = _server.Open()) db.Execute("UPDATE app_settings SET value = 'false' WHERE key = 'tiermaker_outdated';");
        Sync();
        using (var db = _server.Open()) db.Execute("UPDATE app_settings SET value = 'S28' WHERE key = 'current_season';");
        Assert.Equal(["R1", "R2"], Season("S27").Players.Select(p => p.RscId));
    }

    /// <summary>A season's schedule is its own when it is held; otherwise the newest, as the
    /// hub has it.</summary>
    [Fact]
    public void TheScheduleIsTheChosenSeasons()
    {
        Sync();
        SeasonSheets();

        var ended = Season("S27");
        Assert.Equal(("S27", "Widows"), (ended.FixtureSeason, Assert.Single(ended.Fixtures).Opponent));
        Assert.Equal(("S28", "Kirin"), (Season("S28").FixtureSeason, Assert.Single(Season("S28").Fixtures).Opponent));
        Assert.Equal("S28", Season("S26").FixtureSeason);
    }

    /// <summary>In the off season the hub saves next season's schedule under the old season's
    /// name. The season that ended keeps the schedule it had when the off season began.</summary>
    [Fact]
    public void TheSeasonThatEnded_KeepsItsSchedule_WhenNextSeasonsIsSavedUnderItsName()
    {
        SeasonSheets();
        Sync();
        using (var db = _server.Open())
            db.Execute("""
                DELETE FROM season_fixtures WHERE season = 'S27';
                INSERT INTO season_fixtures (season, tier, match_day, match_day_num, played_on, team, opponent, synced_at) VALUES
                    ('S27', 'Elite', 'Match Day 1', 1, '2099-01-12', 'Pixels', 'Kirin', 'now');
                """);
        Sync();

        var ended = Season("S27");
        Assert.Equal(("S27", "Widows"), (ended.FixtureSeason, Assert.Single(ended.Fixtures).Opponent));
    }

    /// <summary>A season with match days still to come has not ended: the box checked during
    /// it counts nothing down, keeps no schedule, and says why.</summary>
    [Fact]
    public void ASeasonStillBeingPlayed_IsNotCountedDown()
    {
        using (var db = _server.Open())
            db.Execute("""
                INSERT INTO season_fixtures (season, tier, match_day, match_day_num, played_on, team, opponent, synced_at) VALUES
                    ('S27', 'Elite', 'Match Day 1', 1, '2099-01-12', 'Pixels', 'Kirin', 'now');
                """);

        Assert.NotNull(Sync());
        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 1L), Player("R1"));
        Assert.NotNull(Player("R6"));
        Assert.Empty(Expiring());
        using var after = _server.Open();
        Assert.Equal(0, after.ExecuteScalar<long>("SELECT COUNT(*) FROM server_offseason_baseline;"));
        Assert.Equal(0, after.ExecuteScalar<long>("SELECT COUNT(*) FROM server_season_fixtures;"));
    }

    /// <summary>A season with no results has not been played — the box checked again once the
    /// sheets are on the next season — so nothing is counted down.</summary>
    [Fact]
    public void ASeasonWithNoResults_IsNotCountedDown()
    {
        using (var db = _server.Open()) db.Execute("UPDATE app_settings SET value = 'S28' WHERE key = 'current_season';");

        Assert.NotNull(Sync());
        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 1L), Player("R1"));
        using var after = _server.Open();
        Assert.Equal(0, after.ExecuteScalar<long>("SELECT COUNT(*) FROM server_offseason_baseline;"));
    }

    /// <summary>A pick the draft page filed before the off season began was a real signing, and
    /// may carry the GM's ticks: it stays, even once the player's contract has run out.</summary>
    [Fact]
    public void APickFiledBeforeTheOffSeason_IsKept()
    {
        using (var db = _server.Open())
            db.Execute("""
                INSERT INTO draft_invites (rsc_id, franchise_name, player_name, first_seen, is_pick, invited, joined) VALUES
                    ('R1', 'Art Club', 'Last Season', '2026-10-01T12:00:00.0000000Z', 1, 1, 1);
                """);
        Sync();

        using var after = _server.Open();
        Assert.Equal(0, OffSeason.DropFromPicks(after, "Art Club"));
        Assert.Equal((1L, 1L), after.QuerySingle<(long, long)>("SELECT invited, joined FROM draft_invites WHERE rsc_id = 'R1';"));
    }

    [Fact]
    public void DuringTheSeason_NothingIsExpiring()
    {
        Sync();
        Assert.NotEmpty(Expiring());

        // The box unchecked, before the next sync: nothing shows already.
        using (var db = _server.Open()) db.Execute("UPDATE app_settings SET value = 'true' WHERE key = 'tiermaker_outdated';");
        Assert.Empty(Expiring());

        // And the next sync forgets them.
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);
        using var after = _server.Open();
        Assert.Equal(0, after.ExecuteScalar<long>("SELECT COUNT(*) FROM server_offseason_baseline;"));
    }
}
