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
/// Every scout's rating of a longlist player, for the GM and AGMs, and leaving one out: it
/// stops counting in every combined score, stays on the player with the scout's name, and the
/// scout is never told.
/// </summary>
[Collection("server")]
public sealed class LeftOutRatingsTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const long Elite = 3;
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_leftout_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;
    private readonly long _kestrel;
    private readonly long _wren;

    public LeftOutRatingsTests()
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
                ('R2', 'Wren',    @Elite, 1480, 1480, 'Free Agent', NULL, 'now');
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

    /// <summary>A scout's sheet, put straight in: scouts named in the hub's own scouts table.</summary>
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

    /// <summary>Four scouts on Kestrel, one of whom (Dunlin) is far from the rest.</summary>
    private void FourScouts()
    {
        Sheet(_kestrel, "9001", "Kestrel-scout", [7, 6, 8, 7, 6], "Reads the play well on defence.");
        Sheet(_kestrel, "9002", "Mopsy", [8, 7, 8, 8, 7], "Great comms in tryout 2.");
        Sheet(_kestrel, "9003", "Dunlin", [2, 3, 2, 9, 3], "Only caught one game, lagging.");
        Sheet(_kestrel, "9004", "Ravenhook", [7, null, 7, 6, 7]);
        // The same scouts on Wren, so their habits are measured across more than one player.
        Sheet(_wren, "9001", "Kestrel-scout", [5, 6, 5, 7, 6]);
        Sheet(_wren, "9002", "Mopsy", [6, 6, 7, 6, 6]);
        Sheet(_wren, "9003", "Dunlin", [9, 9, 9, 8, 9]);
    }

    private async Task<JsonElement> Scouts(HttpClient browser, long entryId)
    {
        var reply = await browser.GetAsync($"/api/longlist/{entryId}/scouts");
        Assert.True(reply.StatusCode == HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        return await Json(reply);
    }

    private static string KeyOf(JsonElement card, string name)
        => card.GetProperty("scouts").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name).GetProperty("key").GetString()!;

    private static JsonElement Row(JsonElement card, string name)
        => card.GetProperty("scouts").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);

    private async Task<JsonElement> LeaveOut(HttpClient browser, long entryId, string key, object? body = null)
    {
        var reply = await browser.PostAsJsonAsync($"/api/longlist/{entryId}/scouts/{key}/leave-out", body ?? new { });
        Assert.True(reply.StatusCode == HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        return await Json(reply);
    }

    private async Task<JsonElement> Card(long entryId)
        => (await Rpc(_gm, "longlist.get", new { })).GetProperty("entries").EnumerateArray()
            .Single(e => e.GetProperty("entryId").GetInt64() == entryId);

    private static double?[] Doubles(JsonElement array)
        => array.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble()).ToArray();

    [Fact]
    public async Task TheGmSeesEveryScoutsRating_ByName_NeverByDiscordId()
    {
        FourScouts();

        var card = await Scouts(_gm, _kestrel);

        Assert.Equal("Kestrel", card.GetProperty("name").GetString());
        Assert.Equal(1512, card.GetProperty("mmr").GetDouble());
        Assert.Equal("Elite", card.GetProperty("tier").GetString());
        Assert.Equal(4, card.GetProperty("keeperRound").GetInt32());
        Assert.Equal("Free Agent", card.GetProperty("contractStatus").GetString());
        Assert.Equal(4, card.GetProperty("scoutCount").GetInt32());
        Assert.Equal(0, card.GetProperty("leftOut").GetInt32());
        Assert.Equal(5, card.GetProperty("categories").GetArrayLength());
        Assert.Equal(["Dunlin", "Kestrel-scout", "Mopsy", "Ravenhook"],
            card.GetProperty("scouts").EnumerateArray().Select(s => s.GetProperty("name").GetString()).Order().ToArray());

        var dunlin = Row(card, "Dunlin");
        Assert.Equal([2, 3, 2, 9, 3], dunlin.GetProperty("ratings").EnumerateArray().Select(v => v.GetInt64()).ToArray());
        Assert.Equal("Only caught one game, lagging.", dunlin.GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, dunlin.GetProperty("leftOut").ValueKind);
        Assert.False(dunlin.GetProperty("changedSinceLeftOut").GetBoolean());
        Assert.StartsWith("2026-12-02", dunlin.GetProperty("ratedAt").GetString());

        var text = await _gm.GetStringAsync($"/api/longlist/{_kestrel}/scouts");
        foreach (var id in new[] { "9001", "9002", "9003", "9004", "111" }) Assert.DoesNotContain($"\"{id}\"", text);
    }

    [Fact]
    public async Task ANumberThreeOrMoreFromTheOthers_IsFlaggedFar_OnlyWithTwoOthersToCompare()
    {
        FourScouts();

        var card = await Scouts(_gm, _kestrel);

        // Dunlin's 2 for possession against 7, 8, 7 (mean 7.33); his 9 for personality is near 7.
        Assert.Equal([true, true, true, false, true],
            Row(card, "Dunlin").GetProperty("far").EnumerateArray().Select(f => f.GetBoolean()).ToArray());
        Assert.All(Row(card, "Mopsy").GetProperty("far").EnumerateArray(), f => Assert.False(f.GetBoolean()));
        // Defence: Ravenhook gave none, so his slot is never far.
        Assert.False(Row(card, "Ravenhook").GetProperty("far")[1].GetBoolean());

        // With one other scout, there is nothing to call a consensus.
        using (var db = Db())
            db.Execute("DELETE FROM scout_ratings WHERE entry_id = @_kestrel AND scout IN ('9001', '9004');", new { _kestrel });
        card = await Scouts(_gm, _kestrel);
        Assert.All(Row(card, "Dunlin").GetProperty("far").EnumerateArray(), f => Assert.False(f.GetBoolean()));
    }

    [Fact]
    public async Task LeftOut_ItStopsCounting_ButTheScoutStillCountsAsHavingRated()
    {
        FourScouts();
        var before = await Card(_kestrel);
        var dunlin = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");

        var after = await LeaveOut(_gm, _kestrel, dunlin);

        // Possession was (7 + 8 + 2 + 7) / 4 = 6; without Dunlin it is 22 / 3.
        var card = await Card(_kestrel);
        Assert.Equal(6.0, Doubles(before.GetProperty("scores"))[0]);
        Assert.Equal(22.0 / 3, Doubles(card.GetProperty("scores"))[0]!.Value, 9);
        Assert.True(card.GetProperty("overall").GetDouble() > before.GetProperty("overall").GetDouble());
        Assert.NotEqual(before.GetProperty("adjustedOverall").GetDouble(), card.GetProperty("adjustedOverall").GetDouble());
        Assert.Equal(4, card.GetProperty("scoutCount").GetInt32());
        Assert.Equal(1, card.GetProperty("leftOut").GetInt32());
        var notes = card.GetProperty("notes").EnumerateArray().ToList();
        Assert.True(notes.Single(n => n.GetProperty("scout").GetString() == "Dunlin").GetProperty("leftOut").GetBoolean());
        Assert.All(notes.Where(n => n.GetProperty("scout").GetString() != "Dunlin"), n => Assert.False(n.TryGetProperty("leftOut", out _)));

        // The dialog: counted and everyone-counted, and who left it out, by name.
        Assert.Equal(22.0 / 3, Doubles(after.GetProperty("counted").GetProperty("scores"))[0]!.Value, 9);
        Assert.Equal(6.0, Doubles(after.GetProperty("everyone").GetProperty("scores"))[0]);
        Assert.Equal(card.GetProperty("adjustedOverall").GetDouble(), after.GetProperty("counted").GetProperty("adjustedOverall").GetDouble(), 9);
        Assert.Equal(1, after.GetProperty("leftOut").GetInt32());
        var row = Row(after, "Dunlin");
        Assert.Equal([2, 3, 2, 9, 3], row.GetProperty("ratings").EnumerateArray().Select(v => v.GetInt64()).ToArray());
        Assert.Equal("Andrew", row.GetProperty("leftOut").GetProperty("byName").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("leftOut").GetProperty("reason").ValueKind);
        Assert.DoesNotContain("\"111\"", after.GetRawText());

        // Count again: back as it was.
        var back = await _gm.PostAsync($"/api/longlist/{_kestrel}/scouts/{dunlin}/count-again", null);
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        var again = await Card(_kestrel);
        Assert.Equal(before.GetProperty("adjustedOverall").GetDouble(), again.GetProperty("adjustedOverall").GetDouble(), 9);
        Assert.Equal(0, again.GetProperty("leftOut").GetInt32());
    }

    [Fact]
    public async Task ALeftOutRating_StopsShapingTheScoutsHabits_AsIfItWereNeverThere()
    {
        FourScouts();
        var dunlin = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");
        await LeaveOut(_gm, _kestrel, dunlin);
        // Wren's scores depend on Dunlin's habits, which no longer include his Kestrel sheet.
        var counted = await Card(_wren);

        // The same list with that sheet really gone, read by the hub as it always reads.
        using (var db = Db()) db.Execute("DELETE FROM scout_ratings WHERE entry_id = @_kestrel AND scout = '9003';", new { _kestrel });
        var gone = await Card(_wren);

        var (want, got) = (Doubles(gone.GetProperty("adjustedScores")), Doubles(counted.GetProperty("adjustedScores")));
        for (var i = 0; i < want.Length; i++) Assert.Equal(want[i]!.Value, got[i]!.Value, 9);
        Assert.Equal(gone.GetProperty("adjustedOverall").GetDouble(), counted.GetProperty("adjustedOverall").GetDouble(), 9);
    }

    [Fact]
    public async Task TheRosterPlannersScoutingScores_LeaveItOutToo()
    {
        FourScouts();
        await Rpc(_gm, "longlist.toShortlist", new { entryId = _kestrel });
        var before = await Rpc(_gm, "shortlist.get", new { tierId = Elite });
        var dunlin = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");

        await LeaveOut(_gm, _kestrel, dunlin);

        var planner = await Rpc(_gm, "shortlist.get", new { tierId = Elite });
        var scouting = planner.GetProperty("scouting").EnumerateObject().Single().Value;
        var card = await Card(_kestrel);
        Assert.Equal(card.GetProperty("adjustedOverall").GetDouble(), scouting.GetProperty("overall").GetDouble(), 9);
        Assert.NotEqual(before.GetProperty("scouting").EnumerateObject().Single().Value.GetProperty("overall").GetDouble(),
            scouting.GetProperty("overall").GetDouble());
        Assert.Equal(4, scouting.GetProperty("scoutCount").GetInt32());
        Assert.Equal(1, scouting.GetProperty("leftOut").GetInt32());
        Assert.True(scouting.GetProperty("notes").EnumerateArray()
            .Single(n => n.GetProperty("scout").GetString() == "Dunlin").GetProperty("leftOut").GetBoolean());
    }

    [Fact]
    public async Task TheScoutIsNeverTold_AndStillSeesAndEditsWhatTheyGave()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Take(dace, "R1");
        foreach (var (category, value) in new[] { ("possession", 2L), ("defRotations", 3L), ("offRotations", 2L) })
            Assert.True((await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category, value })).IsSuccessStatusCode);
        Assert.True((await dace.PostAsJsonAsync("/api/scout/note", new { entryId = _kestrel, note = "laggy" })).IsSuccessStatusCode);
        Sheet(_kestrel, "9001", "Kestrel-scout", [7, 6, 8, 7, 6]);
        Sheet(_kestrel, "9002", "Mopsy", [8, 7, 8, 8, 7]);
        string Mine(JsonElement scout) => scout.GetProperty("players").EnumerateArray()
            .Single(p => p.GetProperty("id").GetInt64() == _kestrel).GetRawText();
        var before = Mine(await Json(await dace.GetAsync("/api/scout")));

        await LeaveOut(_gm, _kestrel, KeyOf(await Scouts(_gm, _kestrel), "Dace"), new { reason = "Saw one laggy game" });

        var page = await dace.GetStringAsync("/api/scout");
        Assert.Equal(before, Mine(JsonDocument.Parse(page).RootElement));
        Assert.DoesNotContain("left", page, StringComparison.OrdinalIgnoreCase);
        // Their sheet itself is untouched.
        using (var db = Db())
            Assert.Equal(2, db.ExecuteScalar<long>("SELECT possession FROM scout_ratings WHERE entry_id = @_kestrel AND scout = '333';", new { _kestrel }));

        // They can still change it. It stays left out, and the page says it changed.
        Assert.True((await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 6 })).IsSuccessStatusCode);
        Assert.Contains("\"ratings\":[6,3,2,", (await dace.GetStringAsync("/api/scout")).Replace(" ", ""));
        var row = Row(await Scouts(_gm, _kestrel), "Dace");
        Assert.NotEqual(JsonValueKind.Null, row.GetProperty("leftOut").ValueKind);
        Assert.True(row.GetProperty("changedSinceLeftOut").GetBoolean());
        Assert.Equal(1, (await Card(_kestrel)).GetProperty("leftOut").GetInt32());

        // Every scout's ratings are not theirs to see.
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.GetAsync($"/api/longlist/{_kestrel}/scouts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.GetAsync("/api/longlist/left-out")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await dace.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{row.GetProperty("key").GetString()}/count-again", new { })).StatusCode);
    }

    [Fact]
    public async Task ANoteChangedSince_IsNotAChangedRating()
    {
        FourScouts();
        var key = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");
        await LeaveOut(_gm, _kestrel, key);

        using (var db = Db()) LonglistRepository.SetNote(db, _kestrel, "9003", "Watched another game. Still lagging.");

        var row = Row(await Scouts(_gm, _kestrel), "Dunlin");
        Assert.False(row.GetProperty("changedSinceLeftOut").GetBoolean());
        Assert.Equal("Watched another game. Still lagging.", row.GetProperty("note").GetString());
    }

    [Fact]
    public async Task AnAgmMayLeaveOneOut_AGmViewingAsAScoutMayNot()
    {
        FourScouts();
        var marlow = await Joined(Marlow, role: "agm");
        var key = KeyOf(await Scouts(marlow, _kestrel), "Dunlin");

        var after = await LeaveOut(marlow, _kestrel, key);
        Assert.Equal("Marlow", Row(after, "Dunlin").GetProperty("leftOut").GetProperty("byName").GetString());

        await _gm.PostAsJsonAsync("/api/view-as", new { role = "scout" });
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.GetAsync($"/api/longlist/{_kestrel}/scouts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.PostAsync($"/api/longlist/{_kestrel}/scouts/{key}/count-again", null)).StatusCode);
        await _gm.PostAsJsonAsync("/api/view-as", new { role = (string?)null });
        Assert.Equal(HttpStatusCode.OK, (await _gm.GetAsync($"/api/longlist/{_kestrel}/scouts")).StatusCode);

        // Signed out: not even a refusal that says what is there.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().GetAsync($"/api/longlist/{_kestrel}/scouts")).StatusCode);
    }

    [Fact]
    public async Task TheReasonIsOptional_AndCanBeAddedOrChangedAfterwards_UpTo300Characters()
    {
        FourScouts();
        var key = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");
        // No body at all is a leave-out with no reason.
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync($"/api/longlist/{_kestrel}/scouts/{key}/leave-out", null)).StatusCode);

        var withReason = await LeaveOut(_gm, _kestrel, key, new { reason = "  Only saw one laggy game  " });
        var leftOut = Row(withReason, "Dunlin").GetProperty("leftOut");
        Assert.Equal("Only saw one laggy game", leftOut.GetProperty("reason").GetString());
        var at = leftOut.GetProperty("at").GetString();

        // Leaving out again without a reason keeps it; an empty one clears it. Who and when stay.
        var kept = Row(await LeaveOut(_gm, _kestrel, key), "Dunlin").GetProperty("leftOut");
        Assert.Equal("Only saw one laggy game", kept.GetProperty("reason").GetString());
        var cleared = Row(await LeaveOut(_gm, _kestrel, key, new { reason = "" }), "Dunlin").GetProperty("leftOut");
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("reason").ValueKind);
        Assert.Equal(at, cleared.GetProperty("at").GetString());

        var tooLong = await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{key}/leave-out", new { reason = new string('x', 301) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{key}/leave-out", new { reason = new string('x', 300) })).StatusCode);
    }

    [Fact]
    public async Task SavingAReason_NeverLeavesOutARatingSomeoneCountedAgain()
    {
        FourScouts();
        var key = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");
        await LeaveOut(_gm, _kestrel, key);

        // A reason on one left out: kept, with who left it out and when unchanged.
        var saved = await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{key}/reason", new { reason = "  laggy  " });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var lo = Row(await Json(saved), "Dunlin").GetProperty("leftOut");
        Assert.Equal("laggy", lo.GetProperty("reason").GetString());
        Assert.Equal("Andrew", lo.GetProperty("byName").GetString());

        // Another manager counts it again while the reason box is still open here; the reason
        // that is then saved must not leave it out once more.
        var marlow = await Joined(Marlow, role: "agm");
        Assert.Equal(HttpStatusCode.OK, (await marlow.PostAsync($"/api/longlist/{_kestrel}/scouts/{key}/count-again", null)).StatusCode);
        var late = await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{key}/reason", new { reason = "only saw one laggy game" });

        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        var body = await Json(late);
        Assert.Equal(JsonValueKind.Null, Row(body.GetProperty("card"), "Dunlin").GetProperty("leftOut").ValueKind);
        Assert.Equal(0, (await Card(_kestrel)).GetProperty("leftOut").GetInt32());
        using (var db = Db()) Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM server_left_out_ratings;"));

        // The same rules as leaving one out: too long, an unknown rating, a scout.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{key}/reason", new { reason = new string('x', 301) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/nope/reason", new { reason = "x" })).StatusCode);
        var dace = await Joined(Dace, tiers: Elite);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await dace.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{key}/reason", new { reason = "x" })).StatusCode);
    }

    [Fact]
    public async Task ALeftOutRatingWhoseNumbersWereAllCleared_IsNotListed_UntilRatedAgain()
    {
        FourScouts();
        var key = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");
        await LeaveOut(_gm, _kestrel, key);

        // The scout clears every number: the hub keeps the (empty) sheet, and the mark stays.
        using (var db = Db())
            db.Execute("""
                UPDATE scout_ratings SET possession = NULL, def_rotations = NULL, off_rotations = NULL,
                       personality = NULL, decision_making = NULL WHERE entry_id = @_kestrel AND scout = '9003';
                """, new { _kestrel });

        var card = await Scouts(_gm, _kestrel);
        Assert.Equal(3, card.GetProperty("scoutCount").GetInt32());
        Assert.Equal(0, card.GetProperty("leftOut").GetInt32());
        Assert.Equal(3, card.GetProperty("scouts").GetArrayLength());
        Assert.DoesNotContain(card.GetProperty("scouts").EnumerateArray(), s => s.GetProperty("name").GetString() == "Dunlin");
        Assert.Equal(0, (await Card(_kestrel)).GetProperty("leftOut").GetInt32());

        // Rated again: back on the card, still left out, and changed since.
        using (var db = Db()) db.Execute("UPDATE scout_ratings SET possession = 5 WHERE entry_id = @_kestrel AND scout = '9003';", new { _kestrel });
        card = await Scouts(_gm, _kestrel);
        var row = Row(card, "Dunlin");
        Assert.NotEqual(JsonValueKind.Null, row.GetProperty("leftOut").ValueKind);
        Assert.True(row.GetProperty("changedSinceLeftOut").GetBoolean());
        Assert.Equal(1, card.GetProperty("leftOut").GetInt32());
        Assert.Equal(4, card.GetProperty("scoutCount").GetInt32());
    }

    [Fact]
    public async Task TheLiveWord_NamesTheChangeTheWayThePageThatMadeItDid()
    {
        FourScouts();
        var key = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");
        var live = _factory.Services.GetRequiredService<LiveUpdates>();
        var (id, lines) = live.Listen(staff: true);
        try
        {
            using var named = new HttpRequestMessage(HttpMethod.Post, $"/api/longlist/{_kestrel}/scouts/{key}/leave-out")
            { Content = JsonContent.Create(new { }) };
            named.Headers.Add("X-GMHub-Change", "abc-123");
            Assert.Equal(HttpStatusCode.OK, (await _gm.SendAsync(named)).StatusCode);
            // Another manager's change, about the same player, carries its own name (or none).
            Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync($"/api/longlist/{_kestrel}/scouts/{key}/count-again", null)).StatusCode);

            var said = new List<string>();
            while (lines.TryRead(out var line)) said.Add(line);
            var words = said.Where(l => l.Contains("\"event\":\"ratings.leftout\"")).ToList();
            Assert.Equal(2, words.Count);
            Assert.Contains($"\"entryId\":{_kestrel},\"change\":\"abc-123\"", words[0]);
            Assert.Contains("\"change\":null", words[1]);
        }
        finally { live.StopListening(id); }
    }

    /// <summary>An open /api/events stream, read one message at a time.</summary>
    private sealed class Hears(HttpResponseMessage response, StreamReader reader) : IDisposable
    {
        public async Task<string> Next()
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var message = new System.Text.StringBuilder();
            while (true)
            {
                var line = await reader.ReadLineAsync(wait.Token) ?? throw new EndOfStreamException("The stream ended.");
                if (line.Length > 0) { message.AppendLine(line); continue; }
                if (message.Length > 0) return message.ToString();
            }
        }

        /// <summary>Every message up to the next plain "changed", which is used as a marker.</summary>
        public async Task<List<string>> UntilChanged()
        {
            var said = new List<string>();
            while (await Next() is var message && message.Trim() != "data: changed") said.Add(message);
            return said;
        }

        public void Dispose() { reader.Dispose(); response.Dispose(); }
    }

    private static async Task<Hears> Listen(HttpClient browser)
    {
        var response = await browser.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var hears = new Hears(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
        Assert.StartsWith(": connected", await hears.Next());
        return hears;
    }

    private static bool HasLeftOutWord(IEnumerable<string> said) => said.Any(m => m.Contains("\"event\":\"ratings.leftout\""));

    [Fact]
    public async Task AnOpenStream_StopsHearingHubEvents_OnceItsOwnerIsNoLongerAManager()
    {
        FourScouts();
        var key = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");
        var marlow = await Joined(Marlow, role: "agm");
        var dace = await Joined(Dace, role: "agm");
        var live = _factory.Services.GetRequiredService<LiveUpdates>();

        using var marlowHears = await Listen(marlow);
        using var daceHears = await Listen(dace);
        using var gmHears = await Listen(_gm);

        // While they are managers, every page hears it.
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/scouts/{key}/leave-out", new { })).StatusCode);
        live.Changed();
        Assert.True(HasLeftOutWord(await marlowHears.UntilChanged()));
        Assert.True(HasLeftOutWord(await daceHears.UntilChanged()));
        Assert.True(HasLeftOutWord(await gmHears.UntilChanged()));

        // Marlow is made a scout and Dace is removed, with their pages still open. Each of
        // those is announced as a plain "changed" to every page. The pages of those who are
        // still managers are also told to read the longlist again (the scouts its cards name may
        // have changed); Marlow's is not told, and Dace's only the once, from before they went.
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "scout" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync($"/api/team/members/{Dace.Id}/remove", null)).StatusCode);
        static bool OnlyLonglistWord(IReadOnlyCollection<string> said) => said.Count == 1 && said.Single().Contains("\"event\":\"longlist.changed\"");
        Assert.Empty(await marlowHears.UntilChanged());
        Assert.Empty(await marlowHears.UntilChanged());
        Assert.True(OnlyLonglistWord(await daceHears.UntilChanged()));
        Assert.Empty(await daceHears.UntilChanged());
        Assert.True(OnlyLonglistWord(await gmHears.UntilChanged()));
        Assert.True(OnlyLonglistWord(await gmHears.UntilChanged()));

        // The GM switches to looking as a scout. A manager's change now reaches no one here.
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/view-as", new { role = "scout" })).StatusCode);
        live.Publish("ratings.leftout", new { entryId = _kestrel, change = (string?)null });
        live.Publish("note.saved", new { key = "x", note = "secret" });
        live.Changed();
        Assert.Empty(await marlowHears.UntilChanged());
        Assert.Empty(await daceHears.UntilChanged());
        Assert.Empty(await gmHears.UntilChanged());

        // Back as the GM: the GM's page hears the next change, and the other two still do not.
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/view-as", new { role = (string?)null })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync($"/api/longlist/{_kestrel}/scouts/{key}/count-again", null)).StatusCode);
        live.Changed();
        Assert.True(HasLeftOutWord(await gmHears.UntilChanged()));
        Assert.Empty(await marlowHears.UntilChanged());
        Assert.Empty(await daceHears.UntilChanged());
    }

    [Theory]
    [InlineData("abc-123", "abc-123")]
    [InlineData("0f8fa1d2-5b3c-4b1e-9d2a-1c2b3d4e5f60", "0f8fa1d2-5b3c-4b1e-9d2a-1c2b3d4e5f60")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("<script>", null)]
    [InlineData("a\"b", null)]
    public void AChangeName_IsPassedOnOnlyWhenPlain(string? header, string? want)
    {
        Assert.Equal(want, LeftOutRatings.ChangeId(header));
        Assert.Null(LeftOutRatings.ChangeId(new string('a', 65)));
    }

    [Fact]
    public async Task UnknownCards_AndKeys_AreNotFound_AndAKeyIsGoodForItsOwnCardOnly()
    {
        FourScouts();
        var kestrelKey = KeyOf(await Scouts(_gm, _kestrel), "Dunlin");
        var wrenKey = KeyOf(await Scouts(_gm, _wren), "Dunlin");

        Assert.NotEqual(kestrelKey, wrenKey);
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.GetAsync("/api/longlist/99999/scouts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.PostAsync($"/api/longlist/{_kestrel}/scouts/{wrenKey}/leave-out", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.PostAsync($"/api/longlist/{_kestrel}/scouts/9003/leave-out", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.PostAsync($"/api/longlist/99999/scouts/{kestrelKey}/count-again", null)).StatusCode);

        // A DND player's card is off the longlist, and so is this.
        await Rpc(_gm, "longlist.setDesignation", new { entryId = _kestrel, designation = "dnd", reason = "Toxic" });
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.GetAsync($"/api/longlist/{_kestrel}/scouts")).StatusCode);
    }

    [Fact]
    public async Task TheSummary_CountsLeftOutRatingsByCard()
    {
        FourScouts();
        await LeaveOut(_gm, _kestrel, KeyOf(await Scouts(_gm, _kestrel), "Dunlin"));
        await LeaveOut(_gm, _kestrel, KeyOf(await Scouts(_gm, _kestrel), "Mopsy"));
        await LeaveOut(_gm, _wren, KeyOf(await Scouts(_gm, _wren), "Dunlin"));

        var summary = await Json(await _gm.GetAsync("/api/longlist/left-out"));

        Assert.Equal(2, summary.GetProperty(_kestrel.ToString()).GetInt32());
        Assert.Equal(1, summary.GetProperty(_wren.ToString()).GetInt32());
        Assert.Equal(2, (await Card(_kestrel)).GetProperty("leftOut").GetInt32());
    }

    [Fact]
    public async Task ACardTakenOffTheLonglist_DoesNotBringItsMarkBack_WhenThePlayerIsAddedAgain()
    {
        FourScouts();
        await LeaveOut(_gm, _kestrel, KeyOf(await Scouts(_gm, _kestrel), "Dunlin"));

        await Rpc(_gm, "longlist.remove", new { entryId = _kestrel });
        using (var db = Db()) Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM server_left_out_ratings;"));
        await Rpc(_gm, "longlist.add", new { playerName = "Kestrel", rscId = "R1" });
        long again;
        using (var db = Db()) again = db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id = 'R1';");
        Sheet(again, "9003", "Dunlin", [2, 3, 2, 9, 3]);

        var row = Row(await Scouts(_gm, again), "Dunlin");
        Assert.Equal(JsonValueKind.Null, row.GetProperty("leftOut").ValueKind);
        Assert.Equal(0, (await Card(again)).GetProperty("leftOut").GetInt32());
    }

    [Fact]
    public async Task ARatingThatGoesAndIsMadeAgainFromScratch_Counts()
    {
        FourScouts();
        await LeaveOut(_gm, _kestrel, KeyOf(await Scouts(_gm, _kestrel), "Dunlin"));

        using (var db = Db()) db.Execute("DELETE FROM scout_ratings WHERE entry_id = @_kestrel AND scout = '9003';", new { _kestrel });
        Sheet(_kestrel, "9003", "Dunlin", [2, 3, 2, 9, 3]);

        Assert.Equal(JsonValueKind.Null, Row(await Scouts(_gm, _kestrel), "Dunlin").GetProperty("leftOut").ValueKind);
        Assert.Equal(6.0, Doubles((await Card(_kestrel)).GetProperty("scores"))[0]);
    }

    [Fact]
    public async Task AMarkLeftBehind_IsSweptAway_AndNeverCounted()
    {
        FourScouts();
        // A mark whose rating is gone (as if a table were rebuilt without the triggers).
        using (var db = Db())
        {
            db.Execute("DROP TRIGGER trg_left_out_rating_gone;");
            db.Execute("INSERT INTO server_left_out_ratings (entry_id, scout, left_out_by, left_out_at) VALUES (@_kestrel, 'gone', '111', 'now');", new { _kestrel });
        }

        Assert.Equal(0, (await Card(_kestrel)).GetProperty("leftOut").GetInt32());
        await _gm.GetAsync("/api/longlist/left-out");
        using (var db = Db()) Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM server_left_out_ratings;"));
    }

    [Fact]
    public async Task ThePageIsServed()
    {
        var script = await _gm.GetAsync("/hub/scripts/web-ratings.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("openRatings", await script.Content.ReadAsStringAsync());
        Assert.Contains("web-ratings.js", await _gm.GetStringAsync("/hub/scripts/bridge.js"));
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
