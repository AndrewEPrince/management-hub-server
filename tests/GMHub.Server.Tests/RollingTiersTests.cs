using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using GMHub.Core.Domain;
using GMHub.Data.Repositories;
using GMHub.Sync;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GMHub.Server.Tests;

/// <summary>
/// The league's Rolling Tier List: the tier each player is heading for, read in the off season
/// for elevated scouts. Read from a made-up sheet laid out the way the league's is.
/// </summary>
public class RollingTiersTests : IDisposable
{
    private const string ListTab = "S27 Rolling Tier List";

    private readonly TempServer _server = new();
    private readonly FakeSheets _sheets = new();

    /// <summary>
    /// The list's tab as the league lays it out: a title in A1, seventeen rows of notes and a
    /// tier table above the header, the header on row 18, and the MMR columns left blank.
    /// </summary>
    private static IReadOnlyList<IReadOnlyList<string>> League(params string[][] players)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[] { "S27 ROLLING TIER LIST" },
            Array.Empty<string>(),
            new[] { "", "Updated every Monday. Tiers are not final until numbers lock." },
            // A tier table in the notes: tier names that are not anybody's tier.
            new[] { "", "", "", "", "", "", "Tier", "Players" },
            new[] { "", "", "", "", "", "", "Legend", "64" },
            new[] { "", "", "", "", "", "", "Premier", "128" },
        };
        while (rows.Count < 17) rows.Add(Array.Empty<string>());
        rows.Add(new[] { "RSC ID", "Player Name", "Base MMR", "Effective MMR", "Tier" });
        rows.AddRange(players);
        return rows;
    }

    private static readonly string[][] Players =
    [
        ["RSC000302", "Kestrel", "", "", "Legend"],
        ["RSC004477", "Åsa ✦ Lindqvist", "", "", "Premier"],
        ["RSC014207", "ウィンター", "", "", "Elite"],
        ["RSC009001", "Zoë d'Arc", "", "", "Veteran"],
        ["RSC000777", "Nikolaï", "", "", "Amateur"],
    ];

    public RollingTiersTests()
    {
        ServerDb.Upgrade(_server.Paths);
        using var db = _server.Open();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('tiermaker_outdated', 'false');");   // Off season checked
        SettingsRepository.Set(db, Elevated.EnabledKey, "true");   // and the GM has elevated scouts switched on
        _sheets.Tabs = [ListTab];
        _sheets.Grids[ListTab] = League(Players);
    }

    public void Dispose() => _server.Dispose();

    private string Cs => _server.Paths.ConnectionString;

    private Dictionary<string, long> Kept()
    {
        using var db = _server.Open();
        return db.Query<(string Id, long Tier)>("SELECT rsc_id, tier_id FROM server_rolling_tiers;").ToDictionary(r => r.Id, r => r.Tier);
    }

    // ---- reading a tab ----

    [Fact]
    public void Each_players_tier_is_read_from_under_the_header_on_row_eighteen_whatever_is_in_their_name()
    {
        var read = RollingTiers.Parse(League(Players));

        Assert.Equal(new Dictionary<string, Tier>
        {
            ["RSC000302"] = Tier.Legend, ["RSC004477"] = Tier.Premier, ["RSC014207"] = Tier.Elite,
            ["RSC009001"] = Tier.Veteran, ["RSC000777"] = Tier.Amateur,
        }, read);
    }

    [Fact]
    public void The_header_is_found_whatever_its_case_or_spacing_and_wherever_its_columns_are()
    {
        var read = RollingTiers.Parse(
        [
            ["A LIST"],
            ["tier", " PLAYER  NAME ", "Notes", "rsc id"],
            ["Master", "Kestrel", "", " RSC1 "],
            [" rival ", "Wren", "", "RSC2"],
        ]);

        Assert.Equal(new Dictionary<string, Tier> { ["RSC1"] = Tier.Master, ["RSC2"] = Tier.Rival }, read);
    }

    [Fact]
    public void A_row_with_no_id_or_no_tier_the_league_has_is_passed_over_and_a_players_first_row_wins()
    {
        var read = RollingTiers.Parse(League(
            ["RSC1", "Kestrel", "", "", "Elite"],
            ["", "Nobody", "", "", "Elite"],
            ["RSC2", "Wren", "", "", ""],
            ["RSC3", "Heron", "", "", "Unranked"],
            ["RSC4", "Short row"],
            // A number is never a tier, though the hub's tiers are numbered.
            ["RSC5", "Swift", "", "", "3"],
            ["rsc1", "Kestrel again", "", "", "Amateur"],
            ["RSC6", "Lark", "", "", "premier"]));

        Assert.Equal(new Dictionary<string, Tier> { ["RSC1"] = Tier.Elite, ["RSC6"] = Tier.Premier }, read);
    }

    /// <summary>The sheet has the MMR columns; were they ever filled in, nothing of them is read.</summary>
    [Fact]
    public void An_MMR_in_the_sheet_is_never_read_as_anything()
    {
        var read = RollingTiers.Parse(League(["RSC1", "Kestrel", "1512", "1498", "Elite"]));

        Assert.Equal(Tier.Elite, Assert.Single(read).Value);
        using var db = _server.Open();
        Assert.Equal(["rsc_id", "tier_id", "read_at"], db.Query<string>("SELECT name FROM pragma_table_info('server_rolling_tiers');"));
    }

    [Fact]
    public void A_tab_without_the_header_near_its_top_is_not_a_tier_list()
    {
        IReadOnlyList<IReadOnlyList<string>> notes = [["Notes"], ["Tier", "Players"], ["Legend", "64"]];
        var tooFarDown = Enumerable.Range(0, 45).Select(_ => (IReadOnlyList<string>)[]).ToList();
        tooFarDown.Add(["RSC ID", "Player Name", "Tier"]);
        tooFarDown.Add(["RSC1", "Kestrel", "Elite"]);

        Assert.False(RollingTiers.IsTierList(notes));
        Assert.Empty(RollingTiers.Parse(notes));
        Assert.False(RollingTiers.IsTierList(tooFarDown));
        Assert.False(RollingTiers.IsTierList([]));
        Assert.True(RollingTiers.IsTierList(League()));
    }

    [Fact]
    public void Tabs_that_say_they_are_the_list_are_tried_first_and_the_rest_in_the_sheets_order()
        => Assert.Equal(
            ["S27 Rolling Tier List", "rtl archive", "Read me", "Numbers"],
            RollingTiers.TabsToTry(["Read me", "S27 Rolling Tier List", "Numbers", "rtl archive"]));

    // ---- as part of a sync ----

    [Fact]
    public async Task A_sync_in_the_off_season_reads_the_leagues_own_sheet_until_the_GM_sets_another()
    {
        Assert.Null(await RollingTiers.ReadAsync(_sheets, Cs));

        Assert.All(_sheets.Ids, id => Assert.Equal(RollingTiers.LeagueSheet, id));
        Assert.Equal(5, Kept().Count);
        Assert.Equal(1, Kept()["RSC004477"]);

        using (var db = _server.Open()) SettingsRepository.Set(db, RollingTiers.SheetKey, "another-sheet");
        _sheets.Ids.Clear();
        await RollingTiers.ReadAsync(_sheets, Cs);
        Assert.All(_sheets.Ids, id => Assert.Equal("another-sheet", id));
    }

    [Fact]
    public async Task The_list_is_found_by_its_header_not_its_name_and_no_tab_is_read_after_it()
    {
        _sheets.Tabs = ["Read me", "Other", "RTL notes", "Numbers", "After"];
        _sheets.Grids["RTL notes"] = [["Notes about the RTL"], ["Tier", "Players"], ["Legend", "64"]];
        _sheets.Grids["Read me"] = [["Welcome"]];
        _sheets.Grids["Other"] = League(Players);
        _sheets.Grids["Numbers"] = League(["RSC9", "Someone else", "", "", "Amateur"]);

        Assert.Null(await RollingTiers.ReadAsync(_sheets, Cs));

        // The tab named for the list first; then the sheet's order, as far as the first with the header.
        Assert.Equal(["'RTL notes'", "'Read me'", "'Other'"], _sheets.Ranges);
        Assert.Equal(5, Kept().Count);
        Assert.DoesNotContain("RSC9", Kept().Keys);
    }

    [Fact]
    public async Task A_tab_with_an_apostrophe_in_its_name_is_asked_for_properly()
    {
        _sheets.Tabs = ["Andrew's RTL"];
        _sheets.Grids["Andrew's RTL"] = League(Players);

        Assert.Null(await RollingTiers.ReadAsync(_sheets, Cs));
        Assert.Equal(["'Andrew''s RTL'"], _sheets.Ranges);
    }

    [Fact]
    public async Task A_good_read_replaces_the_list_whole()
    {
        await RollingTiers.ReadAsync(_sheets, Cs);
        _sheets.Grids[ListTab] = League(["RSC000302", "Kestrel", "", "", "Premier"], ["RSC1", "New", "", "", "Rival"]);

        Assert.Null(await RollingTiers.ReadAsync(_sheets, Cs));

        Assert.Equal(new Dictionary<string, long> { ["RSC000302"] = 1, ["RSC1"] = 5 }, Kept());
    }

    [Fact]
    public async Task Out_of_the_off_season_it_is_not_read_and_unchecking_the_box_forgets_it()
    {
        await RollingTiers.ReadAsync(_sheets, Cs);
        using (var db = _server.Open())
        {
            Assert.True(RollingTiers.HasBeenRead(db));
            Assert.NotNull(RollingTiers.ReadAt(db));
            SettingsRepository.Set(db, OffSeason.OutdatedKey, "true");
        }
        _sheets.Ranges.Clear();

        Assert.Null(await RollingTiers.ReadAsync(_sheets, Cs));
        Assert.Empty(_sheets.Ranges);
        Assert.Equal(5, Kept().Count);   // not this read's to drop

        // The sync that follows the box being unchecked puts the season back.
        OffSeason.Apply(Cs, tierMakerOutdated: true, contractsJustRead: true);
        Assert.Empty(Kept());
        using var after = _server.Open();
        Assert.False(RollingTiers.HasBeenRead(after));
    }

    /// <summary>Only an elevated scout goes by the list. A GM who has not switched the role on
    /// gets no reads of it and no warning about it, however a sync goes; what was kept from
    /// when the role was on stays, so switching it back on has it at once.</summary>
    [Theory]
    [InlineData("false")]
    [InlineData(null)]
    public async Task With_elevated_scouts_switched_off_it_is_not_read_nothing_is_said_and_what_was_kept_stays(string? switched)
    {
        await RollingTiers.ReadAsync(_sheets, Cs);
        using (var db = _server.Open())
        {
            if (switched is null) db.Execute("DELETE FROM app_settings WHERE key = @key;", new { key = Elevated.EnabledKey });   // never switched on at all
            else SettingsRepository.Set(db, Elevated.EnabledKey, switched);
        }
        _sheets.Ids.Clear();
        _sheets.Ranges.Clear();
        _sheets.Fail = true;   // a sheet that cannot be read: there would be a warning

        Assert.Null(await RollingTiers.ReadAsync(_sheets, Cs));

        Assert.Empty(_sheets.Ids);
        Assert.Empty(_sheets.Ranges);
        Assert.Equal(5, Kept().Count);

        // Switched on again: read on the next sync, as before.
        using (var db = _server.Open()) SettingsRepository.Set(db, Elevated.EnabledKey, "true");
        _sheets.Fail = false;
        _sheets.Grids[ListTab] = League(["RSC1", "New", "", "", "Rival"]);
        Assert.Null(await RollingTiers.ReadAsync(_sheets, Cs));
        Assert.Equal(new Dictionary<string, long> { ["RSC1"] = 5 }, Kept());
    }

    [Fact]
    public async Task A_read_that_fails_keeps_the_last_good_one_and_says_so()
    {
        await RollingTiers.ReadAsync(_sheets, Cs);
        _sheets.Fail = true;

        var problem = await RollingTiers.ReadAsync(_sheets, Cs);

        Assert.Equal(5, Kept().Count);
        Assert.StartsWith("Off season: the Rolling Tier List could not be read (The caller does not have permission)", problem);
        Assert.Contains("the tiers read from it at", problem);
    }

    [Fact]
    public async Task A_read_with_no_list_or_nobody_in_it_keeps_the_last_good_one_too()
    {
        await RollingTiers.ReadAsync(_sheets, Cs);

        _sheets.Grids[ListTab] = League();   // the header, and nobody under it
        var empty = await RollingTiers.ReadAsync(_sheets, Cs);
        _sheets.Grids[ListTab] = [["S28 ROLLING TIER LIST"], ["Coming soon"]];
        var noList = await RollingTiers.ReadAsync(_sheets, Cs);
        _sheets.Tabs = [];
        var noTabs = await RollingTiers.ReadAsync(_sheets, Cs);

        Assert.Equal(5, Kept().Count);
        Assert.Contains("had no players with a tier in it", empty);
        Assert.Contains("has no tab with \"RSC ID\", \"Player Name\" and \"Tier\" columns", noList);
        Assert.Contains("has no tab with", noTabs);
    }

    [Fact]
    public async Task Before_any_good_read_a_failure_says_elevated_scouts_are_shown_nobody()
    {
        _sheets.Fail = true;

        var problem = await RollingTiers.ReadAsync(_sheets, Cs);

        Assert.Empty(Kept());
        Assert.EndsWith("so elevated scouts are shown no players until it has been read.", problem);
    }

    [Fact]
    public async Task Blanked_by_the_GM_it_is_not_read_and_what_it_said_is_dropped()
    {
        await RollingTiers.ReadAsync(_sheets, Cs);
        using (var db = _server.Open()) SettingsRepository.Set(db, RollingTiers.SheetKey, "");
        _sheets.Ids.Clear();

        Assert.Null(await RollingTiers.ReadAsync(_sheets, Cs));

        Assert.Empty(_sheets.Ids);
        Assert.Empty(Kept());
    }

    [Fact]
    public async Task A_spreadsheet_with_a_great_many_tabs_is_not_read_through_to_the_end()
    {
        _sheets.Tabs = Enumerable.Range(1, 40).Select(n => $"Tab {n}").ToList();

        var problem = await RollingTiers.ReadAsync(_sheets, Cs);

        Assert.Contains("has no tab with", problem);
        Assert.Equal(12, _sheets.Ranges.Count);
    }

    // ---- what it means for an elevated scout ----

    [Fact]
    public async Task In_the_off_season_a_players_tier_is_the_lists_and_nothing_elses()
    {
        using var db = _server.Open();
        db.Execute(
            """
            INSERT INTO player_pool (rsc_id, player_name, tier_id, current_mmr, contract_status, synced_at) VALUES
                ('RSC000302', 'Kestrel', 3, 1500, 'Free Agent', 'now'),     -- the Tier Maker says Elite; the list says Legend
                ('RSC555555', 'Wren',    4, 1400, 'Free Agent', 'now');     -- not on the list at all
            """);

        // Never read: nobody has a tier, whatever the pool says.
        Assert.Null(Elevated.PlayerTier(db, "RSC000302"));
        Assert.Empty(Elevated.PlayerTiers(db));

        await RollingTiers.ReadAsync(_sheets, Cs);

        Assert.True(Elevated.UsesRollingTiers(db));
        Assert.Equal(0, Elevated.PlayerTier(db, "RSC000302"));
        Assert.Equal(0, Elevated.PlayerTier(db, " rsc000302 "));
        Assert.Null(Elevated.PlayerTier(db, "RSC555555"));
        // On the list and not in the pool: still theirs to be told the tier of.
        Assert.Equal(9, Elevated.PlayerTier(db, "RSC000777"));
        Assert.Null(Elevated.PlayerTier(db, null));
        Assert.Null(Elevated.PlayerTier(db, "  "));

        var all = Elevated.PlayerTiers(db);
        Assert.Equal(5, all.Count);
        Assert.Equal(0, all["rsc000302"]);
        Assert.False(all.ContainsKey("RSC555555"));
    }

    [Fact]
    public async Task In_season_a_players_tier_is_the_pools_and_the_list_is_not_looked_at()
    {
        await RollingTiers.ReadAsync(_sheets, Cs);
        using var db = _server.Open();
        db.Execute(
            """
            INSERT INTO player_pool (rsc_id, player_name, tier_id, current_mmr, contract_status, synced_at) VALUES
                ('RSC000302', 'Kestrel', 3,    1500, 'Free Agent', 'now'),
                ('RSC555555', 'Wren',    4,    1400, 'Free Agent', 'now'),
                ('RSC666666', 'Heron',   NULL, NULL, 'Free Agent', 'now');
            """);
        SettingsRepository.Set(db, OffSeason.OutdatedKey, "true");

        Assert.False(Elevated.UsesRollingTiers(db));
        Assert.Equal(3, Elevated.PlayerTier(db, "RSC000302"));
        Assert.Equal(4, Elevated.PlayerTier(db, "rsc555555"));
        Assert.Null(Elevated.PlayerTier(db, "RSC666666"));
        Assert.Null(Elevated.PlayerTier(db, "RSC000777"));   // on the list only
        Assert.Null(Elevated.PlayerTier(db, null));

        Assert.Equal(new Dictionary<string, long> { ["RSC000302"] = 3, ["RSC555555"] = 4 }, Elevated.PlayerTiers(db));
    }

    [Fact]
    public async Task The_same_rule_written_for_a_query_gives_the_same_tiers()
    {
        await RollingTiers.ReadAsync(_sheets, Cs);
        using var db = _server.Open();
        db.Execute(
            """
            INSERT INTO player_pool (rsc_id, player_name, tier_id, current_mmr, contract_status, synced_at) VALUES
                ('RSC000302', 'Kestrel', 3, 1500, 'Free Agent', 'now'),
                ('RSC555555', 'Wren',    4, 1400, 'Free Agent', 'now');
            """);

        Dictionary<string, long?> ByQuery() => db.Query<(string Id, long? Tier)>(
            $"SELECT pp.rsc_id, {Elevated.PlayerTierSql(db, "pp.rsc_id", "pp.tier_id")} FROM player_pool pp;").ToDictionary(r => r.Id, r => r.Tier);

        Assert.Equal(new Dictionary<string, long?> { ["RSC000302"] = 0, ["RSC555555"] = null }, ByQuery());
        SettingsRepository.Set(db, OffSeason.OutdatedKey, "true");
        Assert.Equal(new Dictionary<string, long?> { ["RSC000302"] = 3, ["RSC555555"] = 4 }, ByQuery());
    }

    private sealed class FakeSheets : ISheetsClient
    {
        public IReadOnlyList<string> Tabs { get; set; } = [];
        public Dictionary<string, IReadOnlyList<IReadOnlyList<string>>> Grids { get; } = [];
        public bool Fail { get; set; }
        public List<string> Ids { get; } = [];
        public List<string> Ranges { get; } = [];

        public Task<IReadOnlyList<IReadOnlyList<string>>> GetValuesAsync(string spreadsheetId, string range, CancellationToken ct = default)
        {
            Ids.Add(spreadsheetId);
            Ranges.Add(range);
            if (Fail) throw new InvalidOperationException("The caller does not have permission");
            // A range is the tab's name in quotes, with any quote in it doubled.
            var tab = range[1..^1].Replace("''", "'");
            return Task.FromResult(Grids.TryGetValue(tab, out var grid) ? grid : []);
        }

        public Task<string?> GetTitleAsync(string spreadsheetId, CancellationToken ct = default)
            => Task.FromResult<string?>("RSC Rolling Tier List");

        public Task<IReadOnlyList<string>> GetTabNamesAsync(string spreadsheetId, CancellationToken ct = default)
        {
            Ids.Add(spreadsheetId);
            if (Fail) throw new InvalidOperationException("The caller does not have permission");
            return Task.FromResult(Tabs);
        }
    }
}

