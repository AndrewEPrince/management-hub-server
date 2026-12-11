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
/// The hub in a browser: the desktop app's own pages, served by the server and answered by
/// the desktop app's own code. These check the join between the two — that the pages arrive,
/// that requests reach the hub's handlers as the right person, and that the hub is closed to
/// scouts however it is asked.
/// </summary>
[Collection("server")]
public sealed class HubOnWebTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const long Elite = 3;
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_hub_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;
    private readonly long _kestrel;

    public HubOnWebTests()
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
            INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, current_mmr, contract_status, synced_at)
            VALUES ('R1', 'Kestrel', @Elite, 1512, 1512, 'Free Agent', 'now');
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

    /// <summary>One of the hub's requests, the way its pages send them.</summary>
    private static Task<HttpResponseMessage> Ask(HttpClient browser, string method, object? args = null)
        => browser.PostAsJsonAsync("/api/rpc", new { method, @params = args ?? new { } });

    private static async Task<JsonElement> Result(HttpClient browser, string method, object? args = null)
    {
        var reply = await Ask(browser, method, args);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return (await Json(reply)).GetProperty("result");
    }

    // ---- the pages ----

    [Fact]
    public async Task TheHubsOwnPagesAreServed_WithTheBridgeSwappedForTheServers()
    {
        var anyone = Browser();

        var page = await (await anyone.GetAsync("/hub/")).Content.ReadAsStringAsync();
        var bridge = await (await anyone.GetAsync("/hub/scripts/bridge.js")).Content.ReadAsStringAsync();
        var screen = await anyone.GetAsync("/hub/scripts/roster.js");

        Assert.Contains("scripts/app.js", page);          // the hub's index.html
        Assert.Contains("/api/rpc", bridge);              // the server's bridge...
        Assert.DoesNotContain("chrome.webview", bridge);  // ...not the desktop one
        Assert.Equal(HttpStatusCode.OK, screen.StatusCode);

        // The page points at an address that changes with each server start, and every file
        // answers there, so a script a browser saved earlier is never the one it runs.
        var versioned = System.Text.RegularExpressions.Regex.Match(page, "<base href=\"(/hub/v-[0-9]+/)\"").Groups[1].Value;
        Assert.NotEqual("", versioned);
        Assert.Equal(HttpStatusCode.OK, (await anyone.GetAsync(versioned + "scripts/players.js")).StatusCode);
        Assert.Contains("/api/rpc", await (await anyone.GetAsync(versioned + "scripts/bridge.js")).Content.ReadAsStringAsync());
        Assert.Contains("Current Rosters", await (await anyone.GetAsync(versioned + "scripts/web-rosters.js")).Content.ReadAsStringAsync());
        // The phone layout: the page tells a phone its real width, and the menu is served.
        Assert.Contains("name=\"viewport\"", page);
        Assert.Contains("mh-menu", await (await anyone.GetAsync(versioned + "scripts/web-mobile.js")).Content.ReadAsStringAsync());
        Assert.Contains("ph-planner", await (await anyone.GetAsync(versioned + "scripts/web-lists.js")).Content.ReadAsStringAsync());
        Assert.Contains("po-bar", await (await anyone.GetAsync(versioned + "scripts/web-offseason.js")).Content.ReadAsStringAsync());
        Assert.Contains("pm-bar", await (await anyone.GetAsync(versioned + "scripts/web-more.js")).Content.ReadAsStringAsync());
        // Tier colours: the hub's pages get them through the bridge, the Team page directly.
        Assert.Contains("web-tiers.js", await (await anyone.GetAsync(versioned + "scripts/bridge.js")).Content.ReadAsStringAsync());
        Assert.Contains("paintTiers", await (await anyone.GetAsync(versioned + "scripts/web-tiers.js")).Content.ReadAsStringAsync());
        Assert.Contains("#3498DB", await (await anyone.GetAsync(versioned + "scripts/tier-colors.js")).Content.ReadAsStringAsync());
        Assert.Contains("#3498DB", await (await anyone.GetAsync("/tier-colors.js")).Content.ReadAsStringAsync());
        // The Longlist page is the server's own copy: newest first, the status filters, the find box.
        var longlist = await (await anyone.GetAsync(versioned + "scripts/longlist.js")).Content.ReadAsStringAsync();
        Assert.Contains("Newest first", longlist);
        Assert.Contains("Free agents", longlist);
        Assert.Contains("Draft eligible", longlist);
        Assert.Contains("ll-find", longlist);
        Assert.Contains("longlist.get", longlist);      // still the hub's page underneath
        // So is Tryouts: players left out or always in.
        var tryouts = await (await anyone.GetAsync(versioned + "scripts/tryout.js")).Content.ReadAsStringAsync();
        Assert.Contains("tryout.setLeftOut", tryouts);
        Assert.Contains("tryout.setAlwaysIn", tryouts);
        Assert.Contains("export function setTryoutCard", tryouts);

        // A browser must ask before reusing a saved copy, or a fixed script goes unseen.
        Assert.True(screen.Headers.CacheControl?.NoCache);
        Assert.True((await anyone.GetAsync("/hub/styles/base.css")).Headers.CacheControl?.NoCache);
        Assert.True((await anyone.GetAsync("/team.js")).Headers.CacheControl?.NoCache);
    }

    // ---- the hub's requests ----

    [Fact]
    public async Task TheHubsRequestsAreAnsweredByTheHubsOwnCode()
    {
        Assert.Equal("pong", (await Result(_gm, "ping")).GetProperty("reply").GetString());

        var longlist = await Result(_gm, "longlist.get");
        Assert.Equal(Franchise, longlist.GetProperty("franchiseName").GetString());
        Assert.Equal("Kestrel", longlist.GetProperty("entries")[0].GetProperty("playerName").GetString());
    }

    [Fact]
    public async Task ARatingMadeThroughTheHub_IsFiledUnderWhoeverMadeIt()
    {
        var agm = await Joined(Marlow, "agm");

        await Ask(_gm, "longlist.setRating", new { entryId = _kestrel, category = "possession", value = 8 });
        await Ask(agm, "longlist.setRating", new { entryId = _kestrel, category = "possession", value = 4 });

        using var db = Db();
        var sheets = LonglistRepository.List(db, Franchise).Single().Sheets;
        Assert.Equal(8, sheets.Single(s => s.Scout == "111").Possession);
        Assert.Equal(4, sheets.Single(s => s.Scout == "222").Possession);

        // Each sees their own number as "mine", and both go into the score.
        Assert.Equal(8, (await Result(_gm, "longlist.get")).GetProperty("entries")[0].GetProperty("myRatings")[0].GetInt64());
        Assert.Equal(4, (await Result(agm, "longlist.get")).GetProperty("entries")[0].GetProperty("myRatings")[0].GetInt64());
        Assert.Equal(2, (await Result(_gm, "longlist.get")).GetProperty("entries")[0].GetProperty("scoutCount").GetInt32());
    }

    [Fact]
    public async Task AScoutsRatingOnTheScoutingPage_ShowsUpInTheGmsLonglist()
    {
        var scout = await Joined(Dace, null, Elite);

        await scout.PostAsJsonAsync("/api/scout/rating", new { entryId = _kestrel, category = "personality", value = 9 });
        await scout.PostAsJsonAsync("/api/scout/note", new { entryId = _kestrel, note = "Great comms." });

        var entry = (await Result(_gm, "longlist.get")).GetProperty("entries")[0];
        Assert.Equal(1, entry.GetProperty("scoutCount").GetInt32());
        Assert.Equal(9, entry.GetProperty("scores")[3].GetDouble());
        Assert.Equal("Dace", entry.GetProperty("notes")[0].GetProperty("scout").GetString());
        Assert.Equal("Great comms.", entry.GetProperty("notes")[0].GetProperty("note").GetString());
    }

    [Fact]
    public async Task ANoteWrittenThroughTheHub_ShowsTheWritersName_NotTheirDiscordId()
    {
        // Someone who signed in before names were kept has none on record.
        using (var db = Db()) db.Execute("DELETE FROM scouts;");

        await Ask(_gm, "longlist.setNote", new { entryId = _kestrel, note = "Calm under pressure." });

        var note = (await Result(_gm, "longlist.get")).GetProperty("entries")[0].GetProperty("notes")[0];
        Assert.Equal("Andrew", note.GetProperty("scout").GetString());
    }

    // ---- updates to the server ----

    // Servers move to each new release by themselves. A release without a working updater
    // would strand every one of them on it, so its parts are pinned here: taking any of them
    // out fails the tests, and publish-release.ps1 will not publish while the tests fail.
    [Fact]
    public async Task EveryBuildStillHasItsUpdater()
    {
        // The hourly check-and-install runs with the server.
        Assert.Contains(_factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is AutoUpdate);

        // The two requests the pages make are answered (a refusal to install is still an answer).
        Assert.Equal(HttpStatusCode.OK, (await Ask(_gm, "updates.check")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Ask(_gm, "updates.apply")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _gm.GetAsync("/api/updates")).StatusCode);

        // It knows where releases come from and whose signature to insist on.
        Assert.Matches("^[^/]+/[^/]+$", GitHubReleases.Repo);
        Assert.Matches("^[0-9A-F]{40}$", ServerUpdater.ExpectedThumbprint);

        // And the pages still carry the notice, the Settings button and the reload afterwards.
        var page = await (await _gm.GetAsync("/hub/")).Content.ReadAsStringAsync();
        Assert.Contains("update-notice", page);
        // The Off season box says what the server does with it.
        Assert.Contains("Permanent free agents become Draft Eligible", page);
        var bridge = await (await _gm.GetAsync("/hub/scripts/bridge.js")).Content.ReadAsStringAsync();
        Assert.Contains("/api/updates/check", bridge);
        Assert.Contains("updates.apply", bridge);
        Assert.Contains("server.restarting", bridge);
        var notice = await (await _gm.GetAsync("/hub/scripts/updates.js")).Content.ReadAsStringAsync();
        Assert.Contains("updates.apply", notice);
    }

    [Fact]
    public async Task UpdatingTheServerIsTheGmsAlone()
    {
        var agm = await Joined(Marlow, "agm");

        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(agm, "updates.apply")).StatusCode);
        Assert.False((await Result(agm, "updates.check")).GetProperty("available").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await agm.GetAsync("/api/updates")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agm.PostAsync("/api/updates/check", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agm.PostAsJsonAsync("/api/updates/automatic", new { on = false })).StatusCode);
    }

    [Fact]
    public async Task ACopyRunFromSource_IsNeverOfferedAnInstall_AndRefusesOne()
    {
        // The tests run the server from its build folder, which is exactly that case.
        Assert.False((await Result(_gm, "updates.check")).GetProperty("available").GetBoolean());

        var applied = await Result(_gm, "updates.apply");
        Assert.False(applied.GetProperty("ok").GetBoolean());
        Assert.Contains("source", applied.GetProperty("problem").GetString());
    }

    [Fact]
    public async Task InstallingUpdatesAutomaticallyIsOn_UntilTheGmTurnsItOff()
    {
        var before = await Json(await _gm.GetAsync("/api/updates"));
        Assert.True(before.GetProperty("automatic").GetBoolean());

        await _gm.PostAsJsonAsync("/api/updates/automatic", new { on = false });
        Assert.False((await Json(await _gm.GetAsync("/api/updates"))).GetProperty("automatic").GetBoolean());

        await _gm.PostAsJsonAsync("/api/updates/automatic", new { on = true });
        Assert.True((await Json(await _gm.GetAsync("/api/updates"))).GetProperty("automatic").GetBoolean());
    }

    [Fact]
    public async Task WhoYouAreIsTheLoginYouAlreadyHold()
    {
        var who = await Result(_gm, "auth.get");

        Assert.True(who.GetProperty("loggedIn").GetBoolean());
        Assert.Equal("Andrew", who.GetProperty("name").GetString());

        await Ask(_gm, "auth.logout");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Ask(_gm, "ping")).StatusCode);
    }

    // ---- who the hub is closed to ----

    [Fact]
    public async Task TheHubIsClosedToScouts_WhateverTheyAskFor()
    {
        var scout = await Joined(Dace, null, Elite);

        foreach (var method in new[] { "ping", "longlist.get", "roster.get", "players.list", "settings.get", "longlist.setDesignation" })
        {
            var refused = await Ask(scout, method, new { entryId = _kestrel, designation = "dnd" });
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.DoesNotContain("Kestrel", await refused.Content.ReadAsStringAsync());
        }

        using var db = Db();
        Assert.Null(db.ExecuteScalar<string?>("SELECT designation FROM longlist_entries;"));
    }

    [Fact]
    public async Task TheHubIsClosedToAnyoneNotSignedInOrNotYetAccepted()
    {
        var waiting = Browser();
        var link = (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString();
        await SignIn(waiting, Dace, link);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Ask(Browser(), "longlist.get")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Ask(waiting, "longlist.get")).StatusCode);
    }

    [Fact]
    public async Task TheGmViewingAsAScout_IsShutOutOfTheHubToo()
    {
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "scout" });

        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(_gm, "longlist.get")).StatusCode);
    }

    [Fact]
    public async Task OnlyTheGmChangesTheServersSettings()
    {
        var agm = await Joined(Marlow, "agm");

        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(agm, "settings.setFranchise", new { name = "Krakens" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Ask(agm, "longlist.get")).StatusCode);

        using var db = Db();
        Assert.Equal(Franchise, SettingsRepository.Get(db, "own_franchise_name"));
    }

    [Fact]
    public async Task ASheetIsGivenAsItsGoogleLink_AndTheIdInsideItIsWhatIsKept()
    {
        const string id = "1bF7AhJjqjkjEpjkhW0XVex4WcToJSDdbyXH013ieO2c";

        var saved = await Ask(_gm, "settings.setSheet", new { key = "sheet_tiermaker", value = $"https://docs.google.com/spreadsheets/d/{id}/edit#gid=0" });
        var folder = await Ask(_gm, "settings.setSheet", new { key = "sheet_sbv_folder", value = "https://drive.google.com/drive/folders/1LAMtIXBGxl5quNLRUi-JQSYK7N4TsTO6?usp=sharing" });
        var nonsense = await Ask(_gm, "settings.setSheet", new { key = "sheet_contracts", value = "https://example.com/not-a-sheet" });

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, folder.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, nonsense.StatusCode);

        using var db = Db();
        Assert.Equal(id, SettingsRepository.Get(db, "sheet_tiermaker"));
        Assert.Equal("1LAMtIXBGxl5quNLRUi-JQSYK7N4TsTO6", SettingsRepository.Get(db, "sheet_sbv_folder"));
        Assert.Null(SettingsRepository.Get(db, "sheet_contracts"));
    }

    // ---- one person at a time in a shared note ----

    private static async Task<JsonElement> Hold(HttpClient browser, string key)
        => await Json(await browser.PostAsJsonAsync("/api/note-locks/hold", new { key }));

    [Fact]
    public async Task WhoeverStartsWritingANote_HoldsIt_AndNobodyElseCanSaveOverThem()
    {
        var agm = await Joined(Marlow, "agm");

        Assert.True((await Hold(_gm, "roster:R1")).GetProperty("held").GetBoolean());

        // The AGM is told who has it, cannot take it, and cannot save over it.
        var refused = await Hold(agm, "roster:R1");
        Assert.False(refused.GetProperty("held").GetBoolean());
        Assert.Equal("Andrew", refused.GetProperty("by").GetString());
        var save = await agm.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = "AGM typing over the GM" });
        Assert.Equal(HttpStatusCode.Conflict, save.StatusCode);
        Assert.Contains("Andrew is writing", await save.Content.ReadAsStringAsync());

        // The holder saves as normal, and everyone can see who is writing where.
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = "GM's note" })).StatusCode);
        var seen = await Json(await agm.GetAsync("/api/note-locks"));
        Assert.Equal("Andrew", seen.GetProperty("locks").GetProperty("roster:R1").GetProperty("name").GetString());
        Assert.Equal("222", seen.GetProperty("me").GetString());

        // Once the GM is done, the AGM can write.
        await _gm.PostAsJsonAsync("/api/note-locks/release", new { key = "roster:R1" });
        Assert.True((await Hold(agm, "roster:R1")).GetProperty("held").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await agm.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = "AGM's turn" })).StatusCode);
        Assert.Equal("AGM's turn", (await RosterNotes(_gm)).GetProperty("R1").GetString());
    }

    [Fact]
    public async Task AShortlistNoteBeingWritten_CannotBeSavedOverThroughTheHubEither()
    {
        var agm = await Joined(Marlow, "agm");
        await Hold(_gm, "shortlist:7");

        var save = await Ask(agm, "shortlist.setNotes", new { entryId = 7, notes = "over the top" });

        Assert.Equal(HttpStatusCode.Conflict, save.StatusCode);
        // Someone else's note is not locked by it.
        Assert.True((await Hold(agm, "shortlist:8")).GetProperty("held").GetBoolean());
    }

    [Fact]
    public async Task SomeoneElseCannotLetGoOfYourNote_AndAHoldIsOnlyForARealNote()
    {
        var agm = await Joined(Marlow, "agm");
        await Hold(_gm, "roster:R1");

        await agm.PostAsJsonAsync("/api/note-locks/release", new { key = "roster:R1" });
        Assert.False((await Hold(agm, "roster:R1")).GetProperty("held").GetBoolean());

        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync("/api/note-locks/hold", new { key = "anything else" })).StatusCode);
    }

    [Fact]
    public async Task NoteHoldsAreClosedToScouts()
    {
        var scout = await Joined(Dace, null, Elite);

        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/note-locks")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.PostAsJsonAsync("/api/note-locks/hold", new { key = "roster:R1" })).StatusCode);
    }

    // ---- Tracker Network links ----

    private static async Task<JsonElement> TrackerLinksOf(HttpClient browser, string rscId = "R1")
        => await Json(await browser.GetAsync($"/api/tracker-links/{rscId}"));

    [Fact]
    public async Task ATrackerLinkIsSavedForThePlayer_SharedWithAgms_AndRemovedByEmptyingIt()
    {
        var agm = await Joined(Marlow, "agm");
        const string link = "https://rocketleague.tracker.network/rocket-league/profile/steam/76561198000000000/overview";

        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/tracker-link", new { rscId = "R1", url = "  " + link + "  " })).StatusCode);
        var saved = (await TrackerLinksOf(agm)).GetProperty("saved");
        Assert.Equal(link, saved.GetProperty("url").GetString());
        Assert.Equal("steam", saved.GetProperty("platform").GetString());
        Assert.Equal("76561198000000000", saved.GetProperty("handle").GetString());

        await agm.PostAsJsonAsync("/api/tracker-link", new { rscId = "R1", url = "" });
        Assert.Equal(JsonValueKind.Null, (await TrackerLinksOf(_gm)).GetProperty("saved").ValueKind);
    }

    [Fact]
    public async Task AProfileListsEveryLinkTheSheetHasForThePlayer_AndOnlyTheirs()
    {
        using (var db = Db())
            db.Execute(
                """
                INSERT INTO server_tracker_profiles (rsc_id, platform, handle, url) VALUES
                    ('R1', 'steam', '7656', 'https://rocketleague.tracker.network/rocket-league/profile/steam/7656/overview'),
                    ('R1', 'epic', 'Kestrel RL', 'https://rocketleague.tracker.network/rocket-league/profile/epic/Kestrel%20RL/overview'),
                    ('R2', 'xbl', 'Someone', 'https://rocketleague.tracker.network/rocket-league/profile/xbl/Someone/overview');
                """);

        var profiles = (await TrackerLinksOf(_gm)).GetProperty("profiles").EnumerateArray()
            .Select(p => $"{p.GetProperty("platform").GetString()}:{p.GetProperty("handle").GetString()}").ToList();

        Assert.Equal(["steam:7656", "epic:Kestrel RL"], profiles);
        Assert.Empty((await TrackerLinksOf(_gm, "R9")).GetProperty("profiles").EnumerateArray());
    }

    /// <summary>The saved link becomes something to click in a page, so only real Tracker
    /// Network addresses are kept.</summary>
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://rocketleague.tracker.network/rocket-league/profile/steam/1/overview")]   // not https
    [InlineData("https://rocketleague.tracker.network.evil.test/profile")]
    [InlineData("https://evil.test/?next=rocketleague.tracker.network")]
    [InlineData("https://user:pass@tracker.gg/rocket-league/profile/steam/1")]
    [InlineData("not a link")]
    public async Task AnythingThatIsNotATrackerNetworkLink_IsRefused(string url)
    {
        var refused = await _gm.PostAsJsonAsync("/api/tracker-link", new { rscId = "R1", url });

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await TrackerLinksOf(_gm)).GetProperty("saved").ValueKind);
    }

    [Fact]
    public async Task TrackerLinksAreClosedToScouts()
    {
        var scout = await Joined(Dace, null, Elite);

        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/tracker-links/R1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.PostAsJsonAsync("/api/tracker-link", new { rscId = "R1", url = "https://tracker.gg/rocket-league/profile/steam/1" })).StatusCode);
    }

    // ---- expiring contracts (the off season) ----

    private void Expired(string franchise, string rscId, string name, string team)
    {
        using var db = Db();
        // On the franchise's roster with a last season when the off season began; a free agent now.
        db.Execute(
            """
            INSERT INTO app_settings (key, value) VALUES ('current_season', 'S27') ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            INSERT INTO server_offseason_baseline (rsc_id, season, franchise_name, team_name, contract_status, contract_length, is_captain, player_name, mmr, taken_at)
            VALUES (@rscId, 'S27', @franchise, @team, 'Rostered', 1, 0, @name, 1500, 'now');
            UPDATE player_pool SET franchise_name = NULL, team_name = NULL, contract_status = 'Free Agent', contract_length = 0 WHERE rsc_id = @rscId;
            """, new { franchise, rscId, name, team });
    }

    private void OffSeasonBox(bool on)
    {
        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('tiermaker_outdated', @value) ON CONFLICT (key) DO UPDATE SET value = excluded.value;",
            new { value = on ? "false" : "true" });
    }

    [Fact]
    public async Task InTheOffSeason_TheFranchisesExpiringContractsReachTheGmAndAgms_AndNobodyElses()
    {
        var agm = await Joined(Marlow, "agm");
        Expired(Franchise, "R1", "Kestrel", "Kirin");
        Expired("Art Club", "R2", "Someone Else", "Pixels");
        OffSeasonBox(on: true);

        var answer = await Json(await agm.GetAsync("/api/expiring-contracts"));

        Assert.True(answer.GetProperty("offSeason").GetBoolean());
        var player = Assert.Single(answer.GetProperty("players").EnumerateArray());
        Assert.Equal("R1", player.GetProperty("rscId").GetString());
        Assert.Equal("Kirin", player.GetProperty("teamName").GetString());
        // Kestrel is still in the pool, so a free agent next season rather than leaving.
        Assert.Equal(1, player.GetProperty("returning").GetInt64());
    }

    [Fact]
    public async Task DuringTheSeason_NoContractIsShownAsExpiring()
    {
        Expired(Franchise, "R1", "Kestrel", "Kirin");
        OffSeasonBox(on: false);

        var answer = await Json(await _gm.GetAsync("/api/expiring-contracts"));

        Assert.False(answer.GetProperty("offSeason").GetBoolean());
        Assert.Empty(answer.GetProperty("players").EnumerateArray());
    }

    [Fact]
    public async Task ExpiringContractsAreClosedToScouts()
    {
        var scout = await Joined(Dace, null, Elite);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/expiring-contracts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/roster/contracts")).StatusCode);
    }

    [Fact]
    public async Task TheGmAndAgmsSeeTheSeasonsLeftOnTheirOwnPlayersContracts_AndNobodyElses()
    {
        using (var db = Db())
            db.Execute("""
                INSERT INTO player_pool (rsc_id, player_name, franchise_name, team_name, contract_status, contract_length, synced_at) VALUES
                    ('R7', 'Ours',      'The Shrine', 'Kirin',  'Rostered',         2, 'now'),
                    ('R8', 'Ours Hurt', 'The Shrine', 'Kirin',  'Inactive Reserve', 1, 'now'),
                    ('R9', 'Theirs',    'Art Club',   'Pixels', 'Rostered',         2, 'now');
                """);
        var agm = await Joined(Marlow, "agm");

        var answer = await Json(await agm.GetAsync("/api/roster/contracts"));

        Assert.False(answer.GetProperty("countedDown").GetBoolean());
        var held = answer.GetProperty("contracts").EnumerateArray()
            .ToDictionary(c => c.GetProperty("rscId").GetString()!, c => (c.GetProperty("seasonsLeft").GetInt64(), c.GetProperty("status").GetString()));
        Assert.Equal(2, held.Count);
        Assert.Equal((2L, "Rostered"), held["R7"]);
        Assert.Equal((1L, "Inactive Reserve"), held["R8"]);
    }

    // ---- each person's own layout ----

    private static async Task<JsonElement> Prefs(HttpClient browser)
        => (await Json(await browser.GetAsync("/api/prefs/players-columns"))).GetProperty("value");

    [Fact]
    public async Task ALayoutIsKeptForThePersonWhoMadeIt_AndNobodyElse()
    {
        var agm = await Joined(Marlow, "agm");
        Assert.Equal(JsonValueKind.Null, (await Prefs(_gm)).ValueKind);

        var mine = new { active = "Scouting", columns = new[] { "sbv1", "idr1" }, presets = new[] { new { name = "Scouting", columns = new[] { "sbv1", "idr1" } } } };
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/prefs/players-columns", mine)).StatusCode);

        // Handed back as it was saved, to the person who saved it.
        var back = await Prefs(_gm);
        Assert.Equal("Scouting", back.GetProperty("active").GetString());
        Assert.Equal(["sbv1", "idr1"], back.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToArray());
        Assert.Equal("Scouting", back.GetProperty("presets")[0].GetProperty("name").GetString());

        // The AGM's own is untouched, and saving theirs does not disturb the GM's.
        Assert.Equal(JsonValueKind.Null, (await Prefs(agm)).ValueKind);
        await agm.PostAsJsonAsync("/api/prefs/players-columns", new { active = "Default", columns = new[] { "gp1" }, presets = Array.Empty<object>() });
        Assert.Equal("Scouting", (await Prefs(_gm)).GetProperty("active").GetString());
        Assert.Equal("Default", (await Prefs(agm)).GetProperty("active").GetString());
    }

    [Fact]
    public async Task APreferenceThatIsNotOne_IsRefused()
    {
        var notJson = await _gm.PostAsync("/api/prefs/players-columns", new StringContent("not json", System.Text.Encoding.UTF8, "application/json"));
        var notAnObject = await _gm.PostAsync("/api/prefs/players-columns", new StringContent("[1,2,3]", System.Text.Encoding.UTF8, "application/json"));
        var tooBig = await _gm.PostAsync("/api/prefs/players-columns", new StringContent("{\"x\":\"" + new string('a', 20000) + "\"}", System.Text.Encoding.UTF8, "application/json"));
        var unknownKind = await _gm.PostAsJsonAsync("/api/prefs/something-else", new { a = 1 });
        var signedOut = await Browser().GetAsync("/api/prefs/players-columns");

        Assert.Equal(HttpStatusCode.BadRequest, notJson.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, notAnObject.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownKind.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, signedOut.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await Prefs(_gm)).ValueKind);
    }

    // ---- notes on the franchise's own players ----

    private static async Task<JsonElement> RosterNotes(HttpClient browser)
        => (await Json(await browser.GetAsync("/api/roster/notes"))).GetProperty("notes");

    [Fact]
    public async Task ANoteOnAPlayerIsSharedByTheGmAndAgms_AndClearedByEmptyingIt()
    {
        var agm = await Joined(Marlow, "agm");

        await _gm.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = "  Captain material.  " });

        // The AGM sees what the GM wrote, and can change it.
        Assert.Equal("Captain material.", (await RosterNotes(agm)).GetProperty("R1").GetString());
        await agm.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = "Captain material. Wants to move up." });
        Assert.Equal("Captain material. Wants to move up.", (await RosterNotes(_gm)).GetProperty("R1").GetString());

        // Emptying the box leaves no note behind.
        await _gm.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = "   " });
        Assert.False((await RosterNotes(_gm)).TryGetProperty("R1", out _));
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_roster_notes;"));
    }

    [Fact]
    public async Task RosterNotesAreClosedToScouts_AndToAnyoneNotSignedIn()
    {
        var scout = await Joined(Dace, null, Elite);
        await _gm.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = "GM-ONLY-THOUGHT" });

        var read = await scout.GetAsync("/api/roster/notes");
        var write = await scout.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = "scout was here" });

        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        Assert.DoesNotContain("GM-ONLY-THOUGHT", await read.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().GetAsync("/api/roster/notes")).StatusCode);
        Assert.Equal("GM-ONLY-THOUGHT", (await RosterNotes(_gm)).GetProperty("R1").GetString());
    }

    [Fact]
    public async Task ANoteWithNoPlayer_OrFarTooLong_IsRefused()
    {
        var noPlayer = await _gm.PostAsJsonAsync("/api/roster/note", new { rscId = "", note = "x" });
        var tooLong = await _gm.PostAsJsonAsync("/api/roster/note", new { rscId = "R1", note = new string('x', 4001) });

        Assert.Equal(HttpStatusCode.BadRequest, noPlayer.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task SyncingAutomaticallyIsOn_UntilTheGmTurnsItOff()
    {
        var agm = await Joined(Marlow, "agm");

        var fresh = await Result(_gm, "sync.state");
        Assert.True(fresh.GetProperty("automatic").GetBoolean());
        Assert.Equal(10, fresh.GetProperty("intervalMinutes").GetInt32());

        // Not an AGM's to change.
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(agm, "sync.setAutomatic", new { value = false })).StatusCode);
        Assert.True((await Result(_gm, "sync.state")).GetProperty("automatic").GetBoolean());

        await Ask(_gm, "sync.setAutomatic", new { value = false });
        Assert.False((await Result(_gm, "sync.state")).GetProperty("automatic").GetBoolean());

        // And with it off, or with setup unfinished, nothing starts on its own.
        using var db = Db();
        Assert.False(AutoSync.Wanted(db, new ServerPaths(_dataDir)));
        SettingsRepository.Set(db, "auto_sync", "true");
        Assert.False(AutoSync.Wanted(db, new ServerPaths(_dataDir)));   // this server never finished setup
    }

    [Theory]
    [InlineData("settings.pickCredential")]
    [InlineData("auth.login")]
    public async Task WhatOnlyADesktopAppCanDo_IsRefused(string method)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Ask(_gm, method)).StatusCode);
    }

    [Fact]
    public async Task ARequestTheHubDoesNotHave_IsNotFound()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Ask(_gm, "longlist.dropEverything")).StatusCode);
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
