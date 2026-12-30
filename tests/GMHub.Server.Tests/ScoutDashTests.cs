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
/// A scout's own list, and "Assign scout" on the longlist, through the real server.
///
/// The promises being tested: a scout's page starts empty and holds only the players they
/// added by search, the ones the GM or an AGM assigned to them, and the ones they have already
/// rated or noted (so the upgrade hides nobody's work); the search never lists the longlist;
/// only the GM and AGMs assign, and only to scouts who cover the player's tier; and a scout is
/// never told who else has a player, or who gave them one.
/// </summary>
[Collection("server")]
public sealed class ScoutDashTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");
    private static readonly DiscordUser Rook = new("444", "Rook");
    private static readonly DiscordUser Lark = new("555", "Lark");

    private const long Elite = 3, Veteran = 4, Amateur = 9;
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_dash_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    // Longlist cards, by player. Typed is a name typed in by hand: not in the pool, so no tier.
    private readonly long _kestrel, _halcyard, _minnow, _typed;

    public ScoutDashTests()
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

        // The league's pool: three Elite players, one Veteran, and one in a tier the franchise
        // has no team in.
        Pool(db, "R1", "Kestrel", Elite, 1512);
        Pool(db, "R2", "Mossback", Elite, 1488);
        Pool(db, "R3", "Halcyard", Veteran, 1403);
        Pool(db, "R4", "Minnow", Amateur, 900);
        Pool(db, "R5", "Kestrine", Elite, 1450);

        // On the longlist: Kestrel, Halcyard, Minnow, and a name typed in by hand.
        foreach (var (id, name) in new[] { ("R1", "Kestrel"), ("R3", "Halcyard"), ("R4", "Minnow") })
            LonglistRepository.Add(db, Franchise, id, name);
        LonglistRepository.Add(db, Franchise, null, "Typed Guy");
        _kestrel = Entry(db, "R1");
        _halcyard = Entry(db, "R3");
        _minnow = Entry(db, "R4");
        _typed = db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE player_name = 'Typed Guy';");
        LonglistRepository.SetDesignation(db, _kestrel, "draft");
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

    /// <summary>Someone who has joined and been accepted, with this role (a scout unless said)
    /// and these tiers.</summary>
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

    private Task Tier(DiscordUser user, long tier, bool on)
        => _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/tiers", new { tierId = tier, on });

    private static async Task<JsonElement> Page(HttpClient browser) => await Json(await browser.GetAsync("/api/scout"));

    private static async Task<string[]> Names(HttpClient browser)
        => (await Page(browser)).GetProperty("players").EnumerateArray().Select(p => p.GetProperty("name").GetString()!).ToArray();

    private static async Task<JsonElement> Mine(HttpClient browser, string name)
        => (await Page(browser)).GetProperty("players").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);

    private static Task<HttpResponseMessage> Add(HttpClient browser, string rscId)
        => browser.PostAsJsonAsync("/api/scout/add", new { rscId });

    private static Task<HttpResponseMessage> Remove(HttpClient browser, long entryId)
        => browser.PostAsJsonAsync("/api/scout/remove", new { entryId });

    private static Task<HttpResponseMessage> Rate(HttpClient browser, long entryId, long? value, string category = "possession")
        => browser.PostAsJsonAsync("/api/scout/rating", new { entryId, category, value });

    private static async Task<JsonElement> Picker(HttpClient browser, long entryId)
    {
        var reply = await browser.GetAsync($"/api/longlist/{entryId}/assign");
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return await Json(reply);
    }

    private static string KeyOf(JsonElement picker, string name, string list = "scouts")
        => picker.GetProperty(list).EnumerateArray().Single(s => s.GetProperty("name").GetString() == name).GetProperty("key").GetString()!;

    private static Task<HttpResponseMessage> SetAssigned(HttpClient browser, long entryId, string key, bool on)
        => browser.PostAsJsonAsync($"/api/longlist/{entryId}/assign/{key}", new { on });

    /// <summary>The GM gives one longlist player to one scout, by name, as the picker does.</summary>
    private async Task Assign(long entryId, string scout, bool on = true)
    {
        var key = KeyOf(await Picker(_gm, entryId), scout);
        Assert.Equal(HttpStatusCode.OK, (await SetAssigned(_gm, entryId, key, on)).StatusCode);
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(x => x.GetString()!).ToArray();

    private static async Task<JsonElement> Rpc(HttpClient browser, string method, object? args = null)
    {
        var reply = await browser.PostAsJsonAsync("/api/rpc", new { method, @params = args ?? new { } });
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return (await Json(reply)).GetProperty("result");
    }

    private async Task<JsonElement> Card(long entryId, HttpClient? browser = null)
        => (await Rpc(browser ?? _gm, "longlist.get")).GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("entryId").GetInt64() == entryId);

    private long Rows(string where = "1 = 1")
    {
        using var db = Db();
        return db.ExecuteScalar<long>($"SELECT count(*) FROM server_scout_players WHERE {where};");
    }

    // ---- the scout's own list ----

    [Fact]
    public async Task ANewScoutsPageIsEmpty_ThoughTheLonglistHasPlayersInTheirTier()
    {
        var dace = await Joined(Dace, tiers: [Elite, Veteran]);

        var page = await Page(dace);

        Assert.True(page.GetProperty("canScout").GetBoolean());
        Assert.Equal(0, page.GetProperty("players").GetArrayLength());
        var raw = page.GetRawText();
        Assert.DoesNotContain("Kestrel", raw);
        Assert.DoesNotContain("Halcyard", raw);
    }

    [Theory]
    [InlineData("note")]
    [InlineData("hubColumn")]
    [InlineData("addedCriterion")]
    [InlineData("removedCriterion")]
    public async Task AfterTheUpgrade_APlayerAScoutHasAlreadyWorkedOn_IsStillOnTheirPage(string kind)
    {
        // What an older server left: a sheet in scout_ratings, and nothing in server_scout_players.
        var dace = await Joined(Dace, tiers: Elite);
        using (var db = Db())
        {
            switch (kind)
            {
                case "note":
                    db.Execute("INSERT INTO scout_ratings (entry_id, scout, note, updated_at) VALUES (@_kestrel, '333', 'Quick hands.', 'then');", new { _kestrel });
                    break;
                case "hubColumn":
                    db.Execute("INSERT INTO scout_ratings (entry_id, scout, personality, updated_at) VALUES (@_kestrel, '333', 7, 'then');", new { _kestrel });
                    break;
                case "addedCriterion":
                    db.Execute("INSERT INTO server_scout_criteria (key, label, short, position, created_at) VALUES ('c_0000beef', 'Mechanics', 'MEC', 5, 'then');");
                    db.Execute("INSERT INTO scout_ratings (entry_id, scout, updated_at) VALUES (@_kestrel, '333', 'then');", new { _kestrel });
                    db.Execute("INSERT INTO server_scout_scores (entry_id, scout, criterion, value, updated_at) VALUES (@_kestrel, '333', 'c_0000beef', 8, 'then');", new { _kestrel });
                    break;
                case "removedCriterion":
                    // A number in a criterion the GM has since removed is still work: never hidden.
                    db.Execute("INSERT INTO scout_ratings (entry_id, scout, personality, updated_at) VALUES (@_kestrel, '333', 7, 'then');", new { _kestrel });
                    db.Execute("UPDATE server_scout_criteria SET archived_at = 'then' WHERE key = 'personality';");
                    break;
            }
        }
        Assert.Equal(0, Rows());

        var kestrel = await Mine(dace, "Kestrel");

        Assert.False(kestrel.GetProperty("assigned").GetBoolean());
        Assert.False(kestrel.GetProperty("canRemove").GetBoolean());
        Assert.Equal(["Kestrel"], await Names(dace));
        // And it cannot be taken off while the work is there.
        Assert.Equal(HttpStatusCode.Conflict, (await Remove(dace, _kestrel)).StatusCode);
        // A sheet with nothing on it is not work: Halcyard's empty row puts nobody on a page.
        using (var db = Db())
            db.Execute("INSERT INTO scout_ratings (entry_id, scout, note, updated_at) VALUES (@_halcyard, '333', '  ', 'then');", new { _halcyard });
        await Tier(Dace, Veteran, true);
        Assert.Equal(["Kestrel"], await Names(dace));
    }

    [Fact]
    public async Task ThePageCountsOnlyTheScoutsOwnList()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Add(dace, "R1");
        await Add(dace, "R2");

        // "N of M scouted" on the page is worked out from this list: two players, none of the
        // other longlist players in the tier.
        Assert.Equal(["Kestrel", "Mossback"], await Names(dace));
    }

    // ---- search ----

    [Fact]
    public async Task SearchFindsOnlyPlayersTheScoutCouldAdd_ByName_AndSaysNothingElse()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R2", reason = "Asked not to be drafted" });

        var raw = await dace.GetStringAsync("/api/scout/search?q=es");   // Kestrel, Kestrine (Elite); Mossback is DND
        var results = JsonDocument.Parse(raw).RootElement.GetProperty("results");

        Assert.Equal(["Kestrel", "Kestrine"], results.EnumerateArray().Select(r => r.GetProperty("name").GetString()).Order().ToArray());
        Assert.All(results.EnumerateArray(), r =>
        {
            Assert.Equal(["name", "rscId", "state"], r.EnumerateObject().Select(p => p.Name).Order().ToArray());
            // On the longlist (Kestrel) or not (Kestrine): the same answer.
            Assert.Equal("ok", r.GetProperty("state").GetString());
        });
        foreach (var never in new[] { "tier", "mmr", "listed", "notyours", "Elite", "1512", "draft" })
            Assert.DoesNotContain(never, raw, StringComparison.OrdinalIgnoreCase);

        // Outside their tiers, DND, and in a tier the franchise does not play in: not found.
        foreach (var q in new[] { "halcyard", "mossback", "minnow", "typed" })
            Assert.Equal(0, (await Json(await dace.GetAsync($"/api/scout/search?q={q}"))).GetProperty("results").GetArrayLength());
        // Never a list of everyone: nothing without two letters of a name.
        foreach (var q in new[] { "", "k", " k ", "%25", "_" })
            Assert.Equal(0, (await Json(await dace.GetAsync($"/api/scout/search?q={q}"))).GetProperty("results").GetArrayLength());

        // A scout with no tiers finds nobody.
        var rook = await Joined(Rook);
        Assert.Equal(0, (await Json(await rook.GetAsync("/api/scout/search?q=kes"))).GetProperty("results").GetArrayLength());
    }

    [Fact]
    public async Task SearchNeverHandsBackMoreThanEight_AndOnlyFromTheScoutsTiers()
    {
        using (var db = Db())
        {
            // Twenty Veteran players who would crowd an Elite scout's results out, and twelve Elite ones.
            for (var i = 0; i < 20; i++) Pool(db, $"V{i}", $"Aaron{i:00}", Veteran, 1000);
            for (var i = 0; i < 12; i++) Pool(db, $"E{i}", $"Zaaron{i:00}", Elite, 1000);
        }
        var dace = await Joined(Dace, tiers: Elite);

        var results = (await Json(await dace.GetAsync("/api/scout/search?q=aaron"))).GetProperty("results");

        Assert.Equal(8, results.GetArrayLength());
        Assert.All(results.EnumerateArray(), r => Assert.StartsWith("Zaaron", r.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task APlayerWhoseWholeNameIsOneLetter_CanBeFound_AndAFullNameComesFirst()
    {
        using (var db = Db())
        {
            Pool(db, "M1", "M", Elite, 1200);          // the league has a player called just "M"
            Pool(db, "M2", "q", Veteran, 1200);        // and one outside Dace's tiers
            Pool(db, "M3", "X", Elite, 1200);
            // Ten names that hold "Mo" earlier in the alphabet than the player called exactly "mo".
            for (var i = 0; i < 10; i++) Pool(db, $"A{i}", $"Amo{i:00}", Elite, 1000);
            Pool(db, "M4", "mo", Elite, 1200);
        }
        await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "M3", reason = "Asked not to be drafted" });
        var dace = await Joined(Dace, tiers: Elite);

        async Task<string[]> Found(string q)
            => (await Json(await dace.GetAsync($"/api/scout/search?q={Uri.EscapeDataString(q)}"))).GetProperty("results")
                .EnumerateArray().Select(r => r.GetProperty("name").GetString()!).ToArray();

        // One letter finds only the player whose whole name it is: never everyone with an M.
        Assert.Equal(["M"], await Found("m"));
        Assert.Equal(["M"], await Found(" M "));
        // Not one outside their tiers, not a DND one, and not a list of names holding the letter.
        Assert.Empty(await Found("q"));
        Assert.Empty(await Found("x"));
        Assert.Empty(await Found("k"));
        Assert.Empty(await Found("%"));
        Assert.Empty(await Found("_"));

        // A name typed in full is first, however many longer names hold it.
        var mo = await Found("MO");
        Assert.Equal(8, mo.Length);
        Assert.Equal("mo", mo[0]);

        // And they can be added like anyone else.
        Assert.Equal(HttpStatusCode.OK, (await Add(dace, "M1")).StatusCode);
        Assert.Equal(["M"], await Names(dace));
    }

    // ---- adding and taking off ----

    [Fact]
    public async Task AddingPutsThePlayerOnTheScoutsList_AndOnTheLonglistIfNeeded_WithTheSameAnswerEitherWay()
    {
        var dace = await Joined(Dace, tiers: Elite);

        var onLonglist = await Json(await Add(dace, "R1"));      // Kestrel has a card already
        var notOnLonglist = await Json(await Add(dace, "R2"));   // Mossback does not

        Assert.Equal(["added", "id"], onLonglist.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(["added", "id"], notOnLonglist.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.True(onLonglist.GetProperty("added").GetBoolean());
        Assert.True(notOnLonglist.GetProperty("added").GetBoolean());
        Assert.Equal(_kestrel, onLonglist.GetProperty("id").GetInt64());
        using (var db = Db())
        {
            Assert.Equal(Entry(db, "R2"), notOnLonglist.GetProperty("id").GetInt64());
            Assert.Equal(1, db.ExecuteScalar<long>("SELECT count(*) FROM longlist_entries WHERE rsc_id = 'R1';"));
        }
        Assert.Equal(["Kestrel", "Mossback"], await Names(dace));
        var kestrel = await Mine(dace, "Kestrel");
        Assert.False(kestrel.GetProperty("assigned").GetBoolean());
        Assert.True(kestrel.GetProperty("canRemove").GetBoolean());

        // Again: already theirs, and still one row.
        var again = await Json(await Add(dace, "R1"));
        Assert.False(again.GetProperty("added").GetBoolean());
        Assert.Equal(_kestrel, again.GetProperty("id").GetInt64());
        Assert.Equal(1, Rows($"entry_id = {_kestrel}"));

        // Outside their tiers, in no tier of the franchise's, DND, and nobody: the same refusal.
        await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R5", reason = "Asked not to be drafted" });
        foreach (var rscId in new[] { "R3", "R4", "R5", "nobody", "" })
            Assert.Equal(HttpStatusCode.Forbidden, (await Add(dace, rscId)).StatusCode);
        Assert.Equal(2, Rows());
    }

    [Fact]
    public async Task AScoutTakesOffAPlayerTheyAdded_OnlyWhileTheyHaveEnteredNothing()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Add(dace, "R1");

        // Rated: stays.
        await Rate(dace, _kestrel, 6);
        Assert.False((await Mine(dace, "Kestrel")).GetProperty("canRemove").GetBoolean());
        var rated = await Remove(dace, _kestrel);
        Assert.Equal(HttpStatusCode.Conflict, rated.StatusCode);
        Assert.Contains("rated or written", (await Json(rated)).GetProperty("error").GetString());

        // The rating undone, but a note written: stays.
        await Rate(dace, _kestrel, null);
        await dace.PostAsJsonAsync("/api/scout/note", new { entryId = _kestrel, note = "Late to rotate back." });
        Assert.Equal(HttpStatusCode.Conflict, (await Remove(dace, _kestrel)).StatusCode);
        Assert.Equal(["Kestrel"], await Names(dace));

        // Nothing entered any more: it goes. The longlist card stays where it is.
        await dace.PostAsJsonAsync("/api/scout/note", new { entryId = _kestrel, note = "" });
        Assert.True((await Mine(dace, "Kestrel")).GetProperty("canRemove").GetBoolean());
        var removed = await Remove(dace, _kestrel);
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.True((await Json(removed)).GetProperty("removed").GetBoolean());
        Assert.Empty(await Names(dace));
        Assert.Equal("Kestrel", (await Card(_kestrel)).GetProperty("playerName").GetString());

        // Not on the list (any more, never, outside their tiers, nobody): one answer for all.
        foreach (var id in new[] { _kestrel, _halcyard, _typed, 99999L })
            Assert.Equal(HttpStatusCode.NotFound, (await Remove(dace, id)).StatusCode);

        // The search puts them back.
        await Add(dace, "R1");
        Assert.Equal(["Kestrel"], await Names(dace));
    }

    [Fact]
    public async Task UndoingTheLastRating_LeavesThePlayerOnTheList_EvenOneThatWasThereOnlyByOldWork()
    {
        var dace = await Joined(Dace, tiers: Elite);
        using (var db = Db())
            db.Execute("INSERT INTO scout_ratings (entry_id, scout, possession, updated_at) VALUES (@_kestrel, '333', 7, 'then');", new { _kestrel });

        Assert.Equal(HttpStatusCode.OK, (await Rate(dace, _kestrel, null)).StatusCode);

        var kestrel = await Mine(dace, "Kestrel");
        Assert.True(kestrel.GetProperty("canRemove").GetBoolean());   // theirs now, with nothing entered
        Assert.Equal(1, Rows($"entry_id = {_kestrel} AND discord_id = '333' AND how = 'own'"));
    }

    // ---- who may assign ----

    [Fact]
    public async Task OnlyTheGmAndAgmsAssign()
    {
        var dace = await Joined(Dace, tiers: Elite);
        var marlow = await Joined(Marlow, "agm");
        var waiting = Browser();
        await SignIn(waiting, Lark, (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString());
        var stranger = Browser();
        var key = KeyOf(await Picker(_gm, _kestrel), "Dace");

        foreach (var (browser, expected) in new[] { (dace, HttpStatusCode.Forbidden), (waiting, HttpStatusCode.Unauthorized), (stranger, HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(expected, (await browser.GetAsync($"/api/longlist/{_kestrel}/assign")).StatusCode);
            Assert.Equal(expected, (await SetAssigned(browser, _kestrel, key, true)).StatusCode);
        }
        Assert.Equal(0, Rows());

        // The GM looking as a scout is a scout: refused, and never listed as one.
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "scout" });
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.GetAsync($"/api/longlist/{_kestrel}/assign")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SetAssigned(_gm, _kestrel, key, true)).StatusCode);
        await _gm.PostAsJsonAsync("/api/view-as", new { role = (string?)null });
        Assert.Equal(0, Rows());

        // An AGM assigns, exactly as the GM does, and is remembered as who did.
        Assert.Equal(HttpStatusCode.OK, (await SetAssigned(marlow, _kestrel, key, true)).StatusCode);
        var scout = (await Picker(_gm, _kestrel)).GetProperty("scouts").EnumerateArray().Single();
        Assert.True(scout.GetProperty("assigned").GetBoolean());
        Assert.Equal("Marlow", scout.GetProperty("byName").GetString());
        Assert.Equal(HttpStatusCode.OK, (await SetAssigned(_gm, _kestrel, key, false)).StatusCode);
        Assert.Equal(0, Rows());
    }

    // ---- the picker ----

    [Fact]
    public async Task ThePickerListsTheScoutsWhoCoverThePlayersTier_ByName_AndNeverADiscordId()
    {
        await Joined(Rook, tiers: Elite);
        await Joined(Dace, tiers: [Elite, Veteran]);
        await Joined(Lark, tiers: Veteran);           // not Elite
        await Joined(Marlow, "agm", Elite);           // an AGM is not a scout, whatever tiers are on them
        var waiting = Browser();                      // joined, not accepted
        await SignIn(waiting, new DiscordUser("666", "Wader"), (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString());

        var reply = await _gm.GetAsync($"/api/longlist/{_kestrel}/assign");
        var raw = await reply.Content.ReadAsStringAsync();
        var picker = JsonDocument.Parse(raw).RootElement;

        Assert.Equal("Kestrel", picker.GetProperty("name").GetString());
        Assert.Equal("Elite", picker.GetProperty("tier").GetString());
        Assert.Equal(JsonValueKind.Null, picker.GetProperty("why").ValueKind);
        Assert.Equal(["Dace", "Rook"], picker.GetProperty("scouts").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToArray());
        Assert.All(picker.GetProperty("scouts").EnumerateArray(), s => Assert.False(s.GetProperty("assigned").GetBoolean()));
        Assert.Equal(0, picker.GetProperty("stale").GetArrayLength());
        Assert.Empty(Strings(picker.GetProperty("assigned")));
        // As a whole value, not as three digits in a row: the reply holds random keys, and now and then one has "111" in it.
        foreach (var id in new[] { "111", "222", "333", "444", "555", "666" })
            Assert.DoesNotMatch($"(?<![0-9A-Za-z_-]){id}(?![0-9A-Za-z_-])", raw);

        // A scout's key is good for one card only: the same scout goes by another on the next.
        Assert.NotEqual(KeyOf(picker, "Dace"), KeyOf(await Picker(_gm, _halcyard), "Dace"));
        Assert.Equal(["Dace", "Lark"], (await Picker(_gm, _halcyard)).GetProperty("scouts").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToArray());
    }

    [Fact]
    public async Task ThePickerSaysWhyNobodyCanBeChosen()
    {
        var dace = await Joined(Dace, tiers: Veteran);

        // No scout has Elite.
        var noScouts = await Picker(_gm, _kestrel);
        Assert.Equal("noscouts", noScouts.GetProperty("why").GetString());
        Assert.Equal(0, noScouts.GetProperty("scouts").GetArrayLength());
        // Typed in by hand: not in the pool, so no tier and no scout.
        var noPool = await Picker(_gm, _typed);
        Assert.Equal("nopool", noPool.GetProperty("why").GetString());
        Assert.Equal(JsonValueKind.Null, noPool.GetProperty("tier").ValueKind);
        // In a tier the franchise has no team in.
        var noTier = await Picker(_gm, _minnow);
        Assert.Equal("notier", noTier.GetProperty("why").GetString());
        Assert.Equal("Amateur", noTier.GetProperty("tier").GetString());

        // And nobody can be given any of them, whatever is sent. (Dace's key on Halcyard's card
        // is not a key on these cards at all; a member's own key on the card is refused as such.)
        var onHalcyard = KeyOf(await Picker(_gm, _halcyard), "Dace");
        foreach (var entry in new[] { _kestrel, _typed, _minnow })
            Assert.Equal(HttpStatusCode.NotFound, (await SetAssigned(_gm, entry, onHalcyard, true)).StatusCode);
        string secret;
        using (var db = Db()) secret = LeftOutRatings.Secret(db);
        foreach (var entry in new[] { _kestrel, _typed, _minnow })
        {
            var refused = await SetAssigned(_gm, entry, LeftOutRatings.Key(secret, entry, Dace.Id), true);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.True((await Json(refused)).TryGetProperty("picker", out _));
        }
        Assert.Equal(0, Rows());
        Assert.Empty(await Names(dace));

        // Not on the longlist at all.
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.GetAsync("/api/longlist/99999/assign")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetAssigned(_gm, 99999, onHalcyard, true)).StatusCode);
    }

    // ---- assigning ----

    [Fact]
    public async Task AnAssignedPlayerShowsOnThatScoutsPage_Marked_AndOnNobodyElses()
    {
        var dace = await Joined(Dace, tiers: Elite);
        var rook = await Joined(Rook, tiers: Elite);

        var key = KeyOf(await Picker(_gm, _kestrel), "Dace");
        var reply = await SetAssigned(_gm, _kestrel, key, true);

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var picker = await Json(reply);
        Assert.Equal(["Dace"], Strings(picker.GetProperty("assigned")));
        var row = picker.GetProperty("scouts").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Dace");
        Assert.True(row.GetProperty("assigned").GetBoolean());
        Assert.Equal("Andrew", row.GetProperty("byName").GetString());
        Assert.False(picker.GetProperty("scouts").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Rook").GetProperty("assigned").GetBoolean());

        // Dace's page: there, marked, and not theirs to take off.
        var mine = await Mine(dace, "Kestrel");
        Assert.True(mine.GetProperty("assigned").GetBoolean());
        Assert.False(mine.GetProperty("canRemove").GetBoolean());
        var refused = await Remove(dace, _kestrel);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("assigned to you", (await Json(refused)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Rate(dace, _kestrel, 7)).StatusCode);

        // What Dace is sent says nothing of who gave them the player, or of anyone else.
        var sent = await dace.GetStringAsync("/api/scout");
        Assert.Equal(["assigned", "canRemove", "id", "name", "note", "ratings"],
            JsonDocument.Parse(sent).RootElement.GetProperty("players")[0].EnumerateObject().Select(p => p.Name).Order().ToArray());
        foreach (var never in new[] { "Andrew", "Rook", "byName", "tier", "mmr", "Elite", "draft", "round" })
            Assert.DoesNotContain(never, sent, StringComparison.OrdinalIgnoreCase);

        // Rook's page: unchanged, and Rook cannot reach the player by its id.
        Assert.Empty(await Names(rook));
        Assert.DoesNotContain("Kestrel", await rook.GetStringAsync("/api/scout"));
        Assert.DoesNotContain("Dace", await rook.GetStringAsync("/api/scout"));
        Assert.Equal(HttpStatusCode.NotFound, (await Rate(rook, _kestrel, 5)).StatusCode);

        // The longlist's card, for the GM and AGMs: who has them. Every card says, even with nobody.
        Assert.Equal(["Dace"], Strings((await Card(_kestrel)).GetProperty("assigned")));
        Assert.Empty(Strings((await Card(_halcyard)).GetProperty("assigned")));
        Assert.Empty(Strings((await Card(_typed)).GetProperty("assigned")));
        // Every longlist reply carries it, not only the first read.
        var afterChange = await Rpc(_gm, "longlist.setPriority", new { entryId = _kestrel, priority = true });
        Assert.Equal(["Dace"], Strings(afterChange.GetProperty("state").GetProperty("entries").EnumerateArray()
            .Single(e => e.GetProperty("entryId").GetInt64() == _kestrel).GetProperty("assigned")));
    }

    [Fact]
    public async Task SeveralScoutsCanHaveOnePlayer_AndTakingOneOffLeavesTheOthers()
    {
        var dace = await Joined(Dace, tiers: Elite);
        var rook = await Joined(Rook, tiers: Elite);
        var lark = await Joined(Lark, tiers: Elite);
        await Assign(_kestrel, "Rook");
        await Assign(_kestrel, "Dace");
        await Assign(_kestrel, "Lark");

        Assert.Equal(["Dace", "Lark", "Rook"], Strings((await Card(_kestrel)).GetProperty("assigned")));

        await Assign(_kestrel, "Rook", on: false);

        Assert.Equal(["Dace", "Lark"], Strings((await Card(_kestrel)).GetProperty("assigned")));
        Assert.Empty(await Names(rook));
        Assert.Equal(["Kestrel"], await Names(dace));
        Assert.Equal(["Kestrel"], await Names(lark));
    }

    [Fact]
    public async Task TakingAScoutOff_NeverDeletesWhatTheyRated_AndThePlayerStaysOnTheirPage()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Assign(_kestrel, "Dace");
        await Rate(dace, _kestrel, 8);
        await dace.PostAsJsonAsync("/api/scout/note", new { entryId = _kestrel, note = "Reads the play early." });

        await Assign(_kestrel, "Dace", on: false);

        var mine = await Mine(dace, "Kestrel");
        Assert.False(mine.GetProperty("assigned").GetBoolean());
        Assert.Equal(8, mine.GetProperty("ratings")[0].GetInt64());
        Assert.Equal("Reads the play early.", mine.GetProperty("note").GetString());
        Assert.False(mine.GetProperty("canRemove").GetBoolean());
        Assert.Empty(Strings((await Card(_kestrel)).GetProperty("assigned")));
        Assert.Equal(1, (await Card(_kestrel)).GetProperty("scoutCount").GetInt32());
        using var db = Db();
        Assert.Equal(8, db.ExecuteScalar<long>("SELECT possession FROM scout_ratings WHERE entry_id = @_kestrel AND scout = '333';", new { _kestrel }));
    }

    [Fact]
    public async Task APlayerAScoutAddedThemselves_AndWasThenAssigned_IsTheirsAgainWhenTakenOff()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Add(dace, "R1");
        await Assign(_kestrel, "Dace");

        Assert.Equal(2, Rows($"entry_id = {_kestrel} AND discord_id = '333'"));
        Assert.False((await Mine(dace, "Kestrel")).GetProperty("canRemove").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Remove(dace, _kestrel)).StatusCode);

        await Assign(_kestrel, "Dace", on: false);

        var mine = await Mine(dace, "Kestrel");
        Assert.False(mine.GetProperty("assigned").GetBoolean());
        Assert.True(mine.GetProperty("canRemove").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Remove(dace, _kestrel)).StatusCode);
        Assert.Empty(await Names(dace));
    }

    [Fact]
    public async Task AnUnratedAssignedPlayer_LeavesThePageWhenTakenOff()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Assign(_kestrel, "Dace");
        Assert.Equal(["Kestrel"], await Names(dace));

        await Assign(_kestrel, "Dace", on: false);

        Assert.Empty(await Names(dace));
        Assert.Equal(0, Rows());
    }

    [Fact]
    public async Task AssigningSaysWhatIsWanted_SoRepeatingItChangesNothing()
    {
        await Joined(Dace, tiers: Elite);
        var key = KeyOf(await Picker(_gm, _kestrel), "Dace");

        Assert.Equal(HttpStatusCode.OK, (await SetAssigned(_gm, _kestrel, key, true)).StatusCode);
        var marlow = await Joined(Marlow, "agm");
        Assert.Equal(HttpStatusCode.OK, (await SetAssigned(marlow, _kestrel, key, true)).StatusCode);
        Assert.Equal(1, Rows());
        // The first to assign is the one remembered.
        Assert.Equal("Andrew", (await Picker(_gm, _kestrel)).GetProperty("scouts")[0].GetProperty("byName").GetString());

        Assert.Equal(HttpStatusCode.OK, (await SetAssigned(_gm, _kestrel, key, false)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetAssigned(marlow, _kestrel, key, false)).StatusCode);
        Assert.Equal(0, Rows());

        // A key that names nobody on this card.
        Assert.Equal(HttpStatusCode.NotFound, (await SetAssigned(_gm, _kestrel, "0123456789abcdef01234567", true)).StatusCode);
    }

    [Fact]
    public async Task OnlyAScoutWhoCoversThePlayersTierCanBeGivenThem()
    {
        await Joined(Dace, tiers: Elite);
        await Joined(Lark, tiers: Veteran);
        await Joined(Marlow, "agm", Elite);
        string secret;
        using (var db = Db()) secret = LeftOutRatings.Secret(db);
        string KeyFor(DiscordUser user) => LeftOutRatings.Key(secret, _kestrel, user.Id);

        var wrongTier = await SetAssigned(_gm, _kestrel, KeyFor(Lark), true);
        var notAScout = await SetAssigned(_gm, _kestrel, KeyFor(Marlow), true);
        var theGm = await SetAssigned(_gm, _kestrel, KeyFor(Gm), true);

        Assert.Equal(HttpStatusCode.Conflict, wrongTier.StatusCode);
        Assert.Equal("Lark does not scout Elite any more.", (await Json(wrongTier)).GetProperty("error").GetString());
        Assert.Equal(["Dace"], (await Json(wrongTier)).GetProperty("picker").GetProperty("scouts").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToArray());
        Assert.Equal(HttpStatusCode.Conflict, notAScout.StatusCode);
        Assert.Equal("Marlow is not a scout any more.", (await Json(notAScout)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Conflict, theGm.StatusCode);
        Assert.Equal(0, Rows());
    }

    // ---- what changes afterwards ----

    [Fact]
    public async Task TakingTheTierAway_HidesTheAssignedPlayer_ShowsItAsStale_AndGivingItBackRestoresIt()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Joined(Rook, tiers: Elite);
        await Assign(_kestrel, "Dace");

        await Tier(Dace, Elite, false);

        // Hidden from the scout, as every player outside their tiers is; nothing was deleted.
        Assert.Empty(await Names(dace));
        Assert.Equal(HttpStatusCode.NotFound, (await Rate(dace, _kestrel, 5)).StatusCode);
        Assert.Equal(1, Rows());
        // The card names only scouts who can see the player; the picker says who is left over.
        Assert.Empty(Strings((await Card(_kestrel)).GetProperty("assigned")));
        var picker = await Picker(_gm, _kestrel);
        Assert.Equal(["Rook"], picker.GetProperty("scouts").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToArray());
        var stale = picker.GetProperty("stale").EnumerateArray().Single();
        Assert.Equal("Dace", stale.GetProperty("name").GetString());
        Assert.Equal("tier", stale.GetProperty("why").GetString());
        // It cannot be switched on for them, and can be taken off.
        Assert.Equal(HttpStatusCode.Conflict, (await SetAssigned(_gm, _kestrel, stale.GetProperty("key").GetString()!, true)).StatusCode);

        await Tier(Dace, Elite, true);

        Assert.True((await Mine(dace, "Kestrel")).GetProperty("assigned").GetBoolean());
        Assert.Equal(["Dace"], Strings((await Card(_kestrel)).GetProperty("assigned")));

        // Taken off while stale: gone for good.
        await Tier(Dace, Elite, false);
        var key = KeyOf(await Picker(_gm, _kestrel), "Dace", "stale");
        Assert.Equal(HttpStatusCode.OK, (await SetAssigned(_gm, _kestrel, key, false)).StatusCode);
        Assert.Equal(0, Rows());
        await Tier(Dace, Elite, true);
        Assert.Empty(await Names(dace));
    }

    [Fact]
    public async Task APlayerWhoMovesTier_IsOnlyStillWithScoutsWhoCoverTheNewOne()
    {
        var dace = await Joined(Dace, tiers: Elite);
        var rook = await Joined(Rook, tiers: [Elite, Veteran]);
        await Assign(_kestrel, "Dace");
        await Assign(_kestrel, "Rook");

        using (var db = Db()) db.Execute("UPDATE player_pool SET tier_id = @Veteran WHERE rsc_id = 'R1';", new { Veteran });

        Assert.Empty(await Names(dace));
        Assert.Equal(["Kestrel"], await Names(rook));
        Assert.Equal(["Rook"], Strings((await Card(_kestrel)).GetProperty("assigned")));
        var picker = await Picker(_gm, _kestrel);
        Assert.Equal("Veteran", picker.GetProperty("tier").GetString());
        Assert.Equal("Dace", picker.GetProperty("stale").EnumerateArray().Single().GetProperty("name").GetString());
    }

    [Fact]
    public async Task AScoutMadeAnAgm_IsNoLongerNamedOnTheCard_AndIsAgainWhenMadeAScout()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Assign(_kestrel, "Dace");

        await _gm.PostAsJsonAsync($"/api/team/members/{Dace.Id}/role", new { role = "agm" });

        Assert.Empty(Strings((await Card(_kestrel)).GetProperty("assigned")));
        var stale = (await Picker(_gm, _kestrel)).GetProperty("stale").EnumerateArray().Single();
        Assert.Equal("role", stale.GetProperty("why").GetString());
        Assert.Equal("noscouts", (await Picker(_gm, _kestrel)).GetProperty("why").GetString());
        Assert.Equal(1, Rows());

        await _gm.PostAsJsonAsync($"/api/team/members/{Dace.Id}/role", new { role = "scout" });

        Assert.Equal(["Dace"], Strings((await Card(_kestrel)).GetProperty("assigned")));
        Assert.True((await Mine(dace, "Kestrel")).GetProperty("assigned").GetBoolean());
    }

    [Fact]
    public async Task ADndPlayer_IsHiddenFromTheScoutAndThePicker_AndIsBackAssignedWhenTakenOffTheList()
    {
        var dace = await Joined(Dace, tiers: Elite);
        await Assign(_kestrel, "Dace");

        var marked = await Json(await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R1", reason = "Asked not to be drafted" }));
        var dndId = marked.GetProperty("player").GetProperty("id").GetInt64();

        Assert.Empty(await Names(dace));
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.GetAsync($"/api/longlist/{_kestrel}/assign")).StatusCode);
        string secret;
        using (var db = Db()) secret = LeftOutRatings.Secret(db);
        Assert.Equal(HttpStatusCode.NotFound, (await SetAssigned(_gm, _kestrel, LeftOutRatings.Key(secret, _kestrel, Dace.Id), false)).StatusCode);
        Assert.Equal(1, Rows());

        await _gm.PostAsync($"/api/dnd/{dndId}/remove", null);

        Assert.True((await Mine(dace, "Kestrel")).GetProperty("assigned").GetBoolean());
        Assert.Equal(["Dace"], Strings((await Card(_kestrel)).GetProperty("assigned")));
    }

    [Fact]
    public async Task RemovingTheCard_OrTheMember_ClearsTheirRows()
    {
        var dace = await Joined(Dace, tiers: [Elite, Veteran]);
        var rook = await Joined(Rook, tiers: Elite);
        await Assign(_kestrel, "Dace");
        await Assign(_kestrel, "Rook");
        await Add(rook, "R1");
        await Add(dace, "R3");
        Assert.Equal(4, Rows());

        // The card goes (the hub's own code, which deletes by hand): its rows go with it.
        await Rpc(_gm, "longlist.remove", new { entryId = _kestrel });
        Assert.Equal(0, Rows($"entry_id = {_kestrel}"));
        Assert.Equal(1, Rows());
        Assert.Equal(["Halcyard"], await Names(dace));

        // A new card for the same player starts with nobody.
        await Rpc(_gm, "longlist.add", new { playerName = "Kestrel", rscId = "R1" });
        using (var db = Db()) Assert.Empty(Strings((await Card(Entry(db, "R1"))).GetProperty("assigned")));
        Assert.Empty(await Names(rook));

        // The member goes: their rows go with them.
        await _gm.PostAsync($"/api/team/members/{Dace.Id}/remove", null);
        Assert.Equal(0, Rows());
    }

    // ---- live ----

    [Fact]
    public async Task Assigning_TellsEveryPageSomethingChanged_AndTheManagersPagesWhichCard()
    {
        await Joined(Dace, tiers: Elite);
        var key = KeyOf(await Picker(_gm, _kestrel), "Dace");
        var live = _factory.Services.GetRequiredService<LiveUpdates>();
        var (staffId, staff) = live.Listen(staff: true);
        var (scoutId, scout) = live.Listen(staff: false);
        try
        {
            using var named = new HttpRequestMessage(HttpMethod.Post, $"/api/longlist/{_kestrel}/assign/{key}") { Content = JsonContent.Create(new { on = true }) };
            named.Headers.Add("X-GMHub-Change", "abc-123");
            Assert.Equal(HttpStatusCode.OK, (await _gm.SendAsync(named)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SetAssigned(_gm, _kestrel, key, false)).StatusCode);

            List<string> Said(System.Threading.Channels.ChannelReader<string> lines)
            {
                var said = new List<string>();
                while (lines.TryRead(out var line)) said.Add(line);
                return said;
            }
            var toStaff = Said(staff);
            var toScout = Said(scout);

            // A scout's page is told only that something changed, never what.
            Assert.Equal(2, toScout.Count);
            Assert.All(toScout, line => Assert.Equal("data: changed\n\n", line));
            // The managers' pages are told which card, and whose change it was.
            var words = toStaff.Where(l => l.Contains("\"event\":\"longlist.changed\"")).ToList();
            Assert.Equal(2, words.Count);
            Assert.Contains($"\"entryId\":{_kestrel},\"change\":\"abc-123\"", words[0]);
            Assert.Contains("\"change\":null", words[1]);
            Assert.Equal(2, toStaff.Count(l => l == "data: changed\n\n"));
        }
        finally { live.StopListening(staffId); live.StopListening(scoutId); }
    }

    [Fact]
    public async Task AScoutsAddAndRemove_TellEveryPage_AndTheManagersOnlyOfANewCard()
    {
        var dace = await Joined(Dace, tiers: Elite);
        var live = _factory.Services.GetRequiredService<LiveUpdates>();
        var (staffId, staff) = live.Listen(staff: true);
        try
        {
            int Words() { var n = 0; while (staff.TryRead(out var line)) if (line.Contains("\"event\":\"longlist.changed\"")) n++; else if (line == "data: changed\n\n") n += 100; return n; }

            await Add(dace, "R1");                      // on the longlist already: no word about a card
            Assert.Equal(100, Words());
            await Add(dace, "R2");                      // a new card
            Assert.Equal(101, Words());
            await Remove(dace, _kestrel);
            Assert.Equal(100, Words());
            Assert.Equal(HttpStatusCode.Forbidden, (await Add(dace, "R3")).StatusCode);   // refused: nothing said
            Assert.Equal(0, Words());
        }
        finally { live.StopListening(staffId); }
    }

    [Fact]
    public async Task AChangeToWhoScoutsWhat_TellsTheManagersLonglistsToReadAgain()
    {
        var marlow = await Joined(Marlow, role: "agm");
        await Joined(Dace);
        await Joined(Rook);
        var live = _factory.Services.GetRequiredService<LiveUpdates>();
        var (staffId, staff) = live.Listen(staff: true);
        var (scoutId, scout) = live.Listen(staff: false);
        try
        {
            // What the managers' pages were told about the longlist since last asked, and how
            // many times a scout's page was told (only ever "changed").
            List<string> Words() { var said = new List<string>(); while (staff.TryRead(out var line)) if (line.Contains("\"event\":\"longlist.changed\"")) said.Add(line); return said; }
            int ToScout() { var n = 0; while (scout.TryRead(out var line)) { Assert.Equal("data: changed\n\n", line); n++; } return n; }

            // A tier given and taken away, by the GM or an AGM: the cards' "Scouts:" lines may differ.
            await Tier(Dace, Elite, true);
            var word = Assert.Single(Words());
            Assert.DoesNotContain("entryId", word);      // no one card: any of them may have changed
            Assert.DoesNotContain(Dace.Id, word);
            Assert.Equal(HttpStatusCode.OK, (await marlow.PostAsJsonAsync($"/api/team/members/{Dace.Id}/tiers", new { tierId = Elite, on = false })).StatusCode);
            Assert.Single(Words());
            // A role changed, and a member removed.
            await _gm.PostAsJsonAsync($"/api/team/members/{Dace.Id}/role", new { role = "agm" });
            Assert.Single(Words());
            await _gm.PostAsync($"/api/team/members/{Rook.Id}/remove", null);
            Assert.Single(Words());
            Assert.Equal(4, ToScout());

            // Refused, or for nobody: nothing is said.
            Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync($"/api/team/members/{Dace.Id}/tiers", new { tierId = Amateur, on = true })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync($"/api/team/members/{Dace.Id}/role", new { role = "gm" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await _gm.PostAsync($"/api/team/members/{Rook.Id}/remove", null)).StatusCode);
            var lark = await Joined(Lark);
            Words();
            Assert.Equal(HttpStatusCode.Forbidden, (await lark.PostAsJsonAsync($"/api/team/members/{Lark.Id}/tiers", new { tierId = Elite, on = true })).StatusCode);
            Assert.Empty(Words());
        }
        finally { live.StopListening(staffId); live.StopListening(scoutId); }
    }

    // ---- the database, and the pages ----

    [Fact]
    public void TheMigrationAddsOnlyItsOwnTable_SoAnOlderServerStillReadsEverything()
    {
        using var db = Db();
        Assert.True(ServerDb.SchemaVersion(db) >= 21);
        Assert.Equal(1, db.ExecuteScalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'server_scout_players';"));
        Assert.Equal(2, db.ExecuteScalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'trg_scout_players_%';"));

        // What v0.1.2 reads a scout's page from: untouched, and readable with a row here.
        db.Execute("INSERT INTO server_scout_players (entry_id, discord_id, how, added_at) VALUES (@_kestrel, '333', 'own', 'now');", new { _kestrel });
        db.Execute("INSERT INTO scout_ratings (entry_id, scout, possession, updated_at) VALUES (@_kestrel, '333', 7, 'now');", new { _kestrel });
        Assert.Equal(7, db.ExecuteScalar<long>(
            """
            SELECT sr.possession FROM longlist_entries le
            JOIN player_pool pp ON pp.rsc_id = le.rsc_id
            LEFT JOIN scout_ratings sr ON sr.entry_id = le.entry_id AND sr.scout = '333'
            WHERE le.entry_id = @_kestrel;
            """, new { _kestrel }));
        // Only the two ways a player gets onto a list are ever stored.
        Assert.Throws<SqliteException>(() => db.Execute(
            "INSERT INTO server_scout_players (entry_id, discord_id, how, added_at) VALUES (@_kestrel, '333', 'other', 'now');", new { _kestrel }));
    }

    [Fact]
    public async Task ThePagesCarryAssignScout_AndTheScoutsPageItsOwnList()
    {
        // The code being there is all this can say; that it works is checked in a browser.
        var anyone = Browser();
        var home = await (await anyone.GetAsync("/hub/")).Content.ReadAsStringAsync();
        var versioned = System.Text.RegularExpressions.Regex.Match(home, "<base href=\"(/hub/v-[0-9]+/)\"").Groups[1].Value;
        Assert.NotEqual("", versioned);

        var served = await anyone.GetAsync(versioned + "scripts/web-assign.js");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("text/javascript", served.Content.Headers.ContentType?.MediaType);
        var assign = await served.Content.ReadAsStringAsync();
        Assert.Contains("/api/longlist/${entryId}/assign", assign);
        Assert.Contains("Open the Team page", assign);
        Assert.Contains("href=\"/?team\"", assign);

        var wall = await anyone.GetStringAsync(versioned + "scripts/longlist.js");
        Assert.Contains("data-assign=\"${e.entryId}\"", wall);
        Assert.Contains(">Assign scout</button>", wall);
        Assert.Contains("import(\"./web-assign.js\")", wall);
        var phone = await anyone.GetStringAsync(versioned + "scripts/web-lists.js");
        Assert.Contains("data-do=\"assign\"", phone);
        Assert.Contains(">Assign scout</button>", phone);
        // Before the catch-all that opens the scouting sheet, or the button would open that.
        Assert.True(phone.IndexOf("b.dataset.do === \"assign\"", StringComparison.Ordinal) < phone.IndexOf("else openScout(entry(id));", StringComparison.Ordinal));
        Assert.Contains("on(\"longlist.changed\"", await anyone.GetStringAsync(versioned + "scripts/web-ratings.js"));

        var scout = await anyone.GetStringAsync("/scout.js");
        Assert.Contains("Assigned to you", scout);
        Assert.Contains("/api/scout/remove", scout);
        Assert.Contains("Take off my list", scout);
        Assert.DoesNotContain("already listed", scout);
        Assert.DoesNotContain("not yours to add", scout);
        Assert.DoesNotContain("added to the longlist", scout);
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
