using Dapper;
using GMHub.Core.Domain;
using GMHub.Data.Repositories;
using GMHub.Sync;

namespace GMHub.Server.Tests;

/// <summary>
/// Each tier's roster cap in the off season: next season's, from the Tier Maker's "MMR Cap"
/// column, over the Contracts sheet's caps from the season that ended.
/// </summary>
public class TierCapsTests : IDisposable
{
    private readonly TempServer _server = new();

    /// <summary>The Tier Maker's first tab as it is laid out: players in A–G, the tier table
    /// beside them with its caps in S, and a second table of tiers further down with no caps.</summary>
    private static readonly IReadOnlyList<IReadOnlyList<string>> TierMaker = Grid(
        Row(("A", "RSC ID"), ("B", "Player Name"), ("E", "Tier"), ("I", "Tiers"), ("J", "Teams"), ("N", "Min MMR"), ("S", "MMR Cap")),
        Row(("A", "RSC014207"), ("E", "Legend"), ("I", "Legend"), ("J", "8"), ("N", "1800"), ("S", "7385")),
        Row(("A", "RSC004477"), ("E", "Legend"), ("I", "Premier"), ("J", "16"), ("N", "1675"), ("S", "6995")),
        Row(("I", "Master"), ("J", "24"), ("N", "1575"), ("S", "6515")),
        Row(("I", "Elite"), ("J", "30"), ("N", "1460"), ("S", "6,080")),
        Row(("I", "Amateur"), ("J", "8"), ("N", "750"), ("S", "3280")),
        Row(),
        Row(("I", "Legend"), ("J", "8"), ("N", "1800")),
        Row(("I", "Premier"), ("J", "16"), ("N", "1675")));

    private readonly FakeSheets _sheets = new() { Grid = TierMaker };

    public TierCapsTests()
    {
        ServerDb.Upgrade(_server.Paths);
        using var db = _server.Open();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('sheet_tiermaker', 'tier-maker-id');");
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('tiermaker_outdated', 'false');");   // Off season checked
        ContractsCaps(db);
    }

    public void Dispose() => _server.Dispose();

    private string Cs => _server.Paths.ConnectionString;

    /// <summary>What the hub's sync writes from the Contracts sheet's Teams tab.</summary>
    private static void ContractsCaps(Microsoft.Data.Sqlite.SqliteConnection db)
        => db.Execute(
            """
            INSERT INTO tier_defs (tier_id, cap, synced_at) VALUES (0, 7385, 'now'), (1, 6905, 'now'), (2, 6420, 'now'),
                (3, 6005, 'now'), (4, 5625, 'now'), (9, 3280, 'now')
            ON CONFLICT(tier_id) DO UPDATE SET cap = excluded.cap;
            """);

