using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using GMHub.Data.Repositories;
using GMHub.Sync;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GMHub.Server.Tests;

/// <summary>
/// The Active Roster Status sheet in Settings > Source sheets: the hub's page lists it with the
/// hub's own sheets, and the server saves it, as the hub knows nothing of it.
/// </summary>
[Collection("server")]
public sealed class RosterStatusSettingsTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");

    private const string Shared = "1sharedRosterStatusSheet00000000000";
    private const string Unshared = "1unsharedRosterStatusSheet000000000";

    private const string FakeKey =
        """{"type":"service_account","client_email":"hub@proj.iam.gserviceaccount.com","private_key":"-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----\n"}""";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_rss_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public RosterStatusSettingsTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services =>
            {
                services.AddSingleton<IDiscord>(_discord);
                services.AddSingleton<IGoogleAccess>(new FakeGoogle());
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

    /// <summary>The row Settings > Source sheets shows for it.</summary>
    private async Task<JsonElement> Row()
    {
        var reply = await Ask(_gm, "settings.getSheets");
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var sheets = (await Json(reply)).GetProperty("result").GetProperty("sheets").EnumerateArray().ToList();
        Assert.Contains(sheets, s => s.GetProperty("key").GetString() == "sheet_contracts");   // the hub's own are still there
        return sheets.Single(s => s.GetProperty("key").GetString() == RosterStatus.SheetKey);
    }

    private Task<HttpResponseMessage> Save(HttpClient browser, string value)
        => Ask(browser, "settings.setSheet", new { key = RosterStatus.SheetKey, value });

    private string? Stored()
    {
        using var db = Db();
        return SettingsRepository.Get(db, RosterStatus.SheetKey);
    }

    [Fact]
    public async Task SourceSheetsListsIt_WithTheLeaguesSheetUntilItIsSet()
    {
        var row = await Row();

        Assert.Equal("Active Roster Status", row.GetProperty("label").GetString());
        Assert.Contains("Off season", row.GetProperty("hint").GetString());
        Assert.Equal(RosterStatus.LeagueSheet, row.GetProperty("value").GetString());
        Assert.Null(Stored());
    }

    [Fact]
    public async Task ItIsSavedFromItsGoogleLink()
    {
        var saved = await Save(_gm, $"https://docs.google.com/spreadsheets/d/{Shared}/edit#gid=0");

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(Shared, Stored());
        Assert.Equal(Shared, (await Row()).GetProperty("value").GetString());
    }

    [Fact]
    public async Task ANonLink_OrASheetTheServerCannotOpen_IsRefused()
    {
        var nonsense = await Save(_gm, "https://example.com/not-a-sheet");
        var unshared = await Save(_gm, Unshared);

        Assert.Equal(HttpStatusCode.BadRequest, nonsense.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unshared.StatusCode);
        Assert.Contains("hub@proj.iam.gserviceaccount.com", (await Json(unshared)).GetProperty("error").GetString());
        Assert.Null(Stored());
    }

    [Fact]
    public async Task BlankedItStaysOff_AndWhatItSaidIsDropped()
    {
        using (var db = Db())
            db.Execute("INSERT INTO server_roster_status (rsc_id, player_name, status) VALUES ('R1', 'Ray', 'Free Agent');");

        var saved = await Save(_gm, "  ");

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("", Stored());
        Assert.Equal("", (await Row()).GetProperty("value").GetString());
        using var after = Db();
        Assert.Equal(0, after.ExecuteScalar<long>("SELECT COUNT(*) FROM server_roster_status;"));
    }

    /// <summary>In the off season the pool still shows what it last said until a sync puts the
    /// Contracts sheet back, so it is kept until then: the players it took off the GM's teams
    /// still show as leaving rather than nowhere.</summary>
    [Fact]
    public async Task BlankedInTheOffSeason_WhatItSaidIsKeptForTheNextSyncToDrop()
    {
        using (var db = Db())
        {
            SettingsRepository.Set(db, OffSeason.OutdatedKey, "false");
            db.Execute("INSERT INTO server_roster_status (rsc_id, player_name, status) VALUES ('R1', 'Ray', 'Free Agent');");
        }

        Assert.Equal(HttpStatusCode.OK, (await Save(_gm, "")).StatusCode);

        Assert.Equal("", Stored());
        using var after = Db();
        Assert.Equal(1, after.ExecuteScalar<long>("SELECT COUNT(*) FROM server_roster_status;"));
    }

    /// <summary>The setup wizard posts a blank box for every sheet it says is not saved, which
    /// would turn the league's sheet off on a new server. Its default counts as saved.</summary>
    [Fact]
    public async Task TheSetupWizardCountsTheLeaguesSheetAsSaved_UntilItIsBlanked()
    {
        async Task<bool> SetInSetup()
        {
            var setup = await Json(await _gm.GetAsync("/api/setup"));
            return setup.GetProperty("sheets").EnumerateArray()
                .Single(s => s.GetProperty("key").GetString() == RosterStatus.SheetKey).GetProperty("set").GetBoolean();
        }

        Assert.True(await SetInSetup());
        await Save(_gm, "");
        Assert.False(await SetInSetup());
    }

    [Fact]
    public async Task OnlyTheGmChangesIt()
    {
        var link = (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString();
        var agm = Browser();
        await SignIn(agm, Marlow, link);
        await _gm.PostAsync($"/api/team/members/{Marlow.Id}/accept", null);
        await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "agm" });

        Assert.Equal(HttpStatusCode.Forbidden, (await Save(agm, Shared)).StatusCode);
        Assert.Null(Stored());
    }

    [Fact]
    public async Task TheOffSeasonBoxSaysWhereRosterStatusesComeFrom()
    {
        var page = await (await Browser().GetAsync("/hub/")).Content.ReadAsStringAsync();

        Assert.Contains("roster status comes from the Active Roster Status sheet in Source sheets", page);
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }

    private sealed class FakeGoogle : IGoogleAccess
    {
        public (ISheetsClient Sheets, IFolderClient Folders) Open(string keyPath) => (new Sheets(), new Folders());

        private sealed class Sheets : ISheetsClient
        {
            public Task<string?> GetTitleAsync(string spreadsheetId, CancellationToken ct = default)
                => spreadsheetId == Shared
                    ? Task.FromResult<string?>("RSC Active Roster Status")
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
