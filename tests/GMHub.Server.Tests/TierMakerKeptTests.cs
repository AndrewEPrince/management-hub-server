using Dapper;

namespace GMHub.Server.Tests;

/// <summary>The Tier Maker's last good read, put back when a sync in the off season cannot read it.</summary>
public class TierMakerKeptTests : IDisposable
{
    private readonly TempServer _server = new();

    /// <summary>The Contracts sheet alone: the season that ended, with its tier and MMR.</summary>
    private const string Contracts = """
        DELETE FROM player_pool;
        INSERT INTO player_pool (rsc_id, player_name, franchise_name, team_name, tier_id, base_mmr, current_mmr, contract_status, contract_length, is_captain, synced_at) VALUES
            ('R1', 'Moved Up',  'D20',        'Dhampir', 4, 1420, 1420, 'Rostered', 2, 1, 'now'),
            ('R2', 'Pay Rise',  'Minty Fresh', 'Menthol', 2, 1610, 1610, 'Rostered', 2, 0, 'now');
        """;

    /// <summary>The Tier Maker put over it: next season's tier and MMR, and a player only it lists.</summary>
    private const string TierMaker = """
        UPDATE player_pool SET tier_id = 2, base_mmr = 1560, effective_mmr = 1560, current_mmr = 1560, keeper_round = 5, count_round = 6 WHERE rsc_id = 'R1';
        UPDATE player_pool SET tier_id = 2, base_mmr = 1630, effective_mmr = 1630, current_mmr = 1630, keeper_round = 2, count_round = 2 WHERE rsc_id = 'R2';
        INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, effective_mmr, current_mmr, keeper_round, count_round, is_captain, synced_at)
            VALUES ('R3', 'Only Listed', 2, 1630, 1630, 1630, 2, 2, 0, 'now');
        """;

    public TierMakerKeptTests()
    {
        ServerDb.Upgrade(_server.Paths);
        using var db = _server.Open();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('current_season', 'S27'), ('tiermaker_outdated', 'false');");
        db.Execute("INSERT INTO standings (season, season_num, tier, team, synced_at) VALUES ('S27', 27, 'Elite', 'Dhampir', 'now');");
    }

    public void Dispose() => _server.Dispose();

    private string Cs => _server.Paths.ConnectionString;

    private void GoodSync()
    {
        using (var db = _server.Open()) { db.Execute(Contracts); db.Execute(TierMaker); }
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: true, tierMakerRead: true);
    }

    /// <summary>A sync that read Contracts but was turned away from the Tier Maker.</summary>
    private string? SyncWithoutTheTierMaker()
    {
        using (var db = _server.Open()) db.Execute(Contracts);
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: false);                        // mid-way, before its turn
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: false, tierMakerRead: false);  // its turn has passed
        return OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: true, tierMakerRead: false);
    }

    private (long? Tier, double? Mmr, long? Keeper)? Player(string id)
    {
        using var db = _server.Open();
        return db.QuerySingleOrDefault<(long?, double?, long?)?>(
            "SELECT tier_id, current_mmr, keeper_round FROM player_pool WHERE rsc_id = @id;", new { id });
    }

    [Fact]
    public void ASyncThatCannotReadTheTierMaker_KeepsItsLastGoodRead()
    {
        GoodSync();
        Assert.Null(SyncWithoutTheTierMaker());

        Assert.Equal((2L, 1560d, 5L), Player("R1"));   // not back in last season's tier at last season's MMR
        Assert.Equal((2L, 1630d, 2L), Player("R2"));
        Assert.Equal((2L, 1630d, 2L), Player("R3"));   // still there, though Contracts does not list them
    }

    [Fact]
    public void BeforeTheTierMakersTurn_NothingIsPutBack_SoAGoodReadIsNeverMixedWithAnOldOne()
    {
        GoodSync();
        using (var db = _server.Open()) db.Execute(Contracts);
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: false);

        Assert.Null(Player("R3"));
        // The Tier Maker is then read, and no longer lists R3.
        using (var db = _server.Open())
            db.Execute("UPDATE player_pool SET tier_id = 1, effective_mmr = 1700, current_mmr = 1700, keeper_round = 1 WHERE rsc_id = 'R1';");
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: true, tierMakerRead: true);

        Assert.Equal((1L, 1700d, 1L), Player("R1"));
        Assert.Null(Player("R3"));
        Assert.Null(Player("R2"));   // no effective MMR now: not playing next season
        // And that read is the one kept.
        Assert.Null(SyncWithoutTheTierMaker());
        Assert.Equal((1L, 1700d, 1L), Player("R1"));
        Assert.Null(Player("R3"));
    }

    [Fact]
    public void WithNothingKept_AFailedReadSaysSo_AndLeavesNobodyOut()
    {
        Assert.NotNull(SyncWithoutTheTierMaker());
        Assert.Equal((4L, 1420d, null), Player("R1"));
    }

    [Fact]
    public void TheDraftPagesRead_DoesNotPutLastSeasonsTierBack()
    {
        GoodSync();
        using (var db = _server.Open())
        {
            db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', 'D20');");
            db.Execute("UPDATE player_pool SET tier_id = 4 WHERE rsc_id = 'R1';");   // what the quick read writes
        }
        OffSeason.AfterDraftPoll(Cs, "D20", new HashSet<string>());

        Assert.Equal((2L, 1560d, 5L), Player("R1"));
    }

    [Fact]
    public void OutOfTheOffSeason_NothingIsKept()
    {
        GoodSync();
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);

        using var db = _server.Open();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tier_maker;"));
    }
}