    /// <summary>A sync, in SyncService's order: the caps read, the Contracts caps written by the
    /// hub's sync, the off season put back mid-sync, and again at the end. Answers what the
    /// caps' read said (the contracts' part of the off season has its own tests).</summary>
    private async Task<string?> Sync()
    {
        var problem = await TierCaps.ReadAsync(_sheets, Cs);
        using (var db = _server.Open()) ContractsCaps(db);
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: false);
        OffSeason.Apply(Cs, tierMakerOutdated: false, contractsJustRead: true);
        return problem;
    }

    private Dictionary<long, double> Caps()
    {
        using var db = _server.Open();
        return db.Query<(long Tier, double Cap)>("SELECT tier_id, cap FROM tier_defs WHERE cap IS NOT NULL;")
            .ToDictionary(r => r.Tier, r => r.Cap);
    }

    [Fact]
    public void TheCapsAreTakenFromTheMmrCapColumn_FirstTableOnly()
    {
        var caps = TierCaps.Parse(TierMaker);

        Assert.Equal(new Dictionary<Tier, double>
        {
            [Tier.Legend] = 7385, [Tier.Premier] = 6995, [Tier.Master] = 6515, [Tier.Elite] = 6080, [Tier.Amateur] = 3280,
        }, caps);
    }

    [Fact]
    public void WithNoMmrCapColumn_NothingIsRead()
        => Assert.Empty(TierCaps.Parse([["RSC ID", "Player Name", "", "", "", "", "", "", "Tiers", "Teams"], ["", "", "", "", "", "", "", "", "Legend", "8"]]));

    [Fact]
    public async Task InTheOffSeason_TheTierMakersCapsReplaceTheContractsCaps()
    {
        Assert.Null(await Sync());

        var caps = Caps();
        Assert.Equal(6995, caps[1]);    // Premier: the Contracts sheet had 6905
        Assert.Equal(6515, caps[2]);
        Assert.Equal(6080, caps[3]);
        Assert.Equal(5625, caps[4]);    // Veteran: not in the Tier Maker here, so the Contracts cap stays
        Assert.Equal("tier-maker-id", _sheets.Ids.Single());
        Assert.Equal("1:15", _sheets.Ranges.Single());   // no tab named: the first tab, as the hub reads it
    }

    [Fact]
    public async Task DuringTheSeason_TheTierMakerIsNotRead_AndTheContractsCapsStand()
    {
        using (var db = _server.Open()) SettingsRepository.Set(db, OffSeason.OutdatedKey, "true");

        Assert.Null(await TierCaps.ReadAsync(_sheets, Cs));
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);

        Assert.Empty(_sheets.Ids);
        Assert.Equal(6905, Caps()[1]);
    }

    [Fact]
    public async Task UncheckingOffSeason_ForgetsTheCaps_SoTheNextSyncHasTheContractsOnes()
    {
        await Sync();
        Assert.Equal(6995, Caps()[1]);

        using (var db = _server.Open()) SettingsRepository.Set(db, OffSeason.OutdatedKey, "true");
        using (var db = _server.Open()) ContractsCaps(db);
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);

        Assert.Equal(6905, Caps()[1]);
        using var check = _server.Open();
        Assert.Equal(0, check.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tier_caps;"));
    }

    [Fact]
    public async Task AFailedRead_KeepsTheLastGoodCaps_AndSaysSo()
    {
        await Sync();
        _sheets.Fail = true;

        var problem = await Sync();

        Assert.Equal(6995, Caps()[1]);
        Assert.NotNull(problem);
        Assert.StartsWith("Off season: the Tier Maker could not be read", problem);
        Assert.Contains("are being used", problem);
    }

    [Fact]
    public async Task AFailedFirstRead_LeavesTheContractsCaps_AndSaysSo()
    {
        _sheets.Fail = true;

        var problem = await Sync();

        Assert.Equal(6905, Caps()[1]);
        Assert.Contains("the Contracts sheet's", problem);
    }

    [Fact]
    public async Task TheDraftPagesQuickRead_PutsTheCapsBackToo()
    {
        await Sync();
        using (var db = _server.Open()) ContractsCaps(db);

        OffSeason.Reapply(Cs);

        Assert.Equal(6995, Caps()[1]);
    }

    private static IReadOnlyList<string> Row(params (string Column, string Value)[] cells)
    {
        var row = new List<string>();
        foreach (var (column, value) in cells)
        {
            var at = column[0] - 'A';
            while (row.Count <= at) row.Add("");
            row[at] = value;
        }
        return row;
    }

    private static IReadOnlyList<IReadOnlyList<string>> Grid(params IReadOnlyList<string>[] rows) => rows;

    private sealed class FakeSheets : ISheetsClient
    {
        public IReadOnlyList<IReadOnlyList<string>> Grid { get; set; } = [];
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
            => Task.FromResult<string?>("Tier Maker");

        public Task<IReadOnlyList<string>> GetTabNamesAsync(string spreadsheetId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(["10 Tier"]);
    }
}