/// <summary>
/// The Rolling Tier List in the setup wizard and in Settings > Source sheets: listed with the
/// hub's own sheets, and saved by the server, as the hub knows nothing of it.
/// </summary>
[Collection("server")]
public sealed class RollingTiersSettingsTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");

    private const string Shared = "1sharedRollingTierListSheet00000000";
    private const string Unshared = "1unsharedRollingTierListSheet000000";

    private const string FakeKey =
        """{"type":"service_account","client_email":"hub@proj.iam.gserviceaccount.com","private_key":"-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----\n"}""";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_rtl_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly FakeGoogle _google = new();
    private readonly HttpClient _gm;

    public RollingTiersSettingsTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services =>
            {
                services.AddSingleton<IDiscord>(_discord);
                services.AddSingleton<IGoogleAccess>(_google);
            }));

        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();
        var key = _gm.PostAsync("/api/setup/google-key", new StringContent(FakeKey, Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        Assert.Equal(HttpStatusCode.OK, key.StatusCode);
    }

    public void Dispose()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private SqliteConnection Db()
    {
        var connection = new SqliteConnection($"Data Source={Path.Combine(_dataDir, "gmhub-server.db")}");
        connection.Open();
        return connection;
    }

    private HttpClient Browser()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-GMHub-Request", "1");
        return client;
    }

    private async Task SignIn(HttpClient browser, DiscordUser user, string? invite = null)
    {
        var toDiscord = await browser.GetAsync("/auth/discord/start" + (invite is null ? "" : $"?invite={invite}"));
        var state = System.Web.HttpUtility.ParseQueryString(toDiscord.Headers.Location!.Query)["state"];
        _discord.NextUser = user;
        await browser.GetAsync($"/auth/discord/callback?code=a-code&state={Uri.EscapeDataString(state!)}");
    }

    private static Task<HttpResponseMessage> Ask(HttpClient browser, string method, object? args = null)
        => browser.PostAsJsonAsync("/api/rpc", new { method, @params = args ?? new { } });

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    /// <summary>The rows Settings > Source sheets shows.</summary>
    private async Task<List<JsonElement>> Rows()
    {
        var reply = await Ask(_gm, "settings.getSheets");
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return (await Json(reply)).GetProperty("result").GetProperty("sheets").EnumerateArray().ToList();
    }

    private async Task<JsonElement> Row()
        => (await Rows()).Single(s => s.GetProperty("key").GetString() == RollingTiers.SheetKey);

    private Task<HttpResponseMessage> Save(HttpClient browser, string value)
        => Ask(browser, "settings.setSheet", new { key = RollingTiers.SheetKey, value });

    private string? Stored()
    {
        using var db = Db();
        return SettingsRepository.Get(db, RollingTiers.SheetKey);
    }

    private void AListIsKept()
    {
        using var db = Db();
        db.Execute("INSERT INTO server_rolling_tiers (rsc_id, tier_id, read_at) VALUES ('R1', 3, '2026-12-01T00:00:00Z');");
    }

    private long KeptCount()
    {
        using var db = Db();
        return db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_rolling_tiers;");
    }

    [Fact]
    public async Task Source_sheets_lists_it_after_the_roster_status_sheet_with_the_leagues_sheet_until_it_is_set()
    {
        var rows = await Rows();

        Assert.Contains(rows, s => s.GetProperty("key").GetString() == "sheet_contracts");   // the hub's own are still there
        Assert.Equal([RosterStatus.SheetKey, RollingTiers.SheetKey], rows.TakeLast(2).Select(s => s.GetProperty("key").GetString()));
        var row = await Row();
        Assert.Equal("Rolling Tier List", row.GetProperty("label").GetString());
        Assert.Contains("Off season", row.GetProperty("hint").GetString());
        Assert.Equal(RollingTiers.LeagueSheet, row.GetProperty("value").GetString());
        Assert.Null(Stored());
    }

    [Fact]
    public async Task It_is_saved_from_its_Google_link_and_the_tab_in_the_link_does_not_matter()
    {
        var saved = await Save(_gm, $"https://docs.google.com/spreadsheets/d/{Shared}/edit?gid=1181945781#gid=1181945781");

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(Shared, Stored());
        Assert.Equal(Shared, (await Row()).GetProperty("value").GetString());
        // Saving it does not touch the roster status sheet, which is saved the same way.
        using var db = Db();
        Assert.Null(SettingsRepository.Get(db, RosterStatus.SheetKey));
    }

    [Fact]
    public async Task A_non_link_or_a_sheet_the_server_cannot_open_is_refused()
    {
        var nonsense = await Save(_gm, "https://example.com/not-a-sheet");
        var unshared = await Save(_gm, Unshared);

        Assert.Equal(HttpStatusCode.BadRequest, nonsense.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unshared.StatusCode);
        Assert.Contains("hub@proj.iam.gserviceaccount.com", (await Json(unshared)).GetProperty("error").GetString());
        Assert.Null(Stored());
    }

    /// <summary>Unlike the roster status sheet, nothing else is drawn from it: in the off season
    /// too it is dropped at once, and elevated scouts are shown nobody rather than tiers from a
    /// sheet the GM has turned off.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blanked_it_stays_off_and_what_it_said_is_dropped_at_once(bool offSeason)
    {
        using (var db = Db()) SettingsRepository.Set(db, OffSeason.OutdatedKey, offSeason ? "false" : "true");
        AListIsKept();

        var saved = await Save(_gm, "  ");

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("", Stored());
        Assert.Equal("", (await Row()).GetProperty("value").GetString());
        Assert.Equal(0, KeptCount());
    }

    [Fact]
    public async Task The_setup_wizard_asks_for_it_last_counts_the_leagues_sheet_as_saved_and_can_turn_it_off()
    {
        async Task<JsonElement> InSetup()
            => (await Json(await _gm.GetAsync("/api/setup"))).GetProperty("sheets").EnumerateArray().Last();

        var asked = await InSetup();
        Assert.Equal(RollingTiers.SheetKey, asked.GetProperty("key").GetString());
        Assert.False(asked.GetProperty("required").GetBoolean());
        Assert.True(asked.GetProperty("set").GetBoolean());

        AListIsKept();
        var cleared = await _gm.PostAsJsonAsync("/api/setup/sheets", new { links = new Dictionary<string, string> { [RollingTiers.SheetKey] = "" } });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);

        Assert.False((await InSetup()).GetProperty("set").GetBoolean());
        Assert.Equal("", Stored());
        Assert.Equal(0, KeptCount());

        // And set again there, opened with the server's key like the rest.
        await _gm.PostAsJsonAsync("/api/setup/sheets", new { links = new Dictionary<string, string> { [RollingTiers.SheetKey] = Shared } });
        Assert.Equal(Shared, Stored());
    }

    /// <summary>
    /// The list is only read while elevated scouts are switched on, so switching them on in the
    /// off season starts a sync there and then (as changing the list's sheet does): it is not
    /// left until the next sync comes round. Not in season, when nothing goes by the list; not
    /// with the sheet turned off; and not when the role was on already.
    /// </summary>
    [Fact]
    public async Task Switching_elevated_scouts_on_in_the_off_season_starts_a_sync_to_read_it_and_only_then()
    {
        using (var db = Db())
        {
            SettingsRepository.Set(db, Setup.LocationKey, Setup.Hosted);
            foreach (var sheet in SheetLinks.All.Where(s => s.Required)) SettingsRepository.Set(db, sheet.Key, "a-sheet");
            SettingsRepository.Set(db, Setup.FranchiseKey, "The Shrine");
            Assert.True(Setup.IsComplete(db, new ServerPaths(_dataDir)));
            AListIsKept();   // from when the role was last on
        }
        async Task<int> SyncsStartedBy(bool enabled, object? tabs = null)
        {
            var before = _google.Opens;
            Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/elevated-scouts", new { enabled, tabs })).StatusCode);
            // Time for one to start, and then for it to end (it fails at once on the made-up sheets).
            for (var i = 0; i < 20 && _google.Opens == before; i++) await Task.Delay(50);
            for (var i = 0; i < 200 && (await Json(await _gm.GetAsync("/api/sync/status"))).GetProperty("running").GetBoolean(); i++) await Task.Delay(50);
            return _google.Opens - before;
        }
        void OffSeasonIs(bool on)
        {
            using var db = Db();
            SettingsRepository.Set(db, OffSeason.OutdatedKey, on ? "false" : "true");
        }

        // In season: nothing goes by the list, so nothing is read.
        OffSeasonIs(false);
        Assert.Equal(0, await SyncsStartedBy(true));
        Assert.Equal(0, await SyncsStartedBy(false));

        // Off season: switching the role on starts one. What was kept is there meanwhile.
        OffSeasonIs(true);
        Assert.Equal(1, KeptCount());
        Assert.Equal(1, await SyncsStartedBy(true));
        Assert.Equal(1, KeptCount());   // the made-up sheet has no list in it: the kept one stays

        // On already (a tab changed), or switched off: none.
        Assert.Equal(0, await SyncsStartedBy(true, new { draft = false }));
        Assert.Equal(0, await SyncsStartedBy(false));
        Assert.Equal(1, KeptCount());   // switching off does not forget it

        // With the sheet turned off there is nothing to read.
        Assert.Equal(HttpStatusCode.OK, (await Save(_gm, "")).StatusCode);
        Assert.Equal(0, await SyncsStartedBy(true));
    }

    [Fact]
    public async Task Only_the_GM_changes_it()
    {
        var link = (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString();
        var agm = Browser();
        await SignIn(agm, Marlow, link);
        await _gm.PostAsync($"/api/team/members/{Marlow.Id}/accept", null);
        await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "agm" });

        Assert.Equal(HttpStatusCode.Forbidden, (await Save(agm, Shared)).StatusCode);
        Assert.Null(Stored());
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }

    private sealed class FakeGoogle : IGoogleAccess
    {
        /// <summary>How many times the server's key has been opened: once a sync, and once
        /// for each sheet link that is checked as it is saved.</summary>
        public int Opens;

        public (ISheetsClient Sheets, IFolderClient Folders) Open(string keyPath)
        {
            Interlocked.Increment(ref Opens);
            return (new Sheets(), new Folders());
        }

        private sealed class Sheets : ISheetsClient
        {
            public Task<string?> GetTitleAsync(string spreadsheetId, CancellationToken ct = default)
                => spreadsheetId == Shared
                    ? Task.FromResult<string?>("RSC Rolling Tier List")
                    : throw new InvalidOperationException("The caller does not have permission");

            public Task<IReadOnlyList<IReadOnlyList<string>>> GetValuesAsync(string spreadsheetId, string range, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<IReadOnlyList<string>>>([]);

            public Task<IReadOnlyList<string>> GetTabNamesAsync(string spreadsheetId, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<string>>([]);
        }

        private sealed class Folders : IFolderClient
        {
            public Task<IReadOnlyList<FolderSheet>> ListSiblingSpreadsheetsAsync(string knownSpreadsheetId, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<FolderSheet>>([]);
        }
    }
}
