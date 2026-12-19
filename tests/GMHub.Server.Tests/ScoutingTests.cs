using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using GMHub.Data.Repositories;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GMHub.Server.Tests;

/// <summary>
/// The scouting page, through the real server. The promise being tested is the one made to
/// the GM: a scout reaches the longlist players in the tiers they were given, their own
/// ratings of them, and nothing else.
/// </summary>
[Collection("server")]
public sealed class ScoutingTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Dace = new("333", "Dace");
    private static readonly DiscordUser Rook = new("444", "Rook");

    private const long Elite = 3, Veteran = 4, Amateur = 9;
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_scout_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    // Longlist entry ids, by player.
    private readonly long _kestrel, _halcyard, _minnow;

    public ScoutingTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.AddSingleton<IDiscord>(_discord)));

        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();

        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', @Franchise);", new { Franchise });
        db.Execute("INSERT INTO franchises (franchise_id, franchise_name) VALUES (1, @Franchise);", new { Franchise });
        db.Execute("INSERT INTO teams (franchise_id, tier_id, name) VALUES (1, @Elite, 'Kirin'), (1, @Veteran, 'Kitsune');", new { Elite, Veteran });

        // The league's pool: two Elite players, one Veteran, and one in a tier the franchise
        // has no team in.
        Pool(db, "R1", "Kestrel", Elite, 1512);
        Pool(db, "R2", "Mossback", Elite, 1488);
        Pool(db, "R3", "Halcyard", Veteran, 1403);
        Pool(db, "R4", "Minnow", Amateur, 900);

        // On the longlist: Kestrel, Halcyard and Minnow. The GM has decided things about Kestrel.
        foreach (var (id, name) in new[] { ("R1", "Kestrel"), ("R3", "Halcyard"), ("R4", "Minnow") })
            LonglistRepository.Add(db, Franchise, id, name);
        _kestrel = Entry(db, "R1");
        _halcyard = Entry(db, "R3");
        _minnow = Entry(db, "R4");
        LonglistRepository.SetDesignation(db, _kestrel, "draft");
        LonglistRepository.SetPriority(db, _kestrel, true);
        LonglistRepository.SetTargetRound(db, _kestrel, 2);
    }

    private static void Pool(SqliteConnection db, string rscId, string name, long tier, double mmr) => db.Execute(
        """
        INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, current_mmr, contract_status, synced_at)
        VALUES (@rscId, @name, @tier, @mmr, @mmr, 'Free Agent', 'now');
        """, new { rscId, name, tier, mmr });

    private static long Entry(SqliteConnection db, string rscId)
        => db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id = @rscId;", new { rscId });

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

    /// <summary>A scout who has joined, been accepted, and been given these tiers.</summary>
    private async Task<HttpClient> Scout(DiscordUser user, params long[] tiers)
    {
        var browser = Browser();
        var link = (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString();
        await SignIn(browser, user, link);
        await _gm.PostAsync($"/api/team/members/{user.Id}/accept", null);
        foreach (var tier in tiers)
            await _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/tiers", new { tierId = tier, on = true });
        return browser;
    }

    private static async Task<string[]> Names(HttpClient browser)
        => (await Json(await browser.GetAsync("/api/scout"))).GetProperty("players")
            .EnumerateArray().Select(p => p.GetProperty("name").GetString()!).ToArray();

    /// <summary>Puts a pool player on this person's own list, by searching as the page does.</summary>
    private static async Task Take(HttpClient browser, string rscId)
        => Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/scout/add", new { rscId })).StatusCode);

    // ---- what a scout is shown ----

    [Fact]
    public async Task AScoutsListStartsEmpty_AndHoldsOnlyWhatTheyAdd_InsideTheirTiers()
    {
        var eliteOnly = await Scout(Dace, Elite);
        var both = await Scout(Rook, Elite, Veteran);

        // Kestrel and Halcyard are on the longlist, in their tiers, and neither scout is shown them.
        Assert.Empty(await Names(eliteOnly));
        Assert.Empty(await Names(both));

        await Take(eliteOnly, "R1");
        await Take(both, "R1");
        await Take(both, "R3");
        Assert.Equal(HttpStatusCode.Forbidden, (await eliteOnly.PostAsJsonAsync("/api/scout/add", new { rscId = "R3" })).StatusCode);

        Assert.Equal(["Kestrel"], await Names(eliteOnly));
        Assert.Equal(["Halcyard", "Kestrel"], await Names(both));
    }

    [Fact]
    public async Task AScoutIsNeverSentATierOrAnMmr()
    {
        var both = await Scout(Rook, Elite, Veteran);
        await Take(both, "R1");
        await Take(both, "R3");

        var page = (await Json(await both.GetAsync("/api/scout"))).GetRawText();
        var search = (await Json(await both.GetAsync("/api/scout/search?q=al"))).GetRawText();
        var entry = (await Json(await both.GetAsync("/api/scout"))).GetProperty("players")[0].GetProperty("id").GetInt64();
        var history = (await Json(await both.GetAsync($"/api/scout/history/{entry}"))).GetRawText();

        foreach (var sent in new[] { page, search, history })
        {
            Assert.DoesNotContain("tier", sent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("mmr", sent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Elite", sent);
            Assert.DoesNotContain("Veteran", sent);
        }
    }

    [Fact]
    public async Task AScoutWithNoTiers_IsShownNobody()
    {
        var scout = await Scout(Dace);

        var page = await Json(await scout.GetAsync("/api/scout"));

        Assert.False(page.GetProperty("canScout").GetBoolean());
        Assert.Equal(0, page.GetProperty("players").GetArrayLength());
    }

    [Fact]
    public async Task AScoutIsNeverSentTheGmsDecisions_OrAnotherScoutsWork()
    {
        var dace = await Scout(Dace, Elite);
        var rook = await Scout(Rook, Elite);
        await Take(dace, "R1");
        await Take(rook, "R1");
        await rook.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 9 });
        await rook.PostAsJsonAsync("/api/scout/note", new { entryId = _kestrel, note = "ROOK-PRIVATE-NOTE" });

        var raw = await (await dace.GetAsync("/api/scout")).Content.ReadAsStringAsync();

        // Checked on the text of the reply, so it does not matter what a field would be called.
        Assert.DoesNotContain("ROOK-PRIVATE-NOTE", raw);
        Assert.DoesNotContain("draft", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("priority", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("round", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("overall", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Rook", raw);

        // Dace's own sheet for Kestrel is still blank: Rook's 9 is not theirs.
        var kestrel = JsonDocument.Parse(raw).RootElement.GetProperty("players")[0];
        Assert.All(kestrel.GetProperty("ratings").EnumerateArray(), r => Assert.Equal(JsonValueKind.Null, r.ValueKind));
        Assert.Equal("", kestrel.GetProperty("note").GetString());
    }

    [Fact]
    public async Task SomeoneWaitingToBeAccepted_ReachesNothing()
    {
        var waiting = Browser();
        var link = (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString();
        await SignIn(waiting, Dace, link);

        Assert.Equal(HttpStatusCode.Unauthorized, (await waiting.GetAsync("/api/scout")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await waiting.GetAsync("/api/scout/search?q=kes")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await waiting.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 5 })).StatusCode);
    }

    [Fact]
    public async Task TheGmScoutsEveryTierTheFranchiseHas_AndNoOthers()
    {
        // The GM's own list starts empty too, and takes players from both of the franchise's tiers.
        Assert.Empty(await Names(_gm));

        await Take(_gm, "R1");
        await Take(_gm, "R3");
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.PostAsJsonAsync("/api/scout/add", new { rscId = "R4" })).StatusCode);

        Assert.Equal(["Halcyard", "Kestrel"], await Names(_gm));
    }

    // ---- rating ----

    [Fact]
    public async Task AScoutsRatingsAndNoteAreSavedAsTheirOwn()
    {
        var dace = await Scout(Dace, Elite);
        var rook = await Scout(Rook, Elite);
        await Take(dace, "R1");
        await Take(rook, "R1");

        await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 8 });
        await dace.PostAsJsonAsync("/api/scout/note", new { entryId = _kestrel, note = "Best first touch in the lobby." });
        await rook.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 3 });

        var mine = (await Json(await dace.GetAsync("/api/scout"))).GetProperty("players")[0];
        Assert.Equal(8, mine.GetProperty("ratings")[0].GetInt64());
        Assert.Equal("Best first touch in the lobby.", mine.GetProperty("note").GetString());

        // Both sheets exist side by side, each under the scout who made it.
        using var db = Db();
        var sheets = LonglistRepository.List(db, Franchise).Single(e => e.EntryId == _kestrel).Sheets;
        Assert.Equal(8, sheets.Single(s => s.Scout == "333").Possession);
        Assert.Equal(3, sheets.Single(s => s.Scout == "444").Possession);
        Assert.Equal("Dace", sheets.Single(s => s.Scout == "333").ScoutName);
    }

    [Fact]
    public async Task ARatingCanBeUndone()
    {
        var dace = await Scout(Dace, Elite);
        await Take(dace, "R1");
        await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "personality", value = 6 });

        await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "personality", value = (long?)null });

        // Still on their list with nothing rated: undoing a rating does not take the player away.
        var mine = (await Json(await dace.GetAsync("/api/scout"))).GetProperty("players")[0];
        Assert.Equal(JsonValueKind.Null, mine.GetProperty("ratings")[3].ValueKind);
    }

    [Fact]
    public async Task AScoutCannotRateAPlayerOutsideTheirTiers_ByGuessingTheId()
    {
        var eliteOnly = await Scout(Dace, Elite);

        var rating = await eliteOnly.PostAsJsonAsync("/api/scout/rating", new { entryId = _halcyard, category = "possession", value = 7 });
        var note = await eliteOnly.PostAsJsonAsync("/api/scout/note", new { entryId = _halcyard, note = "should not save" });
        var history = await eliteOnly.GetAsync($"/api/scout/history/{_halcyard}");

        Assert.Equal(HttpStatusCode.NotFound, rating.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, note.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, history.StatusCode);
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM scout_ratings;"));
    }

    [Fact]
    public async Task AScoutCannotRateAPlayerWhoIsNotOnTheirList_ByGuessingTheId()
    {
        // Kestrel is on the longlist and in this scout's tier, but not on their list: guessing
        // ids must not be a way to find out who the franchise is looking at.
        var eliteOnly = await Scout(Dace, Elite);

        var rating = await eliteOnly.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 7 });
        var note = await eliteOnly.PostAsJsonAsync("/api/scout/note", new { entryId = _kestrel, note = "should not save" });
        var history = await eliteOnly.GetAsync($"/api/scout/history/{_kestrel}");
        var nobody = await eliteOnly.PostAsJsonAsync("/api/scout/rating", new { entryId = 99999, category = "possession", value = 7 });

        Assert.Equal(HttpStatusCode.NotFound, rating.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, note.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, history.StatusCode);
        // Told apart from a player who does not exist by nothing at all.
        Assert.Equal(await nobody.Content.ReadAsStringAsync(), await rating.Content.ReadAsStringAsync());
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM scout_ratings;"));
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_scout_players;"));
    }

    [Fact]
    public async Task TakingATierAway_TakesItsPlayersAwayAtOnce()
    {
        var dace = await Scout(Dace, Elite);
        await Take(dace, "R1");
        Assert.True((await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 4 })).IsSuccessStatusCode);
        Assert.Equal(["Kestrel"], await Names(dace));

        await _gm.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Elite, on = false });

        Assert.Empty(await Names(dace));
        Assert.Equal(HttpStatusCode.NotFound, (await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 7 })).StatusCode);

        // Nothing was deleted: given the tier back, the player and the rating are there again.
        await _gm.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Elite, on = true });
        var back = (await Json(await dace.GetAsync("/api/scout"))).GetProperty("players")[0];
        Assert.Equal("Kestrel", back.GetProperty("name").GetString());
        Assert.Equal(4, back.GetProperty("ratings")[0].GetInt64());
    }

    [Theory]
    [InlineData("possession", 0)]
    [InlineData("possession", 11)]
    [InlineData("speed", 5)]
    public async Task ARatingThatIsNotOneToTenInARealCategory_IsRefused(string category, long value)
    {
        var dace = await Scout(Dace, Elite);

        var refused = await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category, value });

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    // ---- adding players ----

    [Fact]
    public async Task SearchSaysWhoCanBeAdded_AndGivesNothingAwayAboutOtherTiers()
    {
        var eliteOnly = await Scout(Dace, Elite);

        async Task<JsonElement> Found(string q) => (await Json(await eliteOnly.GetAsync($"/api/scout/search?q={q}"))).GetProperty("results");
        async Task<string> State(string q) => (await Found(q))[0].GetProperty("state").GetString()!;

        // Kestrel is on the longlist and Mossback is not: the search says the same of both.
        Assert.Equal("ok", await State("kestrel"));
        Assert.Equal("ok", await State("mossback"));
        // Halcyard IS on the longlist, but in a tier this scout does not cover: not found at all.
        Assert.Equal(0, (await Found("halcyard")).GetArrayLength());

        // Once added, a player is marked as on this scout's own list, and only then.
        await Take(eliteOnly, "R1");
        Assert.Equal("mine", await State("kestrel"));
        Assert.Equal("ok", await State("mossback"));
    }

    [Fact]
    public async Task AScoutAddsAPlayerInTheirTier_AndCannotAddOneOutsideIt()
    {
        var eliteOnly = await Scout(Dace, Elite);

        var added = await eliteOnly.PostAsJsonAsync("/api/scout/add", new { rscId = "R2" });
        var refused = await eliteOnly.PostAsJsonAsync("/api/scout/add", new { rscId = "R3" });
        var unknown = await eliteOnly.PostAsJsonAsync("/api/scout/add", new { rscId = "nobody" });

        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        Assert.Equal(["Mossback"], await Names(eliteOnly));
        // The reply names the player's card, so the page can open them; and they are on the longlist now.
        using var db = Db();
        Assert.Equal(Entry(db, "R2"), (await Json(added)).GetProperty("id").GetInt64());
        Assert.True((await Json(added)).GetProperty("added").GetBoolean());
    }

    [Fact]
    public async Task APlayersPastSeasonsComeWithAnAllSeasonsLine()
    {
        var dace = await Scout(Dace, Elite);
        await Take(dace, "R1");
        using (var db = Db())
        {
            db.Execute(
                """
                INSERT INTO player_stats (rsc_id, season, season_num, tier_id, player_name, team, games_played, wins, losses, synced_at)
                VALUES ('R1', 'S26', 26, 3, 'Kestrel', 'Kirin', 30, 20, 10, 'now'),
                       ('R1', 'S25', 25, 3, 'Kestrel', 'Kirin', 10, 4, 6, 'now');
                """);
        }

        var history = await Json(await dace.GetAsync($"/api/scout/history/{_kestrel}"));

        Assert.Equal(["S26", "S25"], history.GetProperty("seasons").EnumerateArray().Select(s => s.GetProperty("season").GetString()).ToArray());
        Assert.Equal(40, history.GetProperty("all").GetProperty("gp").GetInt64());
        Assert.Equal(24, history.GetProperty("all").GetProperty("wins").GetInt64());
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
