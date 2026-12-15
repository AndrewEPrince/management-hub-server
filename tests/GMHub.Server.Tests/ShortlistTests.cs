using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GMHub.Server.Tests;

/// <summary>
/// Taking players off a shortlist through the hub's own requests, once the list has been
/// put in a different order from the one the players were added in.
/// </summary>
[Collection("server")]
public sealed class ShortlistTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private const string Franchise = "The Shrine";
    private const int Elite = 3;

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_shortlist_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public ShortlistTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.AddSingleton<IDiscord>(_discord)));

        _gm = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        _gm.DefaultRequestHeaders.Add("X-GMHub-Request", "1");
        SignIn(_gm, Gm).GetAwaiter().GetResult();

        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', @Franchise);", new { Franchise });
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

    private async Task SignIn(HttpClient browser, DiscordUser user)
    {
        var toDiscord = await browser.GetAsync("/auth/discord/start");
        var state = System.Web.HttpUtility.ParseQueryString(toDiscord.Headers.Location!.Query)["state"];
        _discord.NextUser = user;
        await browser.GetAsync($"/auth/discord/callback?code=a-code&state={Uri.EscapeDataString(state!)}");
    }

    private async Task<JsonElement> Rpc(string method, object args)
    {
        var reply = await _gm.PostAsJsonAsync("/api/rpc", new { method, @params = args });
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await reply.Content.ReadAsStringAsync()).RootElement.GetProperty("result");
    }

    private async Task<long> Add(string name)
    {
        await Rpc("shortlist.add", new { tierId = Elite, playerName = name });
        using var db = Db();
        return db.ExecuteScalar<long>("SELECT entry_id FROM shortlist_entries WHERE player_name = @name;", new { name });
    }

    private List<string> Order()
    {
        using var db = Db();
        return db.Query<string>(
            "SELECT player_name || ':' || rank FROM shortlist_entries WHERE tier_id = @Elite ORDER BY rank;", new { Elite }).ToList();
    }

    [Fact]
    public async Task RemovingAPlayer_AfterTheListWasReordered_ClosesTheGap()
    {
        var ash = await Add("Ash");
        await Add("Bram");
        await Add("Cole");
        await Add("Dex");
        var eli = await Add("Eli");

        // Eli dragged up to 2nd, so the players below Ash are no longer in the order they were added.
        await Rpc("shortlist.reorder", new { entryId = eli, newRank = 2 });
        Assert.Equal(["Ash:1", "Eli:2", "Bram:3", "Cole:4", "Dex:5"], Order());

        await Rpc("shortlist.remove", new { entryId = ash });

        Assert.Equal(["Eli:1", "Bram:2", "Cole:3", "Dex:4"], Order());
    }

    [Fact]
    public async Task RemovingFromTheMiddle_AndTheBottom_KeepsTheRanksOneToN()
    {
        await Add("Ash");
        var bram = await Add("Bram");
        await Add("Cole");
        var dex = await Add("Dex");
        await Rpc("shortlist.reorder", new { entryId = dex, newRank = 1 });

        await Rpc("shortlist.remove", new { entryId = bram });
        Assert.Equal(["Dex:1", "Ash:2", "Cole:3"], Order());

        using (var db = Db())
            await Rpc("shortlist.remove", new { entryId = db.ExecuteScalar<long>("SELECT entry_id FROM shortlist_entries WHERE player_name = 'Cole';") });
        Assert.Equal(["Dex:1", "Ash:2"], Order());

        // Someone already gone: nothing changes, and nothing fails.
        await Rpc("shortlist.remove", new { entryId = bram });
        Assert.Equal(["Dex:1", "Ash:2"], Order());
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
