using Dapper;
using GMHub.Data.Repositories;
using GMHub.Sync;

namespace GMHub.Server.Tests;

/// <summary>
/// The league's Active Roster Status sheet: read only in the off season, kept, and put on the
/// pool by the off season itself.
/// </summary>
public class RosterStatusTests : IDisposable
{
    private readonly TempServer _server = new();

    /// <summary>The Contracts sheet and the Tier Maker, as a sync reads them into the pool.</summary>
    private const string Pool = """
        INSERT INTO player_pool (rsc_id, player_name, franchise_name, team_name, contract_status, contract_length, is_captain, effective_mmr, synced_at) VALUES
            ('R1', 'Released Ray',  'Art Club', 'Pixels', 'Rostered',         2, 1, 1500, 'now'),
            ('R2', 'Iris IR',       'Art Club', 'Pixels', 'Inactive Reserve', 2, 0, 1480, 'now'),
            ('R3', 'Newly Signed',  NULL,       NULL,     'Free Agent',       0, 0, 1400, 'now'),
            ('R4', 'Nobody Yet',    NULL,       NULL,     NULL,               0, 0, 1250, 'now'),
            ('R5', 'Kept Kim',      'Art Club', 'Kirin',  'Rostered',         3, 0, 1240, 'now'),
            ('R6', 'Gina GM',       'Buggin',   'Widows', 'Rostered',         2, 1, 1300, 'now');
        UPDATE player_pool SET current_mmr = effective_mmr;
        """;

    /// <summary>The sheet: a header, the notes beside it in E and F, and a player not in the pool.</summary>
    private static readonly IReadOnlyList<IReadOnlyList<string>> League =
    [
        ["RSC ID", "Player Name", "Contract Status", "", "Last Updated:", "12/07/2026 01:53:48 EST"],
        ["R1", "Released Ray", "Free Agent", "", "Total Players:", "7"],
        ["R2", "Iris IR", "Rostered", "", "Season:", "27"],
        ["R3", "Newly Signed", "ROSTERED"],
        ["R4", "Nobody Yet", "Draft Eligible"],
        ["R6", "Gina GM", "GM (Unsigned)"],
        ["R9", "Not In Pool", "Permanent Free Agent (Waiting)"],
    ];

    private readonly FakeSheets _sheets = new() { Grid = League };

    public RosterStatusTests()
    {
        ServerDb.Upgrade(_server.Paths);
        using var db = _server.Open();
        db.Execute(Pool);
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('current_season', 'S27');");
        db.Execute("INSERT INTO standings (season, season_num, tier, team, synced_at) VALUES ('S27', 27, 'Elite', 'Pixels', 'now');");
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('tiermaker_outdated', 'false');");   // Off season checked
    }

    public void Dispose() => _server.Dispose();

    private string Cs => _server.Paths.ConnectionString;

    private void Box(bool on)
    {
        using var db = _server.Open();
        SettingsRepository.Set(db, OffSeason.OutdatedKey, on ? "false" : "true");
    }

    private Task<string?> Read() => RosterStatus.ReadAsync(_sheets, Cs);

