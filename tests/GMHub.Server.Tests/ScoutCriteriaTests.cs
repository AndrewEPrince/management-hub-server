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
/// The scouting criteria: what scouts rate a player on, which the GM chooses (Settings >
/// Scouting). The original five stay in the hub's own columns with the hub's own numbers;
/// criteria the GM adds are the server's; removing one keeps its ratings; and only "delete for
/// good" destroys any.
/// </summary>
[Collection("server")]
public sealed class ScoutCriteriaTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const long Elite = 3;
    private const string Franchise = "The Shrine";
    private static readonly string[] Five = ["possession", "defRotations", "offRotations", "personality", "decisionMaking"];

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_criteria_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;
    private readonly long _kestrel;
    private readonly long _wren;

    public ScoutCriteriaTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.AddSingleton<IDiscord>(_discord)));

        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();

        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', @Franchise);", new { Franchise });
        db.Execute("INSERT INTO franchises (franchise_id, franchise_name) VALUES (1, @Franchise);", new { Franchise });
        db.Execute("INSERT INTO teams (franchise_id, tier_id, name) VALUES (1, @Elite, 'Kirin');", new { Elite });
        db.Execute(
            """
            INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, current_mmr, contract_status, keeper_round, synced_at) VALUES
                ('R1', 'Kestrel', @Elite, 1512, 1512, 'Free Agent', 4, 'now'),
                ('R2', 'Wren',    @Elite, 1480, 1480, 'Free Agent', NULL, 'now'),
                ('R3', 'Pipit',   @Elite, 1450, 1450, 'Free Agent', NULL, 'now'),
                ('R4', 'Siskin',  @Elite, 1440, 1440, 'Free Agent', NULL, 'now');
            """, new { Elite });
        LonglistRepository.Add(db, Franchise, "R1", "Kestrel");
        LonglistRepository.Add(db, Franchise, "R2", "Wren");
        _kestrel = db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id = 'R1';");
        _wren = db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id = 'R2';");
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

    /// <summary>Puts pool players on this person's own scouting list, as their search does: a
    /// scout's list starts empty, and they can rate only who is on it.</summary>
    private static async Task Take(HttpClient browser, params string[] rscIds)
    {
        foreach (var rscId in rscIds)
            Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/scout/add", new { rscId })).StatusCode);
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

    /// <summary>A scout's sheet in the original five, put straight in, as the hub stores it.</summary>
    private void Sheet(long entryId, string scout, string name, long?[] r, string? note = null)
    {
        using var db = Db();
        db.Execute(
            """
            INSERT INTO scout_ratings (entry_id, scout, possession, def_rotations, off_rotations, personality, decision_making, note, updated_at)
            VALUES (@entryId, @scout, @p, @d, @o, @pe, @dm, @note, '2026-12-02T15:00:00Z');
            """, new { entryId, scout, p = r[0], d = r[1], o = r[2], pe = r[3], dm = r[4], note });
        LonglistRepository.NameScout(db, scout, name);
    }

    /// <summary>Three scouts on Kestrel and two of them on Wren, so habits are measured across players.</summary>
    private void ThreeScouts()
    {
        Sheet(_kestrel, "9001", "Avocet", [7, 6, 8, 7, 6], "Reads the play well.");
        Sheet(_kestrel, "9002", "Mopsy", [8, 7, 8, 8, 7]);
        Sheet(_kestrel, "9003", "Dunlin", [2, 3, 2, 9, 3], "One laggy game.");
        Sheet(_wren, "9001", "Avocet", [5, 6, 5, 7, 6]);
        Sheet(_wren, "9003", "Dunlin", [9, 9, 9, 8, 9]);
    }

    private async Task<JsonElement> Longlist() => await Rpc(_gm, "longlist.get", new { });

    private async Task<JsonElement> Card(long entryId)
        => (await Longlist()).GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("entryId").GetInt64() == entryId);

    private async Task<JsonElement> Scouts(long entryId)
    {
        var reply = await _gm.GetAsync($"/api/longlist/{entryId}/scouts");
        Assert.True(reply.StatusCode == HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        return await Json(reply);
    }

    private static JsonElement Row(JsonElement card, string name)
        => card.GetProperty("scouts").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);

    private static double?[] Doubles(JsonElement array)
        => array.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble()).ToArray();

    private static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetDouble();

    private static long?[] Longs(JsonElement array)
        => array.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (long?)null : v.GetInt64()).ToArray();

    private static string[] Keys(JsonElement criteria)
        => criteria.EnumerateArray().Select(c => c.GetProperty("key").GetString()!).ToArray();

    private static long?[] MineOf(JsonElement scoutPage, long entryId)
        => Longs(scoutPage.GetProperty("players").EnumerateArray().Single(p => p.GetProperty("id").GetInt64() == entryId).GetProperty("ratings"));

    private async Task<JsonElement> Settings()
    {
        var reply = await _gm.GetAsync("/api/scout-criteria");
        Assert.True(reply.StatusCode == HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        return await Json(reply);
    }

    /// <summary>Adds a criterion as the GM and gives back its key.</summary>
    private async Task<string> Add(string label, string? @short = null)
    {
        var reply = await _gm.PostAsJsonAsync("/api/scout-criteria", new { label, @short });
        Assert.True(reply.StatusCode == HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        return (await Json(reply)).GetProperty("key").GetString()!;
    }

    private async Task<HttpResponseMessage> Do(string key, string what, HttpClient? browser = null)
        => await (browser ?? _gm).PostAsJsonAsync($"/api/scout-criteria/{key}/{what}", new { });

    private static async Task<string> Error(HttpResponseMessage reply) => (await Json(reply)).GetProperty("error").GetString()!;

    private async Task<bool> DunlinChanged()
        => Row(await Scouts(_kestrel), "Dunlin").GetProperty("changedSinceLeftOut").GetBoolean();

    // ---- the original five ----

    [Fact]
    public async Task TheOriginalFiveAreThere_InOrder_UnderTheirOldNames()
    {
        ThreeScouts();

        var state = await Longlist();
        Assert.Equal(Five, state.GetProperty("categories").EnumerateArray().Select(c => c.GetString()!).ToArray());
        Assert.Equal(Five, Keys(state.GetProperty("criteria")));
        Assert.Equal(["Possession", "Defensive rotations", "Offensive rotations", "Personality", "Decision making"],
            state.GetProperty("criteria").EnumerateArray().Select(c => c.GetProperty("label").GetString()!).ToArray());
        Assert.Equal(["POS", "DEF", "OFF", "PER", "DEC"],
            state.GetProperty("criteria").EnumerateArray().Select(c => c.GetProperty("short").GetString()!).ToArray());
        Assert.False(string.IsNullOrEmpty(state.GetProperty("criteriaRev").GetString()));

        var settings = await Settings();
        Assert.Equal(Five, Keys(settings.GetProperty("criteria")));
        Assert.Empty(settings.GetProperty("removed").EnumerateArray());
        Assert.Equal(5, settings.GetProperty("criteria")[0].GetProperty("ratings").GetInt32());   // five sheets rated possession
        Assert.Equal(3, settings.GetProperty("criteria")[0].GetProperty("scouts").GetInt32());    // from three scouts
        Assert.Equal(ScoutCriteria.MaxActive, settings.GetProperty("max").GetInt32());
    }

    /// <summary>
    /// The server works every score out itself now. With the original five it must come to
    /// exactly what the hub's own code comes to, digit for digit, on any ratings at all, with
    /// nothing left out and with some left out.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task WithTheOriginalFive_EveryNumberIsTheHubsOwn_ToTheLastDigit(int seed)
    {
        var random = new Random(seed);
        long pipit, siskin;
        using (var db = Db())
        {
            LonglistRepository.Add(db, Franchise, "R3", "Pipit");
            LonglistRepository.Add(db, Franchise, "R4", "Siskin");
            pipit = db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id = 'R3';");
            siskin = db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id = 'R4';");
        }
        var scouts = new[] { ("9001", "Avocet"), ("9002", "Mopsy"), ("9003", "Dunlin"), ("9004", "Ravenhook"), ("9005", "Teal") };
        foreach (var entry in new[] { _kestrel, _wren, pipit, siskin })
            foreach (var (id, name) in scouts)
            {
                if (random.Next(5) == 0) continue;   // did not scout this player
                var ratings = Enumerable.Range(0, 5).Select(_ => random.Next(4) == 0 ? (long?)null : random.Next(1, 11)).ToArray();
                Sheet(entry, id, name, ratings, random.Next(2) == 0 ? "a note" : null);
            }

        // Nothing left out: the hub's own reading of the list.
        IReadOnlyList<LonglistEntry> hub;
        using (var db = Db()) hub = LonglistRepository.List(db, Franchise);
        Assert.Contains(hub, e => e.Overall is not null && e.AdjustedOverall != e.Overall);   // there is adjusting to get right
        using (var db = Db())
        {
            var mine = LeftOutRatings.Read(db, Franchise);
            foreach (var e in hub)
            {
                var same = mine.Counted[e.EntryId];
                Assert.Equal(e.Scores, same.Scores);
                Assert.Equal(e.Overall, same.Overall);
                Assert.Equal(e.AdjustedScores, same.AdjustedScores);
                Assert.Equal(e.AdjustedOverall, same.AdjustedOverall);
                Assert.Equal(e.ScoutCount, same.ScoutCount);
            }
        }
        // And as a page is sent it.
        foreach (var e in hub)
        {
            var card = await Card(e.EntryId);
            Assert.Equal(e.Scores, Doubles(card.GetProperty("scores")));
            Assert.Equal(e.AdjustedScores, Doubles(card.GetProperty("adjustedScores")));
            Assert.Equal(e.Overall, Number(card.GetProperty("overall")));
            Assert.Equal(e.AdjustedOverall, Number(card.GetProperty("adjustedOverall")));
            Assert.Equal(e.ScoutCount, card.GetProperty("scoutCount").GetInt32());
            Assert.Equal(5, card.GetProperty("myRatings").GetArrayLength());
        }

        // Some left out: what the hub's own classes make of the sheets that still count, read
        // the way the server read them before it did its own sums.
        var leftOut = hub.SelectMany(e => e.Sheets).Where(s => s.Ratings.Any(r => r is not null)).Take(3).ToList();
        foreach (var sheet in leftOut)
        {
            var key = Row(await Scouts(sheet.EntryId), sheet.ScoutName).GetProperty("key").GetString();
            Assert.True((await _gm.PostAsJsonAsync($"/api/longlist/{sheet.EntryId}/scouts/{key}/leave-out", new { })).IsSuccessStatusCode);
        }
        using (var db = Db())
        {
            var left = leftOut.Select(s => (s.EntryId, s.Scout)).ToHashSet();
            var counting = hub.SelectMany(e => e.Sheets).Where(s => !left.Contains((s.EntryId, s.Scout))).ToList();
            var tendencies = new ScoutTendencies(counting, 5);
            var byEntry = counting.ToLookup(s => s.EntryId);
            var mine = LeftOutRatings.Read(db, Franchise);
            Assert.Equal(3, mine.Marks.Count);
            foreach (var e in hub)
            {
                var old = new LonglistEntry { EntryId = e.EntryId, Sheets = byEntry[e.EntryId].ToList(), Tendencies = tendencies };
                var same = mine.Counted[e.EntryId];
                Assert.Equal(old.Scores, same.Scores);
                Assert.Equal(old.Overall, same.Overall);
                Assert.Equal(old.AdjustedScores, same.AdjustedScores);
                Assert.Equal(old.AdjustedOverall, same.AdjustedOverall);
                // The card still counts everyone who rated them.
                Assert.Equal(e.ScoutCount, mine.Everyone.Single(x => x.EntryId == e.EntryId).ScoutCount);
                var card = await Card(e.EntryId);
                Assert.Equal(old.AdjustedScores, Doubles(card.GetProperty("adjustedScores")));
                Assert.Equal(old.Overall, Number(card.GetProperty("overall")));
                Assert.Equal(e.ScoutCount, card.GetProperty("scoutCount").GetInt32());
            }
        }
    }

    // ---- adding ----

    [Fact]
    public async Task AnAddedCriterion_ComesLastEverywhere_AndNobodyHasRatedIt()
    {
        ThreeScouts();
        var marlow = await Joined(Marlow, tiers: Elite);
        await Take(marlow, "R1", "R2");
        foreach (var category in Five)
            Assert.True((await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category, value = 6 })).IsSuccessStatusCode);
        Assert.DoesNotContain(null, MineOf(await Json(await marlow.GetAsync("/api/scout")), _kestrel));   // "done"
        var before = await Card(_kestrel);
        await Rpc(_gm, "longlist.toShortlist", new { entryId = _kestrel });

        var key = await Add("Mechanics");

        Assert.StartsWith("c_", key);
        var state = await Longlist();
        Assert.Equal([.. Five, key], Keys(state.GetProperty("criteria")));
        Assert.Equal([.. Five, key], state.GetProperty("categories").EnumerateArray().Select(c => c.GetString()!).ToArray());
        Assert.Equal("MEC", state.GetProperty("criteria")[5].GetProperty("short").GetString());   // suggested from the name
        var card = await Card(_kestrel);
        foreach (var row in new[] { "scores", "adjustedScores", "myRatings" })
        {
            Assert.Equal(6, card.GetProperty(row).GetArrayLength());
            Assert.Equal(JsonValueKind.Null, card.GetProperty(row)[5].ValueKind);
        }
        // Nobody has rated it, so no number a card showed has moved.
        Assert.Equal(Doubles(before.GetProperty("scores")), Doubles(card.GetProperty("scores")).Take(5).ToArray());
        Assert.Equal(Doubles(before.GetProperty("adjustedScores")), Doubles(card.GetProperty("adjustedScores")).Take(5).ToArray());
        Assert.Equal(before.GetProperty("overall").GetDouble(), card.GetProperty("overall").GetDouble());
        Assert.Equal(before.GetProperty("adjustedOverall").GetDouble(), card.GetProperty("adjustedOverall").GetDouble());
        Assert.Equal(before.GetProperty("scoutCount").GetInt32(), card.GetProperty("scoutCount").GetInt32());

        // Every scout's ratings of the player.
        var scouts = await Scouts(_kestrel);
        Assert.Equal([.. Five, key], Keys(scouts.GetProperty("categories")));
        Assert.All(scouts.GetProperty("scouts").EnumerateArray(), s =>
        {
            Assert.Equal(6, s.GetProperty("ratings").GetArrayLength());
            Assert.Equal(6, s.GetProperty("far").GetArrayLength());
        });
        Assert.Equal(6, scouts.GetProperty("counted").GetProperty("scores").GetArrayLength());

        // The Roster Planner.
        var planner = await Rpc(_gm, "shortlist.get", new { tierId = Elite });
        Assert.Equal([.. Five, key], Keys(planner.GetProperty("criteria")));
        Assert.Equal(state.GetProperty("criteriaRev").GetString(), planner.GetProperty("criteriaRev").GetString());
        Assert.Equal(6, planner.GetProperty("scouting").EnumerateObject().Single().Value.GetProperty("scores").GetArrayLength());

        // The scout's page: the new one to rate, and a finished player is in progress again.
        var page = await Json(await marlow.GetAsync("/api/scout"));
        Assert.Equal([.. Five, key], Keys(page.GetProperty("criteria")));
        Assert.Equal("Mechanics", page.GetProperty("criteria")[5].GetProperty("label").GetString());
        Assert.Equal(state.GetProperty("criteriaRev").GetString(), page.GetProperty("criteriaRev").GetString());
        Assert.Equal([6, 6, 6, 6, 6, null], MineOf(page, _kestrel));
    }

    [Fact]
    public async Task ARatingInAnAddedCriterion_IsFiledUnderWhoMadeIt_Counted_AndAdjusted()
    {
        var key = await Add("Mechanics");
        var marlow = await Joined(Marlow, tiers: Elite);
        await Take(marlow, "R1", "R2");

        // Through the hub's pages (the GM), with no sheet on the player yet.
        await Rpc(_gm, "longlist.setRating", new { entryId = _kestrel, category = key, value = 9 });
        // Through the scouting page.
        var rated = await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = key, value = 4 });
        Assert.Equal(HttpStatusCode.OK, rated.StatusCode);
        Assert.Equal(4, (await Json(rated)).GetProperty("ratings")[5].GetInt64());

        using (var db = Db())
        {
            // One sheet each, made for them: the note and "left out" hang on that row.
            Assert.Equal(2, db.ExecuteScalar<long>("SELECT count(*) FROM scout_ratings WHERE entry_id = @_kestrel;", new { _kestrel }));
            Assert.Equal(9, db.ExecuteScalar<long>("SELECT value FROM server_scout_scores WHERE scout = '111' AND criterion = @key;", new { key }));
            Assert.Equal(4, db.ExecuteScalar<long>("SELECT value FROM server_scout_scores WHERE scout = '222' AND criterion = @key;", new { key }));
        }
        var card = await Card(_kestrel);
        Assert.Equal(6.5, card.GetProperty("scores")[5].GetDouble());
        Assert.Equal(6.5, card.GetProperty("overall").GetDouble());   // the only criterion anyone rated
        Assert.Equal(2, card.GetProperty("scoutCount").GetInt32());
        Assert.Equal(9, card.GetProperty("myRatings")[5].GetInt64());
        // Nobody is shown another scout's number while they rate.
        Assert.Equal([null, null, null, null, null, 4], MineOf(await Json(await marlow.GetAsync("/api/scout")), _kestrel));
        Assert.Equal(2, (await Scouts(_kestrel)).GetProperty("scouts").GetArrayLength());

        // Adjusted for habits in the new criterion exactly as in the old ones: the same
        // ratings put in an original criterion come to the same adjusted score.
        await Rpc(_gm, "longlist.setRating", new { entryId = _wren, category = key, value = 5 });
        await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _wren, category = key, value = 6 });
        await Rpc(_gm, "longlist.setRating", new { entryId = _kestrel, category = "possession", value = 9 });
        await Rpc(_gm, "longlist.setRating", new { entryId = _wren, category = "possession", value = 5 });
        await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 4 });
        await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _wren, category = "possession", value = 6 });
        foreach (var entry in new[] { _kestrel, _wren })
        {
            var now = await Card(entry);
            Assert.Equal(now.GetProperty("scores")[0].GetDouble(), now.GetProperty("scores")[5].GetDouble());
            Assert.Equal(now.GetProperty("adjustedScores")[0].GetDouble(), now.GetProperty("adjustedScores")[5].GetDouble());
            Assert.NotEqual(now.GetProperty("scores")[5].GetDouble(), now.GetProperty("adjustedScores")[5].GetDouble());
        }

        // Undone: the number goes, the sheet stays.
        await Rpc(_gm, "longlist.setRating", new { entryId = _kestrel, category = key, value = (long?)null });
        Assert.Equal(4, (await Card(_kestrel)).GetProperty("scores")[5].GetDouble());
        using (var db = Db())
            Assert.Equal(2, db.ExecuteScalar<long>("SELECT count(*) FROM scout_ratings WHERE entry_id = @_kestrel;", new { _kestrel }));
        // Not one to ten is refused, as in any criterion.
        var silly = await _gm.PostAsJsonAsync("/api/rpc", new { method = "longlist.setRating", @params = new { entryId = _kestrel, category = key, value = 11 } });
        Assert.Equal(HttpStatusCode.BadRequest, silly.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = key, value = 0 })).StatusCode);
    }

    // ---- renaming and reordering ----

    [Fact]
    public async Task RenamingKeepsEveryRating_AndReorderingMovesEveryRowTheSameWay()
    {
        ThreeScouts();
        var marlow = await Joined(Marlow, tiers: Elite);
        await Take(marlow, "R1", "R2");
        await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 3 });
        await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "decisionMaking", value = 10 });
        await Rpc(_gm, "longlist.toShortlist", new { entryId = _kestrel });
        var before = await Card(_kestrel);
        var revBefore = (await Longlist()).GetProperty("criteriaRev").GetString();

        var renamed = await _gm.PostAsJsonAsync("/api/scout-criteria/possession", new { label = "  Ball   control ", @short = "bc" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);

        var state = await Longlist();
        Assert.Equal("Ball control", state.GetProperty("criteria")[0].GetProperty("label").GetString());   // tidied
        Assert.Equal("BC", state.GetProperty("criteria")[0].GetProperty("short").GetString());
        Assert.Equal("possession", state.GetProperty("criteria")[0].GetProperty("key").GetString());
        Assert.NotEqual(revBefore, state.GetProperty("criteriaRev").GetString());
        var card = await Card(_kestrel);
        Assert.Equal(Doubles(before.GetProperty("scores")), Doubles(card.GetProperty("scores")));
        Assert.Equal(Doubles(before.GetProperty("adjustedScores")), Doubles(card.GetProperty("adjustedScores")));

        // Last first.
        string[] order = ["decisionMaking", "possession", "defRotations", "offRotations", "personality"];
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/scout-criteria/order", new { keys = order })).StatusCode);

        state = await Longlist();
        Assert.Equal(order, Keys(state.GetProperty("criteria")));
        card = await Card(_kestrel);
        var was = Doubles(before.GetProperty("scores"));
        Assert.Equal([was[4], was[0], was[1], was[2], was[3]], Doubles(card.GetProperty("scores")));
        Assert.Equal(before.GetProperty("overall").GetDouble(), card.GetProperty("overall").GetDouble(), 12);
        var scouts = await Scouts(_kestrel);
        Assert.Equal(order, Keys(scouts.GetProperty("categories")));
        Assert.Equal([6, 7, 6, 8, 7], Longs(Row(scouts, "Avocet").GetProperty("ratings")));
        var planner = await Rpc(_gm, "shortlist.get", new { tierId = Elite });
        Assert.Equal(order, Keys(planner.GetProperty("criteria")));
        Assert.Equal(Doubles(card.GetProperty("adjustedScores")), Doubles(planner.GetProperty("scouting").EnumerateObject().Single().Value.GetProperty("scores")));
        var page = await Json(await marlow.GetAsync("/api/scout"));
        Assert.Equal(order, Keys(page.GetProperty("criteria")));
        Assert.Equal([10, 3, null, null, null], MineOf(page, _kestrel));

        // An order made from an out-of-date list is refused whole.
        var stale = await _gm.PostAsJsonAsync("/api/scout-criteria/order", new { keys = new[] { "possession", "defRotations" } });
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal(order, Keys((await Longlist()).GetProperty("criteria")));
    }

    // ---- removing and bringing back ----

    [Fact]
    public async Task ARemovedCriterion_LeavesEveryNumber_AndComesBackWhole()
    {
        ThreeScouts();
        // A scout who rated Wren in personality alone.
        Sheet(_wren, "9002", "Mopsy", [null, null, null, 4, null]);
        var marlow = await Joined(Marlow, tiers: Elite);
        await Take(marlow, "R1", "R2");
        var before = await Card(_kestrel);
        Assert.Equal(3, (await Card(_wren)).GetProperty("scoutCount").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await Do("personality", "archive")).StatusCode);

        var state = await Longlist();
        Assert.Equal(["possession", "defRotations", "offRotations", "decisionMaking"], Keys(state.GetProperty("criteria")));
        var card = await Card(_kestrel);
        var was = Doubles(before.GetProperty("scores"));
        Assert.Equal([was[0], was[1], was[2], was[4]], Doubles(card.GetProperty("scores")));
        Assert.Equal((was[0] + was[1] + was[2] + was[4]) / 4, card.GetProperty("overall").GetDouble());
        Assert.Equal(4, card.GetProperty("myRatings").GetArrayLength());
        // Mopsy's only number on Wren was in it: she no longer counts as having scouted him.
        Assert.Equal(2, (await Card(_wren)).GetProperty("scoutCount").GetInt32());
        Assert.DoesNotContain("Mopsy", (await Scouts(_wren)).GetProperty("scouts").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        var removed = (await Settings()).GetProperty("removed").EnumerateArray().Single();
        Assert.Equal("personality", removed.GetProperty("key").GetString());
        Assert.Equal(6, removed.GetProperty("ratings").GetInt32());   // kept
        Assert.Equal("Andrew", removed.GetProperty("removedBy").GetString());
        using (var db = Db()) Assert.Equal(6, db.ExecuteScalar<long>("SELECT count(personality) FROM scout_ratings;"));

        // A rating sent for it by a page that has not caught up: refused as out of date, and nothing is stored.
        var late = await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "personality", value = 5 });
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Contains("criteria were changed", await Error(late));
        var lateHub = await _gm.PostAsJsonAsync("/api/rpc", new { method = "longlist.setRating", @params = new { entryId = _kestrel, category = "personality", value = 5 } });
        Assert.Equal(HttpStatusCode.Conflict, lateHub.StatusCode);
        Assert.True((await Json(lateHub)).GetProperty("criteriaChanged").GetBoolean());
        using (var db = Db())
        {
            Assert.Equal(6, db.ExecuteScalar<long>("SELECT count(personality) FROM scout_ratings;"));
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM scout_ratings WHERE scout IN ('111', '222');"));
        }
        // A criterion that never was is simply a bad request.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await marlow.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "speed", value = 5 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _gm.PostAsJsonAsync("/api/rpc", new { method = "longlist.setRating", @params = new { entryId = _kestrel, category = "speed", value = 5 } })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await Do("personality", "restore")).StatusCode);

        // Back at the end, with every number it had.
        state = await Longlist();
        Assert.Equal(["possession", "defRotations", "offRotations", "decisionMaking", "personality"], Keys(state.GetProperty("criteria")));
        card = await Card(_kestrel);
        Assert.Equal([was[0], was[1], was[2], was[4], was[3]], Doubles(card.GetProperty("scores")));
        Assert.Equal(before.GetProperty("overall").GetDouble(), card.GetProperty("overall").GetDouble(), 12);
        var adjustedWas = Doubles(before.GetProperty("adjustedScores"));
        Assert.Equal([adjustedWas[0], adjustedWas[1], adjustedWas[2], adjustedWas[4], adjustedWas[3]], Doubles(card.GetProperty("adjustedScores")));
        Assert.Equal(3, (await Card(_wren)).GetProperty("scoutCount").GetInt32());
        Assert.Empty((await Settings()).GetProperty("removed").EnumerateArray());
    }

    [Fact]
    public async Task AddingANameThatWasRemoved_OffersToBringItBack_WithItsRatings()
    {
        ThreeScouts();
        await Do("personality", "archive");

        var offered = await Json(await _gm.PostAsJsonAsync("/api/scout-criteria", new { label = "personality" }));

        Assert.False(offered.GetProperty("added").GetBoolean());
        Assert.Equal("personality", offered.GetProperty("archivedMatch").GetString());
        Assert.Equal("Personality", offered.GetProperty("label").GetString());
        Assert.Equal(5, offered.GetProperty("ratings").GetInt32());
        Assert.Equal(3, offered.GetProperty("scouts").GetInt32());
        Assert.Equal(4, (await Settings()).GetProperty("criteria").GetArrayLength());   // nothing was added

        // "Start a new one" is a different criterion, with no ratings; the removed one stays removed.
        var fresh = await Json(await _gm.PostAsJsonAsync("/api/scout-criteria", new { label = "Personality", fresh = true }));
        var key = fresh.GetProperty("key").GetString()!;
        Assert.StartsWith("c_", key);
        var settings = await Settings();
        Assert.Equal(0, settings.GetProperty("criteria").EnumerateArray().Single(c => c.GetProperty("key").GetString() == key).GetProperty("ratings").GetInt32());
        Assert.Equal(5, settings.GetProperty("removed").EnumerateArray().Single().GetProperty("ratings").GetInt32());
        Assert.Equal(JsonValueKind.Null, (await Card(_kestrel)).GetProperty("scores")[4].ValueKind);

        // The removed one cannot come back while its name is in use.
        var clash = await Do("personality", "restore");
        Assert.Equal(HttpStatusCode.BadRequest, clash.StatusCode);
        Assert.Contains("Rename that one first", await Error(clash));
    }

    // ---- deleting for good ----

    [Fact]
    public async Task DeletingAnAddedCriterionForGood_TakesItsRatings_AndWritesThemDownFirst()
    {
        ThreeScouts();
        var key = await Add("Mechanics");
        await Rpc(_gm, "longlist.setRating", new { entryId = _kestrel, category = key, value = 9 });
        await Rpc(_gm, "longlist.setNote", new { entryId = _kestrel, note = "quick hands" });

        // Only a removed criterion can be deleted.
        var early = await Do(key, "delete");
        Assert.Equal(HttpStatusCode.BadRequest, early.StatusCode);
        Assert.Contains("Remove the criterion first", await Error(early));
        using (var db = Db()) Assert.Equal(1, db.ExecuteScalar<long>("SELECT count(*) FROM server_scout_scores;"));

        await Do(key, "archive");
        var deleted = await Do(key, "delete");

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(1, (await Json(deleted)).GetProperty("deletedRatings").GetInt32());
        using (var db = Db())
        {
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM server_scout_scores;"));
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM server_scout_criteria WHERE key = @key;", new { key }));
            // The sheet, its note and the original five are untouched.
            Assert.Equal("quick hands", db.ExecuteScalar<string>("SELECT note FROM scout_ratings WHERE entry_id = @_kestrel AND scout = '111';", new { _kestrel }));
            Assert.Equal(5, db.ExecuteScalar<long>("SELECT count(possession) FROM scout_ratings;"));
            var trash = db.QuerySingle<(string Key, string Label, string By, string Json)>(
                "SELECT key, label, deleted_by_name, ratings_json FROM server_scout_criteria_trash;");
            Assert.Equal((key, "Mechanics", "Andrew"), (trash.Key, trash.Label, trash.By));
            var kept = JsonDocument.Parse(trash.Json).RootElement.EnumerateArray().Single();
            Assert.Equal((_kestrel, "111", 9), (kept.GetProperty("entryId").GetInt64(), kept.GetProperty("scout").GetString(), kept.GetProperty("value").GetInt32()));
        }
        Assert.Empty((await Settings()).GetProperty("removed").EnumerateArray());
        // A late rating for it is "out of date", like one for a removed criterion.
        Assert.Equal(HttpStatusCode.Conflict,
            (await _gm.PostAsJsonAsync("/api/rpc", new { method = "longlist.setRating", @params = new { entryId = _kestrel, category = key, value = 5 } })).StatusCode);
    }

    [Fact]
    public async Task DeletingAnOriginalForGood_EmptiesItsColumnAlone()
    {
        ThreeScouts();
        var before = await Card(_kestrel);
        await Do("personality", "archive");

        var deleted = await Do("personality", "delete");

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(5, (await Json(deleted)).GetProperty("deletedRatings").GetInt32());
        using (var db = Db())
        {
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(personality) FROM scout_ratings;"));
            Assert.Equal(5, db.ExecuteScalar<long>("SELECT count(possession) FROM scout_ratings;"));
            Assert.Equal(5, db.ExecuteScalar<long>("SELECT count(decision_making) FROM scout_ratings;"));
            Assert.Equal(2, db.ExecuteScalar<long>("SELECT count(note) FROM scout_ratings;"));
            Assert.Equal(5, JsonDocument.Parse(db.ExecuteScalar<string>("SELECT ratings_json FROM server_scout_criteria_trash WHERE key = 'personality';")!)
                .RootElement.GetArrayLength());
        }
        var was = Doubles(before.GetProperty("scores"));
        Assert.Equal([was[0], was[1], was[2], was[4]], Doubles((await Card(_kestrel)).GetProperty("scores")));
        // The same name again is a new, empty criterion.
        var key = await Add("Personality");
        Assert.StartsWith("c_", key);
        Assert.Equal(JsonValueKind.Null, (await Card(_kestrel)).GetProperty("scores")[4].ValueKind);
    }

    // ---- limits ----

    [Fact]
    public async Task TheLimits_AreKept()
    {
        async Task<string> Refused(HttpResponseMessage reply)
        {
            Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
            return await Error(reply);
        }
        Task<HttpResponseMessage> AddAs(object body) => _gm.PostAsJsonAsync("/api/scout-criteria", body);

        // Names.
        Assert.Contains("Give the criterion a name", await Refused(await AddAs(new { label = "   " })));
        Assert.Contains("40 characters", await Refused(await AddAs(new { label = new string('x', 41) })));
        Assert.Contains("already a criterion called", await Refused(await AddAs(new { label = "POSSESSION" })));
        Assert.Contains("cannot be shown", await Refused(await AddAs(new { label = "Mech\u0007anics" })));
        Assert.Equal(HttpStatusCode.OK, (await AddAs(new { label = new string('x', 40) })).StatusCode);
        // Short names.
        Assert.Contains("short name is 2 to 4", await Refused(await AddAs(new { label = "Mechanics", @short = "M" })));
        Assert.Contains("short name is 2 to 4", await Refused(await AddAs(new { label = "Mechanics", @short = "MECHS" })));
        Assert.Contains("short name is 2 to 4", await Refused(await AddAs(new { label = "Mechanics", @short = "M C" })));
        Assert.Contains("short name POS", await Refused(await AddAs(new { label = "Positioning", @short = "pos" })));
        // Left empty, one is suggested that is not taken.
        var positioning = await Add("Positioning");
        var suggested = (await Settings()).GetProperty("criteria").EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == positioning).GetProperty("short").GetString();
        Assert.Equal("PO2", suggested);
        // Renaming onto another's name or short name.
        Assert.Contains("already a criterion called", await Refused(await _gm.PostAsJsonAsync("/api/scout-criteria/personality", new { label = "possession" })));
        Assert.Contains("short name DEF", await Refused(await _gm.PostAsJsonAsync("/api/scout-criteria/personality", new { @short = "def" })));
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/scout-criteria/personality", new { label = "personality" })).StatusCode);   // its own name

        // Eight at most.
        await Add("Eighth");
        Assert.Equal(8, (await Settings()).GetProperty("criteria").GetArrayLength());
        Assert.Contains("8 criteria at most", await Refused(await AddAs(new { label = "Ninth" })));
        await Do("personality", "archive");
        await Add("Ninth");
        Assert.Contains("8 criteria at most", await Refused(await Do("personality", "restore")));

        // One at least.
        foreach (var c in (await Settings()).GetProperty("criteria").EnumerateArray().Skip(1).ToList())
            Assert.Equal(HttpStatusCode.OK, (await Do(c.GetProperty("key").GetString()!, "archive")).StatusCode);
        var last = (await Settings()).GetProperty("criteria").EnumerateArray().Single().GetProperty("key").GetString()!;
        Assert.Contains("only criterion left", await Refused(await Do(last, "archive")));
        Assert.Single((await Longlist()).GetProperty("criteria").EnumerateArray());

        // A removed one is not renamed, and one in use is not restored.
        Assert.Contains("not in use", await Refused(await _gm.PostAsJsonAsync("/api/scout-criteria/personality", new { label = "Character" })));
        Assert.Contains("not among the removed", await Refused(await Do(last, "restore")));
        Assert.Contains("not in use", await Refused(await Do("nothing", "archive")));
    }

    // ---- who may ----

    [Fact]
    public async Task OnlyTheGmChangesTheCriteria_AndAScoutIsToldOnlyTheirNames()
    {
        ThreeScouts();
        var key = await Add("Mechanics");
        await Do(key, "archive");
        var agm = await Joined(Marlow, "agm");
        var scout = await Joined(Dace, tiers: Elite);
        await Take(scout, "R1");
        var stranger = Browser();

        async Task RefusedEverything(HttpClient browser)
        {
            const HttpStatusCode no = HttpStatusCode.Forbidden;
            Assert.Equal(no, (await browser.PostAsJsonAsync("/api/scout-criteria", new { label = "Speed" })).StatusCode);
            Assert.Equal(no, (await browser.PostAsJsonAsync("/api/scout-criteria/possession", new { label = "Speed" })).StatusCode);
            Assert.Equal(no, (await browser.PostAsJsonAsync("/api/scout-criteria/order", new { keys = Five.AsEnumerable().Reverse() })).StatusCode);
            Assert.Equal(no, (await Do("possession", "archive", browser)).StatusCode);
            Assert.Equal(no, (await Do(key, "restore", browser)).StatusCode);
            Assert.Equal(no, (await Do(key, "delete", browser)).StatusCode);
        }
        await RefusedEverything(agm);
        await RefusedEverything(scout);
        await RefusedEverything(stranger);
        // The GM looking as an AGM or a scout is held to what they are held to.
        foreach (var role in new[] { "agm", "scout" })
        {
            await _gm.PostAsJsonAsync("/api/view-as", new { role });
            await RefusedEverything(_gm);
            if (role == "scout") Assert.Equal(HttpStatusCode.Forbidden, (await _gm.GetAsync("/api/scout-criteria")).StatusCode);
            await _gm.PostAsJsonAsync("/api/view-as", new { role = (string?)null });
        }
        var settings = await Settings();
        Assert.Equal(Five, Keys(settings.GetProperty("criteria")));
        Assert.Equal("Possession", settings.GetProperty("criteria")[0].GetProperty("label").GetString());
        Assert.Equal(key, settings.GetProperty("removed").EnumerateArray().Single().GetProperty("key").GetString());

        // An AGM may read the list; a scout and someone not signed in may not.
        Assert.Equal(HttpStatusCode.OK, (await agm.GetAsync("/api/scout-criteria")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/scout-criteria")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/api/scout-criteria")).StatusCode);

        // A scout's page: the names of what is in use and their own numbers. Nothing of the
        // removed one, no counts, and nobody else's ratings or the combined scores.
        await scout.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 5 });
        var sent = await scout.GetStringAsync("/api/scout");
        var page = JsonDocument.Parse(sent).RootElement;
        Assert.Equal(Five, Keys(page.GetProperty("criteria")));
        Assert.Equal(["key", "label", "short"], page.GetProperty("criteria")[0].EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.DoesNotContain("Mechanics", sent);
        Assert.DoesNotContain(key, sent);
        Assert.Equal(["assigned", "canRemove", "id", "name", "note", "ratings"], page.GetProperty("players")[0].EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal([5, null, null, null, null], MineOf(page, _kestrel));
    }

    // ---- telling the open pages ----

    [Fact]
    public async Task AChange_TellsTheHubsPagesByName_AndEveryPageThatSomethingChanged()
    {
        var live = _factory.Services.GetRequiredService<LiveUpdates>();
        var (staffId, staff) = live.Listen(staff: true);
        var (scoutId, scout) = live.Listen(staff: false);
        try
        {
            static List<string> Said(System.Threading.Channels.ChannelReader<string> lines)
            {
                var said = new List<string>();
                while (lines.TryRead(out var line)) said.Add(line);
                return said;
            }

            var key = await Add("Mechanics");
            var rev = (await Longlist()).GetProperty("criteriaRev").GetString();

            var toStaff = Said(staff);
            Assert.Contains(toStaff, l => l.Contains("\"event\":\"criteria.saved\"") && l.Contains($"\"rev\":\"{rev}\""));
            Assert.Contains("data: changed\n\n", toStaff);
            // A scout's page hears only that something changed, and reads its own view again.
            Assert.Equal(["data: changed\n\n"], Said(scout));

            // Every kind of change says so.
            await _gm.PostAsJsonAsync($"/api/scout-criteria/{key}", new { label = "Mechanical skill" });
            await _gm.PostAsJsonAsync("/api/scout-criteria/order", new { keys = new[] { key }.Concat(Five) });
            await Do(key, "archive");
            await Do(key, "restore");
            await Do(key, "archive");
            await Do(key, "delete");
            Assert.Equal(6, Said(staff).Count(l => l.Contains("\"event\":\"criteria.saved\"")));
            Assert.Equal(6, Said(scout).Count);

            // A change that is refused, or only asks a question, says nothing.
            await _gm.PostAsJsonAsync("/api/scout-criteria", new { label = "Possession" });
            await Do("nothing", "archive");
            await Do("personality", "archive");
            Said(staff); Said(scout);
            await _gm.PostAsJsonAsync("/api/scout-criteria", new { label = "Personality" });   // "bring it back?"
            Assert.Empty(Said(staff));
            Assert.Empty(Said(scout));
        }
        finally { live.StopListening(staffId); live.StopListening(scoutId); }
    }

    // ---- ratings left out ----

    [Fact]
    public async Task ALeftOutRating_RemembersItsNumbersInEveryCriterion()
    {
        ThreeScouts();
        var key = await Add("Mechanics");
        using (var db = Db()) ScoutCriteria.SetRating(db, _kestrel, "9003", key, 2);
        var dunlin = Row(await Scouts(_kestrel), "Dunlin").GetProperty("key").GetString();

        Assert.True((await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{dunlin}/leave-out", new { })).IsSuccessStatusCode);

        using (var db = Db())
        {
            var mark = db.QuerySingle<(long? Possession, long? Personality, string Snapshot)>(
                "SELECT possession, personality, snapshot FROM server_left_out_ratings WHERE scout = '9003';");
            // The five columns an older server reads, and every criterion by key.
            Assert.Equal((2, 9), (mark.Possession, mark.Personality));
            var snapshot = JsonDocument.Parse(mark.Snapshot).RootElement;
            Assert.Equal(2, snapshot.GetProperty("possession").GetInt32());
            Assert.Equal(2, snapshot.GetProperty(key).GetInt32());
        }
        Assert.False(await DunlinChanged());
        // It stops counting in the added criterion as in the others.
        Assert.Equal(JsonValueKind.Null, (await Card(_kestrel)).GetProperty("scores")[5].ValueKind);
        Assert.Equal(7.5, (await Card(_kestrel)).GetProperty("scores")[0].GetDouble());

        // Removing a criterion, or bringing it back, is not the scout changing their rating.
        await Do("personality", "archive");
        Assert.False(await DunlinChanged());
        await Do("personality", "restore");
        Assert.False(await DunlinChanged());

        // The scout changing a number in an added criterion is.
        using (var db = Db()) ScoutCriteria.SetRating(db, _kestrel, "9003", key, 6);
        Assert.True(await DunlinChanged());
    }

    [Fact]
    public async Task ARatingLeftOutBeforeTheCriteriaCouldChange_StillCompares()
    {
        ThreeScouts();
        // A mark as an older server wrote it: the five numbers, and no snapshot.
        using (var db = Db())
            db.Execute(
                """
                INSERT INTO server_left_out_ratings (entry_id, scout, possession, def_rotations, off_rotations, personality,
                                                     decision_making, left_out_by, left_out_by_name, left_out_at)
                VALUES (@_kestrel, '9003', 2, 3, 2, 9, 3, '111', 'Andrew', '2026-12-01T10:00:00Z');
                """, new { _kestrel });

        var row = Row(await Scouts(_kestrel), "Dunlin");
        Assert.Equal("Andrew", row.GetProperty("leftOut").GetProperty("byName").GetString());
        Assert.False(row.GetProperty("changedSinceLeftOut").GetBoolean());
        Assert.Equal(1, (await Card(_kestrel)).GetProperty("leftOut").GetInt32());

        // In another order, and with one removed, it is still the same rating.
        await _gm.PostAsJsonAsync("/api/scout-criteria/order", new { keys = Five.AsEnumerable().Reverse() });
        await Do("defRotations", "archive");
        Assert.False(await DunlinChanged());

        // A number in a criterion added since is a change; so is a changed original.
        var key = await Add("Mechanics");
        Assert.False(await DunlinChanged());
        using (var db = Db()) ScoutCriteria.SetRating(db, _kestrel, "9003", key, 6);
        Assert.True(await DunlinChanged());
        using (var db = Db()) ScoutCriteria.SetRating(db, _kestrel, "9003", key, null);
        Assert.False(await DunlinChanged());
        using (var db = Db()) ScoutCriteria.SetRating(db, _kestrel, "9003", "possession", 3);
        Assert.True(await DunlinChanged());
    }

    // ---- the ratings go when their sheet or card goes ----

    [Fact]
    public async Task AddedRatings_GoWithTheirSheetAndTheirCard_AndMoveWithASheetHandedOn()
    {
        var key = await Add("Mechanics");
        using (var db = Db())
        {
            ScoutCriteria.SetRating(db, _kestrel, "9001", key, 7);
            ScoutCriteria.SetRating(db, _kestrel, "9002", key, 8);
            ScoutCriteria.SetRating(db, _wren, "9001", key, 5);
            ScoutCriteria.SetRating(db, _wren, LonglistRepository.LocalScout, key, 3);

            // One scout's sheet deleted.
            db.Execute("DELETE FROM scout_ratings WHERE entry_id = @_kestrel AND scout = '9002';", new { _kestrel });
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM server_scout_scores WHERE scout = '9002';"));
            Assert.Equal(3, db.ExecuteScalar<long>("SELECT count(*) FROM server_scout_scores;"));

            // A sheet made before signing in, claimed by the scout who then signed in.
            LonglistRepository.ClaimLocalRatings(db, "9007");
            Assert.Equal(3, db.ExecuteScalar<long>("SELECT value FROM server_scout_scores WHERE entry_id = @_wren AND scout = '9007';", new { _wren }));
        }

        // The player taken off the longlist, by the hub's own code.
        await Rpc(_gm, "longlist.remove", new { entryId = _kestrel });

        using (var check = Db())
        {
            Assert.Equal(0, check.ExecuteScalar<long>("SELECT count(*) FROM server_scout_scores WHERE entry_id = @_kestrel;", new { _kestrel }));
            Assert.Equal(2, check.ExecuteScalar<long>("SELECT count(*) FROM server_scout_scores WHERE entry_id = @_wren;", new { _wren }));
        }
        // Back on the longlist, they start with nothing.
        await Rpc(_gm, "longlist.add", new { playerName = "Kestrel", rscId = "R1" });
        var again = (await Longlist()).GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("playerName").GetString() == "Kestrel");
        Assert.Equal(0, again.GetProperty("scoutCount").GetInt32());
        Assert.All(Doubles(again.GetProperty("scores")), score => Assert.Null(score));
    }

    // ---- the DND list ----

    [Fact]
    public async Task TheDndListsScoutCount_FollowsTheCriteriaInUse()
    {
        var key = await Add("Mechanics");
        Sheet(_kestrel, "9001", "Avocet", [null, null, null, 6, null]);                // personality alone
        using (var db = Db()) ScoutCriteria.SetRating(db, _kestrel, "9002", key, 8);   // the added one alone
        Sheet(_kestrel, "9003", "Dunlin", [null, null, null, null, null], "just a note");
        await Rpc(_gm, "longlist.setDesignation", new { entryId = _kestrel, designation = "dnd", reason = "Toxic in comms" });

        async Task<int> Kept() => (await Json(await _gm.GetAsync("/api/dnd"))).GetProperty("players").EnumerateArray().Single().GetProperty("scouts").GetInt32();

        Assert.Equal(2, await Kept());   // a note alone is not scouting
        await Do("personality", "archive");
        Assert.Equal(1, await Kept());
        await Do(key, "archive");
        Assert.Equal(0, await Kept());
        await Do("personality", "restore");
        await Do(key, "restore");
        Assert.Equal(2, await Kept());
    }

    // ---- the pages ----

    [Fact]
    public async Task ThePagesReadTheCriteriaFromWhatTheyAreSent()
    {
        var anyone = Browser();
        var home = await (await anyone.GetAsync("/hub/")).Content.ReadAsStringAsync();
        var versioned = System.Text.RegularExpressions.Regex.Match(home, "<base href=\"(/hub/v-[0-9]+/)\"").Groups[1].Value;
        Assert.NotEqual("", versioned);
        Task<string> Script(string name) => anyone.GetStringAsync(versioned + "scripts/" + name);

        // Team Builder's pane is the server's copy, which names the criteria it was sent.
        var pane = await Script("teampane.js");
        Assert.Equal(pane, await anyone.GetStringAsync("/hub/scripts/teampane.js"));
        Assert.Contains("The server's own copy of the hub's Team Builder pane", pane);
        Assert.Contains("data.criteria", pane);
        Assert.Contains("escapeHtml(c.short)", pane);
        Assert.DoesNotContain("SCORE_LABELS", pane);
        // Everything else in it is the hub's own.
        Assert.Contains("export async function renderTeamPane", pane);

        // Settings > Scouting.
        var served = await anyone.GetAsync(versioned + "scripts/web-criteria.js");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("text/javascript", served.Content.Headers.ContentType?.MediaType);
        var settings = await served.Content.ReadAsStringAsync();
        Assert.Contains("export function mountCriteriaSettings", settings);
        Assert.Contains("/api/scout-criteria", settings);
        Assert.Contains("Delete for good", settings);
        var bridge = await Script("bridge.js");
        Assert.Contains("mountCriteriaSettings(scouting.lastElementChild)", bridge);
        Assert.Contains("[\"scouting\", \"Scouting\"]", bridge);
        // Its section is built only in the GM's branch, with the logo's.
        var gmOnly = bridge.IndexOf("if (me.role === \"gm\") {", StringComparison.Ordinal);
        var section = bridge.IndexOf("section(\"web-set-scouting\", \"Scouting\"", StringComparison.Ordinal);
        Assert.True(gmOnly > 0 && section > gmOnly && section < bridge.IndexOf("// Players: which columns", StringComparison.Ordinal));
        // The word of a change waits while someone is typing.
        Assert.Contains("\"criteria.saved\"]);", bridge);

        // No page keeps a list of its own any more.
        var longlist = await Script("longlist.js");
        Assert.DoesNotContain("CATEGORY_LABEL", longlist);
        Assert.Contains("escapeHtml(c.label)", longlist);
        Assert.Contains("export async function refreshLonglist", longlist);
        var phone = await Script("web-lists.js");
        Assert.DoesNotContain("const CATS", phone);
        Assert.DoesNotContain("Defensive rotations", phone);
        Assert.Contains("ratings(e.adjustedScores, state.criteria)", phone);
        Assert.Contains("ratings(s?.scores, data.criteria)", phone);
        var ratings = await Script("web-ratings.js");
        Assert.Contains("repeat(var(--lo-n, 5), 36px)", ratings);
        Assert.Contains("on(\"criteria.saved\"", ratings);
        var scout = await anyone.GetStringAsync("/scout.js");
        Assert.DoesNotContain("const CATS", scout);
        Assert.DoesNotContain("Defensive rotations", scout);
        Assert.Contains("data-slide=\"${esc(c.key)}\"", scout);
        Assert.Contains("data-cat=\"${esc(c.key)}\"", scout);
        Assert.Contains("data.criteriaRev !== before", scout);
    }

    // ---- on their own ----

    [Fact]
    public void AShortNameIsSuggestedFromTheName_AndIsNeverOneInUse()
    {
        Assert.Equal("POS", ScoutCriteria.SuggestShort("Possession", []));
        Assert.Equal("DEF", ScoutCriteria.SuggestShort("Defensive rotations", []));
        Assert.Equal("DA", ScoutCriteria.SuggestShort("Defensive awareness", ["DEF"]));
        Assert.Equal("DE2", ScoutCriteria.SuggestShort("Defence", ["DEF"]));
        Assert.Equal("DE3", ScoutCriteria.SuggestShort("Defence", ["def", "de2"]));
        Assert.Equal("1V1", ScoutCriteria.SuggestShort("1v1s", []));
        Assert.InRange(ScoutCriteria.SuggestShort("!", []).Length, 2, 4);
    }

    [Fact]
    public void ANameHasToBeSeen_AndAnEmojiIsOne()
    {
        // Nothing but characters that show nothing: not a name.
        Assert.Equal("Give the criterion a name.", ScoutCriteria.CheckLabel("‍‌").Problem);
        // Zero-width spaces, direction marks and overrides, the byte-order mark: refused anywhere.
        Assert.Contains("cannot be shown", ScoutCriteria.CheckLabel("​​").Problem);
        Assert.Contains("cannot be shown", ScoutCriteria.CheckLabel("‮Mechanics").Problem);
        Assert.Contains("cannot be shown", ScoutCriteria.CheckLabel("Mech​anics").Problem);
        Assert.Contains("cannot be shown", ScoutCriteria.CheckLabel("﻿Mechanics").Problem);
        Assert.Contains("cannot be shown", ScoutCriteria.CheckLabel("Mechanics⁦").Problem);
        // Emoji, joined emoji and other alphabets are names like any other.
        Assert.Equal("\U0001F525", ScoutCriteria.CheckLabel(" \U0001F525 ").Label);
        Assert.Equal("\U0001F468‍\U0001F469‍\U0001F467 Teamwork", ScoutCriteria.CheckLabel("\U0001F468‍\U0001F469‍\U0001F467  Teamwork").Label);
        Assert.Equal("می‌خواهم", ScoutCriteria.CheckLabel("می‌خواهم").Label);
        Assert.Equal("1v1s", ScoutCriteria.CheckLabel("1v1s").Label);
        Assert.Equal("?", ScoutCriteria.CheckLabel("?").Label);
    }

    [Fact]
    public async Task TheSettingsList_IsReadOnce_SoADeleteInBetweenCannotBreakIt()
    {
        var key = await Add("Mechanics");
        using var db = Db();
        // The list as a request read it, just before the criterion was deleted for good.
        var before = ScoutCriteria.All(db);
        Assert.Equal(HttpStatusCode.OK, (await Do(key, "archive")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Do(key, "delete")).StatusCode);
        Assert.DoesNotContain(ScoutCriteria.All(db), c => c.Key == key);

        // Every criterion in that list still has its count, so the list can be answered.
        var counts = ScoutCriteria.Counts(db, before);
        Assert.All(before, c => Assert.True(counts.ContainsKey(c.Key)));
        Assert.Equal((0, 0), counts[key]);
    }

    [Fact]
    public void TheRevChangesWithTheKeysTheirOrderAndTheirNames()
    {
        Criterion[] list = [new() { Key = "a", Label = "A", Short = "AA" }, new() { Key = "b", Label = "B", Short = "BB" }];
        var rev = ScoutCriteria.Rev(list);
        Assert.Equal(rev, ScoutCriteria.Rev([new() { Key = "a", Label = "A", Short = "AA" }, new() { Key = "b", Label = "B", Short = "BB" }]));
        Assert.NotEqual(rev, ScoutCriteria.Rev([list[1], list[0]]));
        Assert.NotEqual(rev, ScoutCriteria.Rev([list[0]]));
        Assert.NotEqual(rev, ScoutCriteria.Rev([new() { Key = "a", Label = "A!", Short = "AA" }, list[1]]));
        Assert.NotEqual(rev, ScoutCriteria.Rev([new() { Key = "a", Label = "A", Short = "AB" }, list[1]]));
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
