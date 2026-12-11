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
/// Tryouts through the hub's own requests: leaving players out and bringing them back, always
/// in, and scored games kept whoever comes and goes.
/// </summary>
[Collection("server")]
public sealed class TryoutsTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_tryouts_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public TryoutsTests()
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

    private async Task<HttpResponseMessage> Send(string method, object args)
        => await _gm.PostAsJsonAsync("/api/rpc", new { method, @params = args });

    private async Task<JsonElement> Rpc(string method, object args)
    {
        var reply = await Send(method, args);
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await reply.Content.ReadAsStringAsync()).RootElement.GetProperty("result");
    }

    private async Task<long> SessionWith(int players)
    {
        var session = (await Rpc("tryout.createSession", new { name = "Elite tryout" })).GetProperty("sessionId").GetInt64();
        for (var i = 0; i < players; i++) await Rpc("tryout.addPlayer", new { sessionId = session, name = $"Player {i}" });
        return session;
    }

    private static IEnumerable<JsonElement> Games(JsonElement got, int round)
        => got.GetProperty("rotations").EnumerateArray().Where(r => r.GetProperty("rotationNumber").GetInt32() == round);

    private static IEnumerable<int> Seats(JsonElement game)
        => game.GetProperty("blue").EnumerateArray().Concat(game.GetProperty("orange").EnumerateArray()).Select(s => s.GetInt32());

    [Fact]
    public async Task LeavingSomeoneOut_KeepsTheScoredGames_AndDealsThemOutOfTheRest()
    {
        var session = await SessionWith(7);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var round1 = Games(got, 1).Single();
        var played = Seats(round1).First();
        await Rpc("tryout.setResult", new { sessionId = session, rotation = 1, lobby = 1, blue = 3, orange = 1 });
        var before = (await Rpc("tryout.get", new { sessionId = session })).GetProperty("rotations")
            .EnumerateArray().First().GetRawText();

        await Rpc("tryout.setLeftOut", new { sessionId = session, seat = played, leftOut = true });

        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(before, Games(got, 1).Single().GetRawText());
        for (var round = 2; round <= 10; round++)
            Assert.DoesNotContain(played, Seats(Games(got, round).Single()));
        var card = got.GetProperty("participants").EnumerateArray().Single(p => p.GetProperty("seat").GetInt32() == played);
        Assert.True(card.GetProperty("leftOut").GetBoolean());
        Assert.True(card.GetProperty("hasPlayed").GetBoolean());
        Assert.Equal(1, card.GetProperty("played").GetInt32());

        // Brought back, they are dealt in again.
        await Rpc("tryout.setLeftOut", new { sessionId = session, seat = played, leftOut = false });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Contains(Enumerable.Range(2, 9), r => Seats(Games(got, r).Single()).Contains(played));
    }

    [Fact]
    public async Task SomeoneWhoHasPlayed_CannotBeRemoved_ButSomeoneWhoHasntCan()
    {
        var session = await SessionWith(7);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var round1 = Games(got, 1).Single();
        await Rpc("tryout.setResult", new { sessionId = session, rotation = 1, lobby = 1, blue = 3, orange = 1 });

        var refused = await Send("tryout.removePlayer", new { sessionId = session, seat = Seats(round1).First() });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        var sat = Enumerable.Range(0, 7).Single(s => !Seats(round1).Contains(s));
        await Rpc("tryout.removePlayer", new { sessionId = session, seat = sat });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(6, got.GetProperty("participants").GetArrayLength());
    }

    [Fact]
    public async Task AnAlwaysInPlayer_IsInEveryGame_AndTheLastGameIsMarked()
    {
        var session = await SessionWith(8);

        await Rpc("tryout.setAlwaysIn", new { sessionId = session, seat = 3, alwaysIn = true });

        var got = await Rpc("tryout.get", new { sessionId = session });
        var rounds = got.GetProperty("rotations").EnumerateArray().Select(r => r.GetProperty("rotationNumber").GetInt32()).Distinct().ToList();
        Assert.All(rounds, r => Assert.Contains(3, Seats(Games(got, r).Single())));
        Assert.Equal(rounds.Max(), got.GetProperty("finalRound").GetInt32());
        Assert.True(got.GetProperty("participants").EnumerateArray().Single(p => p.GetProperty("seat").GetInt32() == 3)
            .GetProperty("alwaysIn").GetBoolean());
    }

    [Fact]
    public async Task NoMoreThanTwoCanBeAlwaysIn()
    {
        var session = await SessionWith(8);
        await Rpc("tryout.setAlwaysIn", new { sessionId = session, seat = 0, alwaysIn = true });
        await Rpc("tryout.setAlwaysIn", new { sessionId = session, seat = 1, alwaysIn = true });

        var third = await Send("tryout.setAlwaysIn", new { sessionId = session, seat = 2, alwaysIn = true });

        Assert.Equal(HttpStatusCode.BadRequest, third.StatusCode);
        var got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(2, got.GetProperty("participants").EnumerateArray().Count(p => p.GetProperty("alwaysIn").GetBoolean()));
    }

    [Fact]
    public async Task TwoLobbiesScoredAtOnce_BothScoresStay()
    {
        var session = await SessionWith(12);
        var got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(2, Games(got, 1).Count());

        // Both lobbies' scores arrive together, each followed by a deal of the games to come.
        await Task.WhenAll(
            Rpc("tryout.setResult", new { sessionId = session, rotation = 1, lobby = 1, blue = 3, orange = 1 }),
            Rpc("tryout.setResult", new { sessionId = session, rotation = 1, lobby = 2, blue = 0, orange = 3 }));

        got = await Rpc("tryout.get", new { sessionId = session });
        var scores = Games(got, 1).OrderBy(g => g.GetProperty("lobby").GetInt32())
            .Select(g => $"{g.GetProperty("blueWins")}-{g.GetProperty("orangeWins")}").ToList();
        Assert.Equal(["3-1", "0-3"], scores);
    }

    [Fact]
    public async Task ARemovedPlayersSitOuts_DoNotPassToWhoeverTakesTheirSeat()
    {
        var session = await SessionWith(7);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var sat = got.GetProperty("bench").GetProperty("1").EnumerateArray().Single().GetInt32();
        await Rpc("tryout.setResult", new { sessionId = session, rotation = 1, lobby = 1, blue = 3, orange = 1 });

        await Rpc("tryout.removePlayer", new { sessionId = session, seat = sat });

        using var db = Db();
        Assert.DoesNotContain(sat.ToString(), db.ExecuteScalar<string>(
            "SELECT bench_seats FROM tryout_bench WHERE session_id = @session AND rotation_number = 1;", new { session }));
    }

    [Fact]
    public async Task DeletingASession_ForgetsWhoWasLeftOut()
    {
        var session = await SessionWith(6);
        await Rpc("tryout.setLeftOut", new { sessionId = session, seat = 2, leftOut = true });

        await Rpc("tryout.deleteSession", new { sessionId = session });

        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_seats;"));
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