    /// <summary>A sync, in SyncService's order: the roster status sheet read, the pool rebuilt
    /// from the sheets, the off season put back mid-sync, then applied at the end.</summary>
    private async Task<string?> Sync()
    {
        var problem = await Read();
        using (var db = _server.Open())
        {
            db.Execute("DELETE FROM player_pool;");
            db.Execute(Pool);
        }
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: false);
        return OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: true) ?? problem;
    }

    private (string? Franchise, string? Team, string? Status, long? Length, long Captain)? Player(string id)
    {
        using var db = _server.Open();
        return db.QuerySingleOrDefault<(string?, string?, string?, long?, long)?>(
            "SELECT franchise_name, team_name, contract_status, contract_length, is_captain FROM player_pool WHERE rsc_id = @id;", new { id });
    }

    private long Kept()
    {
        using var db = _server.Open();
        return db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_roster_status;");
    }

    // ---- reading the sheet ----

    [Theory]
    [InlineData("Permanent Free Agent (Waiting)", "Perm FA in Waiting.")]
    [InlineData("permanent free agent (waiting)", "Perm FA in Waiting.")]
    [InlineData("Rostered", "Rostered")]
    [InlineData("free agent", "Free Agent")]
    [InlineData(" Draft Eligible ", "Draft Eligible")]
    [InlineData("gm (unsigned)", "GM (Unsigned)")]
    [InlineData("Inactive Reserve", "Inactive Reserve")]
    [InlineData("BN", "BN")]
    public void TheSheetsStatusesAreSpelledTheHubsWay_AndAnyOtherIsKeptAsWritten(string sheet, string hub)
        => Assert.Equal(hub, RosterStatus.Map(sheet));

    [Fact]
    public void ColumnsAreFoundByTheirHeaders_AndTheNotesBesideThemAreRead()
    {
        var read = RosterStatus.Parse(
        [
            ["Contract Status", "Player Name", "RSC ID", "Last Updated:", "12/07/2026 01:53:48 EST"],
            ["Rostered", "Ann", "R1", "Season:", "27"],
            ["Free Agent", "Bob", "R2"],
            ["", "No Status", "R3"],
            ["Rostered", "Ann Again", "R1"],
        ]);

        Assert.Equal([("R1", "Ann", "Rostered"), ("R2", "Bob", "Free Agent")],
            read.Players.Select(p => (p.RscId, p.PlayerName, p.Status)));
        Assert.Equal(("12/07/2026 01:53:48 EST", "27"), (read.LastUpdated, read.Season));
    }

    [Fact]
    public async Task ItIsReadFromItsOwnTab_AndKeptWithTheSheetsNotes()
    {
        _sheets.Tabs = ["Notes", "Active Roster Status"];

        Assert.Null(await Read());

        Assert.Equal(["'Active Roster Status'"], _sheets.Ranges);
        Assert.All(_sheets.Ids, id => Assert.Equal(RosterStatus.LeagueSheet, id));
        using var db = _server.Open();
        Assert.Equal(6, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_roster_status;"));
        Assert.Equal("Perm FA in Waiting.", db.ExecuteScalar<string>("SELECT status FROM server_roster_status WHERE rsc_id = 'R9';"));
        Assert.Equal(("12/07/2026 01:53:48 EST", "27", 6L),
            db.QuerySingle<(string, string, long)>("SELECT last_updated, season, players FROM server_roster_status_read;"));
    }

    [Fact]
    public async Task NeverSet_TheLeaguesSheetIsRead_ButBlankedItStaysOff()
    {
        using (var db = _server.Open())
        {
            Assert.Equal(RosterStatus.LeagueSheet, RosterStatus.SheetId(db));
            Assert.Equal(RosterStatus.LeagueSheet, SheetLinks.Find(RosterStatus.SheetKey)!.Value(db));
        }
        await Read();
        Assert.Equal(6, Kept());

        using (var db = _server.Open())
        {
            SettingsRepository.Set(db, RosterStatus.SheetKey, "");
            Assert.Null(RosterStatus.SheetId(db));
        }
        _sheets.Ids.Clear();
        Assert.Null(await Read());

        Assert.Empty(_sheets.Ids);
        Assert.Equal(0, Kept());   // and what it said before is no longer used
    }

    [Fact]
    public void ItIsOptional_SoSetupNeverAsksForIt()
    {
        var link = SheetLinks.Find(RosterStatus.SheetKey);
        Assert.NotNull(link);
        Assert.False(link.Required);
        Assert.Equal(RosterStatus.LeagueSheet, link.Default);
    }

    /// <summary>During the season the sheet is never read, and nothing it said before is used.</summary>
    [Fact]
    public async Task WhileTheOffSeasonIsOff_NothingIsReadOrChanged()
    {
        await Read();
        Box(on: false);
        _sheets.Ids.Clear();

        Assert.Null(await Read());
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);

        Assert.Empty(_sheets.Ids);
        Assert.Equal(0, Kept());
        Assert.Equal(("Art Club", "Pixels", "Rostered", 2L, 1L), Player("R1"));
        Assert.Equal(("Buggin", "Widows", "Rostered", 2L, 1L), Player("R6"));
        Assert.Null(Player("R4")!.Value.Status);
    }

    [Fact]
    public async Task AFailedRead_KeepsTheLastGoodOne_AndSaysSo()
    {
        await Read();
        _sheets.Fail = true;

        var said = await Read();

        Assert.NotNull(said);
        Assert.Contains("could not be read", said);
        Assert.Contains("is being used", said);
        Assert.Equal(6, Kept());
    }

    [Fact]
    public async Task AnEmptyRead_KeepsTheLastGoodOne_AndSaysSo()
    {
        await Read();
        _sheets.Grid = [["RSC ID", "Player Name", "Contract Status"]];

        var said = await Read();

        Assert.Contains("had no players", said);
        Assert.Equal(6, Kept());
    }

    [Fact]
    public async Task AFailedFirstRead_SaysTheContractsSheetIsUsed()
    {
        _sheets.Fail = true;

        Assert.Contains("as the Contracts sheet has them", await Read());
        Assert.Equal(0, Kept());
    }

    // ---- putting it on the pool ----

    [Fact]
    public async Task RosteredOnAFranchise_KeepsThePoolsStatus()
    {
        Assert.Null(await Sync());

        // The sheet calls Inactive Reserve Rostered. Their contract still counts down.
        Assert.Equal(("Art Club", "Pixels", "Inactive Reserve", 1L, 0L), Player("R2"));
    }

    [Fact]
    public async Task RosteredWithNoFranchise_IsRostered_TeamUnknown()
    {
        await Sync();

        Assert.Equal((null, null, "Rostered", 0L, 0L), Player("R3"));
    }

    [Fact]
    public async Task AnyOtherStatus_IsSet_AndTakesThemOffTheirFranchise()
    {
        await Sync();

        Assert.Equal((null, null, "Free Agent", 0L, 0L), Player("R1"));       // no longer captain
        Assert.Equal((null, null, "GM (Unsigned)", 0L, 0L), Player("R6"));
        Assert.Equal((null, null, "Draft Eligible", 0L, 0L), Player("R4"));
        // Not on the sheet: as the countdown left them.
        Assert.Equal(("Art Club", "Kirin", "Rostered", 2L, 0L), Player("R5"));
        Assert.Null(Player("R9"));   // not in the pool, so not added
    }

    /// <summary>The GM's own players the sheet takes off the roster are shown with the rest who
    /// are leaving, with no seasons left — and are not taken for draft picks.</summary>
    [Fact]
    public async Task TheFranchisesPlayersItFrees_AreLeaving_AndNotPicks()
    {
        await Sync();
        using var db = _server.Open();

        var leaving = Assert.Single(OffSeason.Expiring(db, "Art Club").Players);
        Assert.Equal(("R1", 0L, 1L, "Pixels"), (leaving.RscId, leaving.SeasonsLeft, leaving.Returning, leaving.TeamName));
        Assert.Equal("R6", Assert.Single(OffSeason.Expiring(db, "Buggin").Players).RscId);

        db.Execute("""
            INSERT INTO draft_invites (rsc_id, franchise_name, player_name, first_seen, is_pick) VALUES
                ('R1', 'Art Club', 'Released Ray', '2999-01-01T00:00:00Z', 1);
            """);
        Assert.Equal(1, OffSeason.DropFromPicks(db, "Art Club"));
    }

    /// <summary>The draft page's quick read puts the Contracts sheet's franchise and status back
    /// on everyone; putting the off season back puts the roster status sheet's back too, without
    /// reading it again.</summary>
    [Fact]
    public async Task AfterTheDraftPagesRead_TheSheetsStatusesArePutBack()
    {
        await Sync();
        using (var db = _server.Open())
            db.Execute("""
                UPDATE player_pool SET franchise_name = 'Art Club', team_name = 'Pixels', contract_status = 'Rostered', is_captain = 1 WHERE rsc_id = 'R1';
                UPDATE player_pool SET franchise_name = 'Buggin', team_name = 'Widows', contract_status = 'Rostered' WHERE rsc_id = 'R6';
                UPDATE player_pool SET contract_status = NULL WHERE rsc_id = 'R4';
                """);
        _sheets.Ids.Clear();

        OffSeason.Reapply(Cs);

        Assert.Empty(_sheets.Ids);
        Assert.Equal((null, null, "Free Agent", 0L, 0L), Player("R1"));
        Assert.Equal((null, null, "GM (Unsigned)", 0L, 0L), Player("R6"));
        Assert.Equal("Draft Eligible", Player("R4")!.Value.Status);
        Assert.Equal(("Art Club", "Pixels", "Inactive Reserve", 1L, 0L), Player("R2"));
    }

    /// <summary>The sheet stops freeing a player: the next sync puts them back on their team, as
    /// the Contracts sheet has them — the off season put back mid-sync already uses the new read,
    /// so it never frees them on the old one's word first.</summary>
    [Fact]
    public async Task WhenTheSheetNoLongerFreesAPlayer_TheNextSyncPutsThemBackOnTheirTeam()
    {
        await Sync();
        Assert.Equal((null, null, "Free Agent", 0L, 0L), Player("R1"));

        _sheets.Grid = [.. League.Select(row => row[0] == "R1" ? (IReadOnlyList<string>)["R1", "Released Ray", "Rostered"] : row)];
        Assert.Null(await Sync());

        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 1L), Player("R1"));
        using var db = _server.Open();
        Assert.DoesNotContain(OffSeason.Expiring(db, "Art Club").Players, p => p.RscId == "R1");
    }

    /// <summary>Turned off in the off season: the next sync drops what it said and puts the pool
    /// back as the Contracts sheet has it.</summary>
    [Fact]
    public async Task TurnedOff_TheNextSyncPutsEveryoneBackAsTheContractsSheetHasThem()
    {
        await Sync();
        using (var db = _server.Open()) SettingsRepository.Set(db, RosterStatus.SheetKey, "");

        await Sync();

        Assert.Equal(0, Kept());
        Assert.Equal(("Art Club", "Pixels", "Rostered", 1L, 1L), Player("R1"));
        Assert.Equal(("Buggin", "Widows", "Rostered", 1L, 1L), Player("R6"));
    }

    /// <summary>Once the sheets are on the next season, the league's own contracts rule: the
    /// roster status sheet is not used either.</summary>
    [Fact]
    public async Task OnceTheSheetsMoveToTheNextSeason_ItIsNotApplied()
    {
        await Sync();
        using (var db = _server.Open()) db.Execute("UPDATE app_settings SET value = 'S28' WHERE key = 'current_season';");

        Assert.NotNull(await Sync());

        Assert.Equal(("Art Club", "Pixels", "Rostered", 2L, 1L), Player("R1"));
        Assert.Equal(("Buggin", "Widows", "Rostered", 2L, 1L), Player("R6"));
    }

    /// <summary>The league's sheet, standing in for Google.</summary>
    private sealed class FakeSheets : ISheetsClient
    {
        public IReadOnlyList<IReadOnlyList<string>> Grid { get; set; } = [];
        public IReadOnlyList<string> Tabs { get; set; } = ["Active Roster Status"];
        public bool Fail { get; set; }
        public List<string> Ids { get; } = [];
        public List<string> Ranges { get; } = [];

        public Task<IReadOnlyList<IReadOnlyList<string>>> GetValuesAsync(string spreadsheetId, string range, CancellationToken ct = default)
        {
            Ids.Add(spreadsheetId);
            Ranges.Add(range);
            if (Fail) throw new InvalidOperationException("The caller does not have permission");
            return Task.FromResult(Grid);
        }

        public Task<string?> GetTitleAsync(string spreadsheetId, CancellationToken ct = default)
            => Task.FromResult<string?>("RSC Active Roster Status");

        public Task<IReadOnlyList<string>> GetTabNamesAsync(string spreadsheetId, CancellationToken ct = default)
        {
            Ids.Add(spreadsheetId);
            if (Fail) throw new InvalidOperationException("The caller does not have permission");
            return Task.FromResult(Tabs);
        }
    }
}
