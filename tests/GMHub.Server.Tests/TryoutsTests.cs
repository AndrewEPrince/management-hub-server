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

    // ---- a lineup changed by hand ----

    private static int[] Side(JsonElement game, string side) => [.. game.GetProperty(side).EnumerateArray().Select(s => s.GetInt32())];

    private static bool ByHand(JsonElement game) => game.TryGetProperty("byHand", out var on) && on.ValueKind == JsonValueKind.True;

    private static int[] Bench(JsonElement got, int round)
        => [.. got.GetProperty("bench").GetProperty(round.ToString()).EnumerateArray().Select(s => s.GetInt32())];

    /// <summary>A round's games as text, to tell whether anything about them changed.</summary>
    private static string Round(JsonElement got, int round)
        => string.Join(" | ", Games(got, round).OrderBy(g => g.GetProperty("lobby").GetInt32())
            .Select(g => $"{string.Join(",", Side(g, "blue"))} v {string.Join(",", Side(g, "orange"))}"));

    private static JsonElement Card(JsonElement got, int seat)
        => got.GetProperty("participants").EnumerateArray().Single(p => p.GetProperty("seat").GetInt32() == seat);

    [Fact]
    public async Task SwappingTwoPlayersOfAGame_ChangesTheirSides_AndTheGameIsSetByHand()
    {
        var session = await SessionWith(7);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var game = Games(got, 3).Single();
        var (blue, orange) = (Side(game, "blue"), Side(game, "orange"));
        Assert.All(got.GetProperty("rotations").EnumerateArray(), g => Assert.False(ByHand(g)));

        await Rpc("tryout.swap", new { sessionId = session, rotation = 3, lobby = 1, seat = blue[0], with = orange[0] });

        got = await Rpc("tryout.get", new { sessionId = session });
        game = Games(got, 3).Single();
        Assert.Equal(blue.Skip(1).Append(orange[0]).Order(), Side(game, "blue").Order());
        Assert.Equal(orange.Skip(1).Append(blue[0]).Order(), Side(game, "orange").Order());
        Assert.True(ByHand(game));
        // Only that game: every other is still the server's, and the tryout is as long as it was.
        Assert.Single(got.GetProperty("rotations").EnumerateArray(), ByHand);
        Assert.Equal(10, got.GetProperty("rotations").GetArrayLength());
    }

    [Fact]
    public async Task SwappingWithSomeoneSittingOut_PutsThemIn_AndTheOtherSits()
    {
        var session = await SessionWith(8);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var game = Games(got, 2).Single();
        var leaving = Side(game, "orange")[1];
        var sitting = Bench(got, 2);
        Assert.Equal(2, sitting.Length);

        await Rpc("tryout.swap", new { sessionId = session, rotation = 2, lobby = 1, seat = leaving, with = sitting[0] });

        got = await Rpc("tryout.get", new { sessionId = session });
        game = Games(got, 2).Single();
        Assert.Contains(sitting[0], Side(game, "orange"));
        Assert.DoesNotContain(leaving, Seats(game));
        Assert.Equal(3, Side(game, "blue").Length);
        Assert.Equal(3, Side(game, "orange").Length);
        Assert.Equal(new[] { leaving, sitting[1] }.Order(), Bench(got, 2).Order());
        Assert.True(ByHand(game));
    }

    [Fact]
    public async Task SwappingAcrossLobbies_ChangesBothGames_AndBothAreSetByHand()
    {
        var session = await SessionWith(13);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var first = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 1);
        var second = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 2);
        var (a, b) = (Side(first, "blue")[0], Side(second, "orange")[0]);
        var bench = Bench(got, 2);

        await Rpc("tryout.swap", new { sessionId = session, rotation = 2, lobby = 1, seat = a, with = b });

        got = await Rpc("tryout.get", new { sessionId = session });
        first = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 1);
        second = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 2);
        Assert.Contains(b, Side(first, "blue"));
        Assert.Contains(a, Side(second, "orange"));
        Assert.True(ByHand(first));
        Assert.True(ByHand(second));
        // Nobody twice in the round, the same people sitting it out, and teams of three.
        var playing = Seats(first).Concat(Seats(second)).ToList();
        Assert.Equal(12, playing.Distinct().Count());
        Assert.Equal(bench.Order(), Bench(got, 2).Order());
        Assert.All(new[] { first, second }, g => { Assert.Equal(3, Side(g, "blue").Length); Assert.Equal(3, Side(g, "orange").Length); });
    }

    [Fact]
    public async Task SomeoneMovedToTheBench_StaysThere_TheLobbyBesideIsKeptAsItWas()
    {
        var session = await SessionWith(14);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var first = Games(got, 3).Single(g => g.GetProperty("lobby").GetInt32() == 1);
        var beside = Games(got, 3).Single(g => g.GetProperty("lobby").GetInt32() == 2).GetRawText();
        var (leaving, coming) = (Side(first, "blue")[0], Bench(got, 3)[0]);

        await Rpc("tryout.swap", new { sessionId = session, rotation = 3, lobby = 1, seat = leaving, with = coming });

        // The whole round is the GM's now: the other lobby is as it was, and both are kept.
        got = await Rpc("tryout.get", new { sessionId = session });
        var second = Games(got, 3).Single(g => g.GetProperty("lobby").GetInt32() == 2);
        Assert.Equal(Seats(JsonDocument.Parse(beside).RootElement).Order(), Seats(second).Order());
        Assert.Contains(leaving, Bench(got, 3));
        Assert.All(Games(got, 3), g => Assert.True(ByHand(g)));
        Assert.Equal(2, got.GetProperty("rotations").EnumerateArray().Count(ByHand));

        // More people than another lobby needs are added: the round still stands as it was set.
        var set = Round(got, 3);
        for (var i = 0; i < 5; i++) await Rpc("tryout.addPlayer", new { sessionId = session, name = $"Later {i}" });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.StartsWith(set, Round(got, 3));
        var playing = Games(got, 3).SelectMany(Seats).ToList();
        Assert.Equal(playing.Count, playing.Distinct().Count());
        Assert.Equal(3, Games(got, 1).Count());
    }

    [Fact]
    public async Task AGameSetByHand_IsKept_ThroughAScore_AnAdd_AndALeaveOut_WhileTheRestAreDealt()
    {
        var session = await SessionWith(8);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var game = Games(got, 4).Single();
        var sitting = Bench(got, 4);
        await Rpc("tryout.swap", new { sessionId = session, rotation = 4, lobby = 1, seat = Side(game, "blue")[0], with = sitting[0] });
        got = await Rpc("tryout.get", new { sessionId = session });
        var set = Round(got, 4);
        var later = string.Join(" / ", Enumerable.Range(5, 6).Select(r => Round(got, r)));

        // A score in an earlier round deals the games to come again: not this one.
        await Rpc("tryout.setResult", new { sessionId = session, rotation = 1, lobby = 1, blue = 3, orange = 0 });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(set, Round(got, 4));
        Assert.True(ByHand(Games(got, 4).Single()));

        // Someone new: they sit that round out, and are dealt into others.
        await Rpc("tryout.addPlayer", new { sessionId = session, name = "Late Arrival" });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(set, Round(got, 4));
        Assert.Contains(8, Bench(got, 4));
        Assert.Contains(Enumerable.Range(2, 9).Where(r => r != 4), r => Seats(Games(got, r).Single()).Contains(8));

        // Someone who is not in it is left out: it stands, and they are in no game to come.
        var out_ = Bench(got, 4).First(s => s != 8);
        await Rpc("tryout.setLeftOut", new { sessionId = session, seat = out_, leftOut = true });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(set, Round(got, 4));
        Assert.True(ByHand(Games(got, 4).Single()));
        Assert.All(Enumerable.Range(2, 9), r => Assert.DoesNotContain(out_, Seats(Games(got, r).Single())));
        // The rounds after it were dealt again around all of this, and there are still ten.
        Assert.NotEqual(later, string.Join(" / ", Enumerable.Range(5, 6).Select(r => Round(got, r))));
        Assert.Equal(10, got.GetProperty("rotations").EnumerateArray().Max(g => g.GetProperty("rotationNumber").GetInt32()));

        // Its own score is typed in like any other, and it is the same game still.
        await Rpc("tryout.setResult", new { sessionId = session, rotation = 4, lobby = 1, blue = 1, orange = 2 });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(set, Round(got, 4));
    }

    [Fact]
    public async Task LeavingOutOrRemovingSomeoneInAGameSetByHand_DealsThatGameAgain()
    {
        var session = await SessionWith(8);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var game = Games(got, 3).Single();
        var brought = Bench(got, 3)[0];
        await Rpc("tryout.swap", new { sessionId = session, rotation = 3, lobby = 1, seat = Side(game, "blue")[0], with = brought });

        // Left out, they are in no game still to come: the game is the server's to deal again.
        await Rpc("tryout.setLeftOut", new { sessionId = session, seat = brought, leftOut = true });
        got = await Rpc("tryout.get", new { sessionId = session });
        game = Games(got, 3).Single();
        Assert.False(ByHand(game));
        Assert.DoesNotContain(brought, Seats(game));
        Assert.Equal(6, Seats(game).Distinct().Count());
        using (var db = Db()) Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_fixed;"));

        // Removed, the same. Whoever takes their seat number next is not in a game "set by hand".
        await Rpc("tryout.setLeftOut", new { sessionId = session, seat = brought, leftOut = false });
        got = await Rpc("tryout.get", new { sessionId = session });
        game = Games(got, 5).Single();
        var gone = Side(game, "orange")[0];
        await Rpc("tryout.swap", new { sessionId = session, rotation = 5, lobby = 1, seat = gone, with = Side(game, "blue")[0] });
        await Rpc("tryout.removePlayer", new { sessionId = session, seat = gone });
        await Rpc("tryout.addPlayer", new { sessionId = session, name = "In Their Seat" });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.All(got.GetProperty("rotations").EnumerateArray(), g => Assert.False(ByHand(g)));
        Assert.All(got.GetProperty("rotations").EnumerateArray(), g => Assert.Equal(6, Seats(g).Distinct().Count()));
        using (var db = Db()) Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_fixed;"));
    }

    [Fact]
    public async Task DealAgain_HandsTheRoundBackToTheServer()
    {
        var session = await SessionWith(13);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var dealt = Round(got, 2);
        var first = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 1);
        var second = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 2);
        await Rpc("tryout.swap", new { sessionId = session, rotation = 2, lobby = 1, seat = Side(first, "blue")[0], with = Side(second, "blue")[0] });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.NotEqual(dealt, Round(got, 2));

        await Rpc("tryout.dealAgain", new { sessionId = session, rotation = 2 });

        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(dealt, Round(got, 2));
        Assert.All(got.GetProperty("rotations").EnumerateArray(), g => Assert.False(ByHand(g)));
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_fixed;"));
    }

    [Fact]
    public async Task AGameWithAScore_CanBeCorrected_TheScoreStays_AndEachRecordFollowsTheLineup()
    {
        var session = await SessionWith(7);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var game = Games(got, 1).Single();
        var (wrong, right) = (Side(game, "blue")[0], Bench(got, 1).Single());
        await Rpc("tryout.setResult", new { sessionId = session, rotation = 1, lobby = 1, blue = 3, orange = 1 });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(3, Card(got, wrong).GetProperty("wins").GetInt32());
        Assert.True(Card(got, wrong).GetProperty("hasPlayed").GetBoolean());

        // It was the one sitting out who played, not the one the page showed.
        await Rpc("tryout.swap", new { sessionId = session, rotation = 1, lobby = 1, seat = wrong, with = right });

        got = await Rpc("tryout.get", new { sessionId = session });
        game = Games(got, 1).Single();
        Assert.Equal(3, game.GetProperty("blueWins").GetInt32());
        Assert.Equal(1, game.GetProperty("orangeWins").GetInt32());
        Assert.Contains(right, Side(game, "blue"));
        Assert.True(ByHand(game));
        Assert.Equal(new[] { wrong }, Bench(got, 1));
        Assert.Equal((3, 1, 1, true), (Card(got, right).GetProperty("wins").GetInt32(), Card(got, right).GetProperty("losses").GetInt32(),
            Card(got, right).GetProperty("played").GetInt32(), Card(got, right).GetProperty("hasPlayed").GetBoolean()));
        Assert.Equal((0, 0, 0, false), (Card(got, wrong).GetProperty("wins").GetInt32(), Card(got, wrong).GetProperty("losses").GetInt32(),
            Card(got, wrong).GetProperty("played").GetInt32(), Card(got, wrong).GetProperty("hasPlayed").GetBoolean()));

        // Someone left out since can be put into a game that has been played (they were there)...
        var other = Side(game, "orange")[0];
        await Rpc("tryout.setLeftOut", new { sessionId = session, seat = wrong, leftOut = true });
        await Rpc("tryout.swap", new { sessionId = session, rotation = 1, lobby = 1, seat = other, with = wrong });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Contains(wrong, Side(Games(got, 1).Single(), "orange"));
        Assert.Equal(1, Card(got, wrong).GetProperty("wins").GetInt32());
        // ...and with no game with a score to their name any more, the other can be removed, as
        // anyone who has not played can.
        Assert.False(Card(got, other).GetProperty("hasPlayed").GetBoolean());
        await Rpc("tryout.removePlayer", new { sessionId = session, seat = other });
        // Dealing again leaves a game with a score alone.
        await Rpc("tryout.dealAgain", new { sessionId = session, rotation = 1 });
        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Contains(wrong, Side(Games(got, 1).Single(), "orange"));
        Assert.True(ByHand(Games(got, 1).Single()));
    }

    [Fact]
    public async Task AChangeThatCannotBeMade_IsRefused_AndNothingChanges()
    {
        var session = await SessionWith(13);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var first = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 1);
        var second = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 2);
        var sitting = Bench(got, 2).Single();
        var blue = Side(first, "blue");
        // Someone sitting round 2 out is left out of the games to come.
        await Rpc("tryout.setLeftOut", new { sessionId = session, seat = sitting, leftOut = true });
        got = await Rpc("tryout.get", new { sessionId = session });
        first = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 1);
        second = Games(got, 2).Single(g => g.GetProperty("lobby").GetInt32() == 2);
        blue = Side(first, "blue");
        var before = got.GetProperty("rotations").GetRawText() + got.GetProperty("bench").GetRawText();

        var refused = new object[]
        {
            new { sessionId = session, rotation = 2, lobby = 1, seat = blue[0], with = sitting },             // left out, into a game to come
            new { sessionId = session, rotation = 2, lobby = 1, seat = blue[0], with = 99 },                  // nobody in that seat
            new { sessionId = session, rotation = 2, lobby = 1, seat = 99, with = blue[0] },
            new { sessionId = session, rotation = 2, lobby = 1, seat = blue[0], with = blue[0] },             // for themselves
            new { sessionId = session, rotation = 2, lobby = 1, seat = blue[0], with = blue[1] },             // the same team
            new { sessionId = session, rotation = 2, lobby = 1, seat = Side(second, "blue")[0], with = blue[0] },   // not in the game named
            new { sessionId = session, rotation = 2, lobby = 7, seat = blue[0], with = Side(second, "blue")[0] },   // no such game
            new { sessionId = session, rotation = 40, lobby = 1, seat = blue[0], with = Side(second, "blue")[0] },  // no such round
            new { sessionId = session, rotation = 2, lobby = 1, seat = blue[0] },                             // nobody to change for
            new { sessionId = session, rotation = 2, lobby = 1, seat = "0", with = 1 },
        };
        foreach (var args in refused)
        {
            var reply = await Send("tryout.swap", args);
            Assert.True(reply.StatusCode == HttpStatusCode.BadRequest, $"{JsonSerializer.Serialize(args)} answered {(int)reply.StatusCode}");
            Assert.False(string.IsNullOrWhiteSpace(JsonDocument.Parse(await reply.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()));
        }

        got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(before, got.GetProperty("rotations").GetRawText() + got.GetProperty("bench").GetRawText());
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_fixed;"));
    }

    [Fact]
    public async Task TwoChangesAtOnce_NeverPutAnyoneInARoundTwice()
    {
        var session = await SessionWith(13);
        var got = await Rpc("tryout.get", new { sessionId = session });
        var first = Games(got, 1).Single(g => g.GetProperty("lobby").GetInt32() == 1);
        var second = Games(got, 1).Single(g => g.GetProperty("lobby").GetInt32() == 2);
        var sitting = Bench(got, 1).Single();

        // Two pages bring the same player in from the bench, into different games. One of them
        // finds the lineup changed; whichever it is, nobody ends up in two games.
        var replies = await Task.WhenAll(
            Send("tryout.swap", new { sessionId = session, rotation = 1, lobby = 1, seat = Side(first, "blue")[0], with = sitting }),
            Send("tryout.swap", new { sessionId = session, rotation = 1, lobby = 2, seat = Side(second, "blue")[0], with = sitting }));

        Assert.All(replies, r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest));
        got = await Rpc("tryout.get", new { sessionId = session });
        var playing = Games(got, 1).SelectMany(Seats).ToList();
        Assert.Equal(12, playing.Count);
        Assert.Equal(12, playing.Distinct().Count());
        Assert.Equal(13, playing.Concat(Bench(got, 1)).Distinct().Count());
    }

    [Fact]
    public async Task DeletingASession_ForgetsItsGamesSetByHand()
    {
        var session = await SessionWith(7);
        var game = Games(await Rpc("tryout.get", new { sessionId = session }), 1).Single();
        await Rpc("tryout.swap", new { sessionId = session, rotation = 1, lobby = 1, seat = Side(game, "blue")[0], with = Side(game, "orange")[0] });
        using var db = Db();
        Assert.Equal(1, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_fixed;"));

        await Rpc("tryout.deleteSession", new { sessionId = session });

        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_fixed;"));
    }

    [Fact]
    public async Task WhatACardShows_IsKeptForEachPerson()
    {
        Assert.True((await _gm.GetAsync("/api/prefs/tryout-cards")).IsSuccessStatusCode);
        var nothing = JsonDocument.Parse(await (await _gm.GetAsync("/api/prefs/tryout-cards")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Null, nothing.GetProperty("value").ValueKind);

        var saved = await _gm.PostAsJsonAsync("/api/prefs/tryout-cards", new { points = true, games = true, scores = false, diff = false });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var mine = JsonDocument.Parse(await (await _gm.GetAsync("/api/prefs/tryout-cards")).Content.ReadAsStringAsync()).RootElement.GetProperty("value");
        Assert.True(mine.GetProperty("games").GetBoolean());
        Assert.False(mine.GetProperty("diff").GetBoolean());
        // Signed out, there is nothing to read.
        var stranger = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        stranger.DefaultRequestHeaders.Add("X-GMHub-Request", "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/api/prefs/tryout-cards")).StatusCode);
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
