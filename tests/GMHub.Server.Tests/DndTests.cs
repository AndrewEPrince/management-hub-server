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
/// The DND list: marking a player DND (with why) moves them off the longlist and out of every
/// scout's reach, and taking them off brings it all back.
/// </summary>
[Collection("server")]
public sealed class DndTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const long Elite = 3;
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_dnd_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;
    private readonly long _kestrel;

    public DndTests()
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
            INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, current_mmr, contract_status, synced_at) VALUES
                ('R1', 'Kestrel', @Elite, 1512, 1512, 'Free Agent', 'now'),
                ('R2', 'Wren',    @Elite, 1480, 1480, 'Free Agent', 'now');
            """, new { Elite });
        LonglistRepository.Add(db, Franchise, "R1", "Kestrel");
        _kestrel = db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id = 'R1';");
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

    private static async Task<HttpResponseMessage> Ask(HttpClient browser, string method, object args)
        => await browser.PostAsJsonAsync("/api/rpc", new { method, @params = args });

    private static async Task<JsonElement> Rpc(HttpClient browser, string method, object args)
    {
        var reply = await Ask(browser, method, args);
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        return (await Json(reply)).GetProperty("result");
    }

    private static async Task<JsonElement[]> DndList(HttpClient browser)
    {
        var reply = await browser.GetAsync("/api/dnd");
        Assert.True(reply.StatusCode == HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        return (await Json(reply)).GetProperty("players").EnumerateArray().ToArray();
    }

    private async Task<string[]> Longlist()
        => (await Rpc(_gm, "longlist.get", new { })).GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("playerName").GetString()!).ToArray();

    private static async Task<string[]> ScoutSees(HttpClient scout)
        => (await Json(await scout.GetAsync("/api/scout"))).GetProperty("players").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()!).ToArray();

    private async Task MarkKestrelDnd(string reason = "Toxic in comms")
    {
        var marked = await Rpc(_gm, "longlist.setDesignation", new { entryId = _kestrel, designation = "dnd", reason });
        Assert.DoesNotContain(marked.GetProperty("state").GetProperty("entries").EnumerateArray(),
            e => e.GetProperty("entryId").GetInt64() == _kestrel);
    }

    [Fact]
    public async Task MarkingDndNeedsAReason_AndWithoutOneNothingChanges()
    {
        var refused = await Ask(_gm, "longlist.setDesignation", new { entryId = _kestrel, designation = "dnd" });

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("why", (await Json(refused)).GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Kestrel", await Longlist());
        Assert.Empty(await DndList(_gm));
        using var db = Db();
        Assert.Null(db.ExecuteScalar<string?>("SELECT designation FROM longlist_entries WHERE entry_id = @_kestrel;", new { _kestrel }));
    }

    [Fact]
    public async Task MarkedDndOnTheLonglist_TheyMoveToTheDndList_WithTheReason()
    {
        await MarkKestrelDnd("Toxic in comms");

        Assert.DoesNotContain("Kestrel", await Longlist());
        var dnd = Assert.Single(await DndList(_gm));
        Assert.Equal("Kestrel", dnd.GetProperty("name").GetString());
        Assert.Equal("Toxic in comms", dnd.GetProperty("reason").GetString());
        Assert.Equal("longlist", dnd.GetProperty("from").GetString());
        Assert.Equal("Andrew", dnd.GetProperty("addedBy").GetString());
        Assert.Equal("Elite", dnd.GetProperty("tier").GetString());
        Assert.True(dnd.GetProperty("onLonglist").GetBoolean());
        Assert.Equal(0, dnd.GetProperty("scouts").GetInt32());   // nobody had rated them
        Assert.DoesNotContain("111",(await _gm.GetStringAsync("/api/dnd")));   // names, never Discord ids
    }

    [Fact]
    public async Task TakenOffTheDndList_TheirLonglistCardComesBack_WithItsRatings()
    {
        await Rpc(_gm, "longlist.setRating", new { entryId = _kestrel, category = "possession", value = 7 });
        await MarkKestrelDnd();
        var listed = Assert.Single(await DndList(_gm));
        Assert.Equal(1, listed.GetProperty("scouts").GetInt32());   // "1 scout's ratings kept"
        var id = listed.GetProperty("id").GetInt64();

        Assert.True((await _gm.PostAsync($"/api/dnd/{id}/remove", null)).IsSuccessStatusCode);

        Assert.Empty(await DndList(_gm));
        var card = (await Rpc(_gm, "longlist.get", new { })).GetProperty("entries").EnumerateArray()
            .Single(e => e.GetProperty("entryId").GetInt64() == _kestrel);
        Assert.Equal(JsonValueKind.Null, card.GetProperty("designation").ValueKind);
        Assert.Equal(7, card.GetProperty("scores")[0].GetDouble());

        // Undo puts them back, card hidden again.
        Assert.True((await _gm.PostAsync($"/api/dnd/{id}/restore", null)).IsSuccessStatusCode);
        Assert.Single(await DndList(_gm));
        Assert.DoesNotContain("Kestrel", await Longlist());
    }

    [Fact]
    public async Task ToAScout_ADndPlayerIsOutsideTheirTiers()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Take(dace, "R1");
        Assert.Contains("Kestrel", await ScoutSees(dace));

        await MarkKestrelDnd();

        Assert.DoesNotContain("Kestrel", await ScoutSees(dace));
        // Not found by the search at all, exactly as a player outside their tiers is not.
        Assert.Equal(0, (await Json(await dace.GetAsync("/api/scout/search?q=kes"))).GetProperty("results").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.PostAsJsonAsync("/api/scout/add", new { rscId = "R1" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await dace.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "possession", value = 5 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await dace.GetAsync($"/api/scout/history/{_kestrel}")).StatusCode);

        // A DND player not on the longlist cannot be put there by a scout either.
        Assert.Equal(1, (await Json(await dace.GetAsync("/api/scout/search?q=wren"))).GetProperty("results").GetArrayLength());
        await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R2", reason = "Asked not to be drafted" });
        Assert.Equal(0, (await Json(await dace.GetAsync("/api/scout/search?q=wren"))).GetProperty("results").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.PostAsJsonAsync("/api/scout/add", new { rscId = "R2" })).StatusCode);

        // Taken off, they are back.
        var id = (await DndList(_gm)).Single(p => p.GetProperty("name").GetString() == "Kestrel").GetProperty("id").GetInt64();
        await _gm.PostAsync($"/api/dnd/{id}/remove", null);
        Assert.Contains("Kestrel", await ScoutSees(dace));
    }

    [Fact]
    public async Task ADndPlayerCannotBePutBackOnTheLonglist_FromAnywhereButTheList()
    {
        await MarkKestrelDnd();

        var refused = await Ask(_gm, "longlist.add", new { playerName = "Kestrel", rscId = "R1" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("DND", (await Json(refused)).GetProperty("error").GetString());
        var typed = await Ask(_gm, "longlist.add", new { playerName = "kestrel" });
        Assert.Equal(HttpStatusCode.Conflict, typed.StatusCode);
    }

    [Fact]
    public async Task ATryoutsDndCall_PutsThemOnTheList_AndTakingItBackTakesThemOff()
    {
        var session = (await Rpc(_gm, "tryout.createSession", new { tierId = Elite, name = "Elite tryouts" })).GetProperty("sessionId").GetInt64();
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = session, name = "Wren", rscId = "R2" });
        var seat = (await Rpc(_gm, "tryout.get", new { sessionId = session })).GetProperty("participants")[0].GetProperty("seat").GetInt64();

        Assert.Equal(HttpStatusCode.BadRequest, (await Ask(_gm, "tryout.setVerdict", new { sessionId = session, seat, verdict = "dnd" })).StatusCode);
        await Rpc(_gm, "tryout.setVerdict", new { sessionId = session, seat, verdict = "dnd", reason = "Threw in rotation 3" });

        var dnd = Assert.Single(await DndList(_gm));
        Assert.Equal(("Wren", "tryout", "Elite tryouts", "Threw in rotation 3"),
            (dnd.GetProperty("name").GetString(), dnd.GetProperty("from").GetString(), dnd.GetProperty("fromDetail").GetString(), dnd.GetProperty("reason").GetString()));
        Assert.DoesNotContain("Wren", await Longlist());   // added to the longlist by the tryout, out of sight now
        var toLonglist = await Rpc(_gm, "tryout.toLonglist", new { sessionId = session, seat });
        Assert.False(toLonglist.GetProperty("ok").GetBoolean());

        await Rpc(_gm, "tryout.setVerdict", new { sessionId = session, seat, verdict = (string?)null });
        Assert.Empty(await DndList(_gm));
        Assert.Contains("Wren", await Longlist());
    }

    [Fact]
    public async Task OnTheDndPage_APlayerIsAddedOnce_AndTheirReasonCanBeChanged()
    {
        var added = await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R2", name = "ignored", reason = "Asked not to be drafted" });
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
        var player = (await Json(added)).GetProperty("player");
        Assert.Equal("Wren", player.GetProperty("name").GetString());   // the pool's name for them
        Assert.False(player.GetProperty("onLonglist").GetBoolean());
        Assert.Equal("dnd", player.GetProperty("from").GetString());

        Assert.Equal(HttpStatusCode.Conflict, (await _gm.PostAsJsonAsync("/api/dnd", new { name = "wren", reason = "Again" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R1", reason = "  " })).StatusCode);

        var marlow = await Joined(Marlow, role: "agm");
        var id = player.GetProperty("id").GetInt64();
        var edited = await marlow.PostAsJsonAsync($"/api/dnd/{id}/reason", new { reason = "Wants to stay in Master" });
        Assert.True(edited.IsSuccessStatusCode, await edited.Content.ReadAsStringAsync());
        var now = Assert.Single(await DndList(_gm));
        Assert.Equal(("Wants to stay in Master", "Marlow", "Andrew"),
            (now.GetProperty("reason").GetString(), now.GetProperty("editedBy").GetString(), now.GetProperty("addedBy").GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await marlow.PostAsJsonAsync($"/api/dnd/{id}/reason", new { reason = "" })).StatusCode);
    }

    [Fact]
    public async Task ScoutsCannotSeeOrChangeTheDndList()
    {
        await MarkKestrelDnd();
        var id = Assert.Single(await DndList(_gm)).GetProperty("id").GetInt64();
        var dace = await Joined(Dace, tiers: Elite);

        Assert.Equal(HttpStatusCode.Forbidden, (await dace.GetAsync("/api/dnd")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.PostAsJsonAsync("/api/dnd", new { rscId = "R2", reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.PostAsync($"/api/dnd/{id}/remove", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.PostAsJsonAsync($"/api/dnd/{id}/reason", new { reason = "x" })).StatusCode);
        Assert.Single(await DndList(_gm));
    }

    [Fact]
    public async Task TakenOffOrUndone_TheCardGetsBackItsSignCallAndPriority()
    {
        await Rpc(_gm, "longlist.setDesignation", new { entryId = _kestrel, designation = "sign" });
        await Rpc(_gm, "longlist.setPriority", new { entryId = _kestrel, priority = true });
        await MarkKestrelDnd();
        var id = Assert.Single(await DndList(_gm)).GetProperty("id").GetInt64();

        // Undo (restore after taking off) and taking off again: the card is as it was each time.
        for (var round = 0; round < 2; round++)
        {
            Assert.True((await _gm.PostAsync($"/api/dnd/{id}/remove", null)).IsSuccessStatusCode);
            var card = (await Rpc(_gm, "longlist.get", new { })).GetProperty("entries").EnumerateArray()
                .Single(e => e.GetProperty("entryId").GetInt64() == _kestrel);
            Assert.Equal("sign", card.GetProperty("designation").GetString());
            using var db = Db();
            Assert.Equal(1, db.ExecuteScalar<long>("SELECT priority FROM longlist_entries WHERE entry_id = @_kestrel;", new { _kestrel }));
            Assert.True((await _gm.PostAsync($"/api/dnd/{id}/restore", null)).IsSuccessStatusCode);
        }
    }

    [Fact]
    public async Task AHiddenDndCard_CannotBeDecidedOnFromAPageThatHasNotCaughtUp()
    {
        await MarkKestrelDnd();

        foreach (var (method, args) in new (string, object)[]
                 {
                     ("longlist.setDesignation", new { entryId = _kestrel, designation = "draft" }),
                     ("longlist.setPriority", new { entryId = _kestrel, priority = true }),
                     ("longlist.setRound", new { entryId = _kestrel, round = 2 }),
                 })
        {
            var refused = await Ask(_gm, method, args);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("Kestrel is on the DND list", (await Json(refused)).GetProperty("error").GetString());
        }
        Assert.False((await Rpc(_gm, "longlist.toShortlist", new { entryId = _kestrel })).GetProperty("ok").GetBoolean());
        using var db = Db();
        Assert.Equal("dnd", db.ExecuteScalar<string>("SELECT designation FROM longlist_entries WHERE entry_id = @_kestrel;", new { _kestrel }));
    }

    [Fact]
    public async Task ATypedNameTwoPlayersShare_IsRefused_UntilOneIsPicked()
    {
        using (var db = Db())
            db.Execute(
                """
                INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, current_mmr, contract_status, synced_at) VALUES
                    ('R3', 'Finch', @Elite, 1400, 1400, 'Free Agent', 'now'),
                    ('R4', 'Finch', @Elite, 1300, 1300, 'Free Agent', 'now');
                """, new { Elite });

        var typed = await _gm.PostAsJsonAsync("/api/dnd", new { name = "finch", reason = "Asked not to be drafted" });
        Assert.Equal(HttpStatusCode.Conflict, typed.StatusCode);
        Assert.Contains("More than one player is called", (await Json(typed)).GetProperty("error").GetString());
        Assert.True((await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R4", reason = "Asked not to be drafted" })).IsSuccessStatusCode);
        Assert.Equal(1300, Assert.Single(await DndList(_gm)).GetProperty("mmr").GetInt32());
    }

    [Fact]
    public async Task ChangingATryoutCall_LeavesALonglistDndAlone_AndTakingOffClearsTheCall()
    {
        var session = (await Rpc(_gm, "tryout.createSession", new { tierId = Elite, name = "Elite tryouts" })).GetProperty("sessionId").GetInt64();
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = session, name = "Kestrel", rscId = "R1" });
        var seat = (await Rpc(_gm, "tryout.get", new { sessionId = session })).GetProperty("participants")[0].GetProperty("seat").GetInt64();

        // Marked on the longlist, and the tryout's call says DND too.
        await MarkKestrelDnd();
        using (var db = Db()) db.Execute("UPDATE tryout_participants SET verdict = 'dnd';");
        await Rpc(_gm, "tryout.setVerdict", new { sessionId = session, seat, verdict = "maybe" });
        var listed = Assert.Single(await DndList(_gm));   // the longlist's DND stands

        // Taken off the list, the tryout's DND call goes too.
        await Rpc(_gm, "tryout.setVerdict", new { sessionId = session, seat, verdict = "dnd", reason = "Again" });
        await _gm.PostAsync($"/api/dnd/{listed.GetProperty("id").GetInt64()}/remove", null);
        using var after = Db();
        Assert.Null(after.ExecuteScalar<string?>("SELECT verdict FROM tryout_participants;"));
    }

    [Fact]
    public async Task ThePageIsServed()
    {
        var script = await _gm.GetAsync("/hub/scripts/web-dnd.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("askDndReason", await script.Content.ReadAsStringAsync());
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
