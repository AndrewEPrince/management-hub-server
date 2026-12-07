using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GMHub.Server.Tests;

/// <summary>
/// The Trade Board's "trade up / down to a round": the script that asks which kind of trade is
/// served into the hub's page, and the server says how many rounds each tier's draft has.
/// </summary>
[Collection("server")]
public sealed class TradeKindTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const long Master = 2;
    private const long Elite = 3;
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_tradekind_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public TradeKindTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.AddSingleton<IDiscord>(_discord)));

        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();

        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', @Franchise);", new { Franchise });
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('current_season', 'S27');");
        db.Execute("INSERT INTO franchises (franchise_id, franchise_name) VALUES (1, @Franchise), (2, 'Rivals');", new { Franchise });
        db.Execute("INSERT INTO teams (franchise_id, tier_id, name) VALUES (1, @Elite, 'Kirin'), (2, @Elite, 'Hydra');", new { Elite });

        // Elite's draft runs six rounds this season (the last held by someone else), and its
        // futures the guaranteed five. Master has only futures synced. Last season's longer
        // draft is not this one.
        void Pick(string season, long tier, int round, int? overall, int future, int owner) => db.Execute(
            """
            INSERT INTO draft_picks (season, tier_id, round, overall_number, within_round_position,
                                     origin_franchise_id, owning_franchise_id, is_future, synced_at)
            VALUES (@season, @tier, @round, @overall, @overall, @owner, @owner, @future, 'now');
            """, new { season, tier, round, overall, future, owner });
        for (var round = 1; round <= 5; round++) Pick("S27", Elite, round, round * 2, 0, 1);
        Pick("S27", Elite, 6, 12, 0, 2);
        for (var round = 1; round <= 5; round++) Pick("S27", Elite, round, null, 1, 1);
        for (var round = 1; round <= 4; round++) Pick("S27", Master, round, null, 1, 2);
        Pick("S26", Elite, 9, 30, 0, 1);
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

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private async Task SignIn(HttpClient browser, DiscordUser user, string? invite = null)
    {
        var toDiscord = await browser.GetAsync("/auth/discord/start" + (invite is null ? "" : $"?invite={invite}"));
        var state = System.Web.HttpUtility.ParseQueryString(toDiscord.Headers.Location!.Query)["state"];
        _discord.NextUser = user;
        await browser.GetAsync($"/auth/discord/callback?code=a-code&state={Uri.EscapeDataString(state!)}");
    }

    private async Task<HttpClient> Joined(DiscordUser user, string? role = null, params long[] tiers)
    {
        var browser = Browser();
        var link = (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString();
        await SignIn(browser, user, link);
        await _gm.PostAsync($"/api/team/members/{user.Id}/accept", null);
        if (role is not null) await _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/role", new { role });
        foreach (var tier in tiers)
            await _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/tiers", new { tierId = tier, on = true });
        return browser;
    }

    private static async Task<JsonElement> Rpc(HttpClient browser, string method, object args)
    {
        var reply = await browser.PostAsJsonAsync("/api/rpc", new { method, @params = args });
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        return (await Json(reply)).GetProperty("result");
    }

    [Fact]
    public async Task TheScriptIsServedAndTheBridgeLoadsIt()
    {
        var script = await _gm.GetAsync("/hub/scripts/web-tradekind.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("text/javascript", script.Content.Headers.ContentType?.MediaType);
        var text = await script.Content.ReadAsStringAsync();
        Assert.Contains("to a round", text);
        Assert.Contains("/api/board/rounds", text);
        Assert.Contains("import(\"./board.js\")", text);   // the board the page runs, redrawn

        var bridge = await (await _gm.GetAsync("/hub/scripts/bridge.js")).Content.ReadAsStringAsync();
        Assert.Contains("import \"./web-tradekind.js\"", bridge);
    }

    [Fact]
    public async Task EachTiersDraftSaysHowManyRoundsItHas()
    {
        var reply = await _gm.GetAsync("/api/board/rounds");
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var body = await Json(reply);
        Assert.Equal(5, body.GetProperty("futureDefault").GetInt32());

        var tiers = body.GetProperty("tiers").EnumerateArray()
            .ToDictionary(t => t.GetProperty("tierId").GetInt64());
        // This season's draft only: six rounds, the last of them someone else's.
        Assert.Equal(6, tiers[Elite].GetProperty("current").GetInt32());
        Assert.Equal(5, tiers[Elite].GetProperty("future").GetInt32());
        // No current picks synced: said as unknown, not as none.
        Assert.Equal(JsonValueKind.Null, tiers[Master].GetProperty("current").ValueKind);
        Assert.Equal(4, tiers[Master].GetProperty("future").GetInt32());
    }

    [Fact]
    public async Task OnlyTheGmAndAgmsAreTold()
    {
        var dace = await Joined(Dace, tiers: Elite);
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.GetAsync("/api/board/rounds")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().GetAsync("/api/board/rounds")).StatusCode);
    }

    [Fact]
    public async Task ARoundEntryIsFiledAgainstItsPick()
    {
        // What the card sends for "Trade 3rd Round (6) up to 2nd Round".
        await Rpc(_gm, "board.add", new
        {
            tierId = Elite, category = "trade_up", text = "3rd Round (6) → 2nd Round", round = 3, overallNumber = 6,
        });
        await Rpc(_gm, "board.add", new
        {
            tierId = Elite, category = "trade_down", text = "4th Round S28 future → 5th Round", round = 4, overallNumber = (int?)null,
        });

        var entries = (await Rpc(_gm, "board.get", new { })).GetProperty("entries").EnumerateArray().ToArray();
        var up = Assert.Single(entries, e => e.GetProperty("category").GetString() == "trade_up");
        Assert.Equal("3rd Round (6) → 2nd Round", up.GetProperty("text").GetString());
        Assert.Equal(3, up.GetProperty("round").GetInt32());
        Assert.Equal(6, up.GetProperty("overallNumber").GetInt32());
        var down = Assert.Single(entries, e => e.GetProperty("category").GetString() == "trade_down");
        Assert.Equal(4, down.GetProperty("round").GetInt32());
        Assert.Equal(JsonValueKind.Null, down.GetProperty("overallNumber").ValueKind);
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
