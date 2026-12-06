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
/// The Scheduler: scrims, tryouts, combines and other dates beside the franchise's match days,
/// for the GM and AGMs, with Tryouts' sessions kept in step.
/// </summary>
[Collection("server")]
public sealed class ScheduleTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const long Elite = 3;
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_sched_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public ScheduleTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.AddSingleton<IDiscord>(_discord)));

        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();

        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', @Franchise);", new { Franchise });
        db.Execute("INSERT INTO franchises (franchise_id, franchise_name) VALUES (1, @Franchise), (2, 'Others');", new { Franchise });
        db.Execute("INSERT INTO teams (franchise_id, tier_id, name) VALUES (1, @Elite, 'Kirin'), (2, @Elite, 'Lynx');", new { Elite });
        db.Execute(
            """
            INSERT INTO season_fixtures (season, tier, match_day, match_day_num, played_on, team, opponent, synced_at) VALUES
                ('S27', 'Elite', 'Match Day 2', 2, '2026-12-07', 'Kirin', 'Lynx', 'now'),
                ('S27', 'Elite', 'Match Day 2', 2, '2026-12-07', 'Lynx', 'Kirin', 'now'),
                ('S27', 'Elite', 'Match Day 3', 3, '2026-12-09', 'Lynx', 'Gryphons', 'now');
            """);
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

    private static async Task<JsonElement> Week(HttpClient browser, string from = "2026-12-07", string to = "2026-12-13")
    {
        var reply = await browser.GetAsync($"/api/schedule?from={from}&to={to}");
        Assert.True(reply.StatusCode == HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        return await Json(reply);
    }

    private static async Task<JsonElement> Saved(HttpClient browser, object entry)
    {
        var reply = await browser.PostAsJsonAsync("/api/schedule", entry);
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        return (await Json(reply)).GetProperty("event");
    }

    private static async Task<JsonElement> Rpc(HttpClient browser, string method, object args)
    {
        var reply = await browser.PostAsJsonAsync("/api/rpc", new { method, @params = args });
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        return (await Json(reply)).GetProperty("result");
    }

    [Fact]
    public async Task MatchDaysShowTheFranchisesOwnGames_AndNothingElse()
    {
        var week = await Week(_gm);

        var day = Assert.Single(week.GetProperty("matchDays").EnumerateArray());
        Assert.Equal("2026-12-07", day.GetProperty("date").GetString());
        Assert.Equal("MD 2", day.GetProperty("label").GetString());
        var game = Assert.Single(day.GetProperty("games").EnumerateArray());
        Assert.Equal(("Kirin", "Elite", "Lynx"),
            (game.GetProperty("team").GetString(), game.GetProperty("tier").GetString(), game.GetProperty("opponent").GetString()));
        Assert.Equal("Kirin", Assert.Single(week.GetProperty("teams").EnumerateArray()).GetProperty("team").GetString());
    }

    /// <summary>A scrim saved before scrims stopped being added, put straight in the database.</summary>
    private long OldScrim()
    {
        using var db = Db();
        return db.ExecuteScalar<long>(
            """
            INSERT INTO server_schedule_events
                (franchise_name, kind, team, opponent, audience, tiers, first_day, last_day, start_time,
                 notes, created_by, created_by_name, created_at)
            VALUES (@Franchise, 'scrim', 'Kirin', 'Lynx Elite', 'tiers', 'Elite', '2026-12-11', '2026-12-11', '21:00',
                    '', '111', 'Andrew', '2026-12-01T12:00:00.0000000Z');
            SELECT last_insert_rowid();
            """, new { Franchise });
    }

    private static async Task<HttpResponseMessage> Post(HttpClient browser, object entry)
        => await browser.PostAsJsonAsync("/api/schedule", entry);

    private static async Task<string?> Error(HttpResponseMessage reply)
        => (await Json(reply)).GetProperty("error").GetString();

    [Fact]
    public async Task AnOldScrim_StillShowsAndCanBeChanged_ButNoNewScrimIsAdded()
    {
        var id = OldScrim();

        var listed = Assert.Single((await Week(_gm)).GetProperty("events").EnumerateArray());
        Assert.Equal(("scrim", "Kirin", "Elite"),
            (listed.GetProperty("kind").GetString(), listed.GetProperty("team").GetString(), listed.GetProperty("tiers")[0].GetString()));
        Assert.Empty((await Week(_gm, "2026-12-14", "2026-12-20")).GetProperty("events").EnumerateArray());

        // Changed in its own form, it is still checked as a scrim.
        var edited = await Saved(_gm, new { id, kind = "scrim", team = "kirin", opponent = "Gryphons", firstDay = "2026-12-12", start = "20:00", seen = listed.GetProperty("createdAt").GetString() });
        Assert.Equal(("Gryphons", "2026-12-12", JsonValueKind.Null),
            (edited.GetProperty("opponent").GetString(), edited.GetProperty("firstDay").GetString(), edited.GetProperty("end").ValueKind));
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(_gm, new { id, kind = "scrim", team = "Lynx", firstDay = "2026-12-12", start = "20:00" })).StatusCode);   // not our team
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(_gm, new { id, kind = "scrim", team = "Kirin", firstDay = "2026-12-12" })).StatusCode);                   // no start

        // A new one is refused, even a copy of this one.
        var added = await Post(_gm, new { kind = "scrim", team = "Kirin", opponent = "Gryphons", firstDay = "2026-12-19", start = "20:00" });
        Assert.Equal(HttpStatusCode.BadRequest, added.StatusCode);
        Assert.Equal("Scrims can no longer be added. Add an event instead.", await Error(added));
        using var db = Db();
        Assert.Equal(1, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_schedule_events WHERE kind = 'scrim';"));
    }

    [Theory]
    [InlineData("tryout")]
    [InlineData("scrim")]
    public async Task AnEntryCannotBeChangedIntoATryoutOrAScrim(string kind)
    {
        var id = (await Saved(_gm, new { kind = "other", title = "Tier lock", firstDay = "2026-12-12" })).GetProperty("id").GetInt64();

        var reply = await Post(_gm, new
        {
            id, kind, title = "Tier lock", team = "Kirin", audience = "tiers", tiers = new[] { "Elite" },
            firstDay = "2026-12-12", start = "17:00", end = "19:00",
        });

        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.Equal("An entry can't be changed into a different kind like that. Delete it and add a new one instead.", await Error(reply));
        using var db = Db();
        Assert.Equal("other", db.ExecuteScalar<string>("SELECT kind FROM server_schedule_events WHERE event_id = @id;", new { id }));
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM tryout_sessions;"));
    }

    [Fact]
    public async Task AnOldScrimCannotBecomeATryout_ButCanBecomeAnEvent()
    {
        var id = OldScrim();

        var tryout = await Post(_gm, new { id, kind = "tryout", audience = "tiers", tiers = new[] { "Elite" }, firstDay = "2026-12-11", start = "17:00", end = "19:00" });
        Assert.Equal(HttpStatusCode.BadRequest, tryout.StatusCode);

        var other = await Saved(_gm, new { id, kind = "other", title = "Scrim night", firstDay = "2026-12-11", start = "21:00", end = "23:00" });
        Assert.Equal("other", other.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task AnEditMadeOnAnOutOfDateCopy_IsRefused_AndACurrentOneGoesThrough()
    {
        var agm = await Joined(Marlow, "agm");
        var made = await Saved(_gm, new { kind = "other", title = "Tier lock", firstDay = "2026-12-10" });
        var id = made.GetProperty("id").GetInt64();
        var opened = made.GetProperty("createdAt").GetString();

        // Both open it; the AGM moves it first.
        var moved = await Saved(agm, new { id, kind = "other", title = "Tier lock", firstDay = "2026-12-12", seen = opened });

        // The GM's save, from what they opened, would put it back on the 10th: refused, saying who.
        var stale = await Post(_gm, new { id, kind = "other", title = "Tier lock", notes = "Bring the list", firstDay = "2026-12-10", seen = opened });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("Marlow changed this entry since you opened it. Close it and open it again to see their change.", await Error(stale));
        Assert.Equal("2026-12-12", Assert.Single((await Week(_gm)).GetProperty("events").EnumerateArray()).GetProperty("firstDay").GetString());

        // Opened again, it saves.
        var current = await Saved(_gm, new { id, kind = "other", title = "Tier lock", notes = "Bring the list", firstDay = "2026-12-12", seen = moved.GetProperty("updatedAt").GetString() });
        Assert.Equal("Bring the list", current.GetProperty("notes").GetString());

        // A page that sends nothing to check against (an older one) is not checked.
        await Saved(_gm, new { id, kind = "other", title = "Tier lock!", firstDay = "2026-12-12" });
    }

    [Fact]
    public async Task ARenameInTryouts_MakesAnEditOpenedBeforeItOutOfDate()
    {
        var agm = await Joined(Marlow, "agm");
        var tryout = await Saved(_gm, new { kind = "tryout", title = "Elite tryouts", audience = "tiers", tiers = new[] { "Elite" }, firstDay = "2026-12-10", start = "17:00", end = "19:00" });
        var id = tryout.GetProperty("id").GetInt64();
        var session = tryout.GetProperty("tryoutSessionId").GetInt64();

        await Rpc(agm, "tryout.renameSession", new { sessionId = session, name = "Elite tryouts, week 2" });

        var stale = await Post(_gm, new { id, kind = "tryout", title = "Elite tryouts", firstDay = "2026-12-10", start = "17:00", end = "19:00", seen = tryout.GetProperty("createdAt").GetString() });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.StartsWith("Marlow changed this entry", await Error(stale));
        // The rename stands.
        Assert.Equal("Elite tryouts, week 2", Assert.Single((await Week(_gm)).GetProperty("events").EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task ALinkedTryoutEditedHere_RenamesItsSession_AndMovesIt()
    {
        var tryout = await Saved(_gm, new { kind = "tryout", title = "Elite tryouts", audience = "tiers", tiers = new[] { "Elite" }, firstDay = "2026-12-10", start = "17:00", end = "19:00" });
        var session = tryout.GetProperty("tryoutSessionId").GetInt64();

        var edited = await Saved(_gm, new
        {
            id = tryout.GetProperty("id").GetInt64(), kind = "tryout", title = "Elite tryouts, late", audience = "tiers", tiers = new[] { "Elite" },
            firstDay = "2026-12-11", start = "18:00", end = "20:00", seen = tryout.GetProperty("createdAt").GetString(),
        });

        Assert.Equal(("Elite tryouts, late", "2026-12-11", session), (edited.GetProperty("title").GetString(), edited.GetProperty("firstDay").GetString(), edited.GetProperty("tryoutSessionId").GetInt64()));
        var listed = (await Rpc(_gm, "tryout.get", new { sessionId = session })).GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("sessionId").GetInt64() == session);
        Assert.Equal(("Elite tryouts, late", "2026-12-11", "18:00", "20:00"),
            (listed.GetProperty("name").GetString(), listed.GetProperty("date").GetString(), listed.GetProperty("start").GetString(), listed.GetProperty("end").GetString()));
    }

    [Fact]
    public async Task AnEditToAnEntryThatWasDeleted_IsNotFound()
    {
        var made = await Saved(_gm, new { kind = "other", title = "Staff meeting", firstDay = "2026-12-12" });
        var id = made.GetProperty("id").GetInt64();
        await _gm.PostAsync($"/api/schedule/{id}/delete", null);

        var reply = await Post(_gm, new { id, kind = "other", title = "Staff meeting, moved", firstDay = "2026-12-13", seen = made.GetProperty("createdAt").GetString() });

        Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
        // Undo brings back what was deleted, untouched.
        await _gm.PostAsync($"/api/schedule/{id}/restore", null);
        Assert.Equal("Staff meeting", Assert.Single((await Week(_gm)).GetProperty("events").EnumerateArray()).GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("23:00", "01:00", "An entry can't run past midnight ET. End it at 12 AM.")]
    [InlineData("19:00", "18:00", "An entry can't run past midnight ET. End it at 12 AM.")]
    [InlineData("19:00", "19:00", "The end time must be after the start.")]
    public async Task AnEndBeforeTheStart_IsRefused_SayingEntriesEndByMidnight(string start, string end, string why)
    {
        var reply = await Post(_gm, new { kind = "other", title = "Late night", firstDay = "2026-12-12", start, end });

        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.Equal(why, await Error(reply));
    }

    [Fact]
    public async Task ACombineRunsOverSeveralDays_OnTheWeekdaysChosen()
    {
        var combine = await Saved(_gm, new
        {
            kind = "combine", title = "Combines", audience = "all", firstDay = "2026-12-07", lastDay = "2026-12-17",
            weekdays = new[] { 1, 2, 3, 4 }, start = "20:00", end = "00:00",
        });

        Assert.Equal("24:00", combine.GetProperty("end").GetString());   // until midnight
        Assert.Equal([1, 2, 3, 4], combine.GetProperty("weekdays").EnumerateArray().Select(d => d.GetInt32()));
        // It shows in a week it only runs into.
        Assert.Single((await Week(_gm, "2026-12-14", "2026-12-20")).GetProperty("events").EnumerateArray());
    }

    [Theory]
    [InlineData("""{"kind":"other","title":"","firstDay":"2026-12-08"}""")]                                         // no title
    [InlineData("""{"kind":"other","title":"Meeting","firstDay":"2026-12-08","start":"19:00","end":"18:00"}""")]      // ends before it starts
    [InlineData("""{"kind":"other","title":"Meeting","firstDay":"2026-12-08","start":"19:00"}""")]                    // no end
    [InlineData("""{"kind":"other","title":"Meeting","firstDay":"2026-12-08","lastDay":"2026-12-01"}""")]             // last day first
    [InlineData("""{"kind":"scrim","team":"Kirin","firstDay":"2026-12-08","start":"19:00"}""")]                       // no new scrims
    [InlineData("""{"kind":"tryout","audience":"all","firstDay":"2026-12-08","start":"17:00","end":"19:00"}""")]      // a tryout is for one tier
    [InlineData("""{"kind":"party","title":"x","firstDay":"2026-12-08"}""")]
    public async Task WhatCannotBeSavedIsRefused_WithAReason(string entry)
    {
        var reply = await _gm.PostAsync("/api/schedule", new StringContent(entry, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace((await Json(reply)).GetProperty("error").GetString()));
    }

    [Fact]
    public async Task ADeletedEntryLeaves_AndUndoBringsItBack()
    {
        var id = (await Saved(_gm, new { kind = "other", title = "Staff meeting", audience = "staff", firstDay = "2026-12-12", start = "18:00", end = "19:00" }))
            .GetProperty("id").GetInt64();

        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync($"/api/schedule/{id}/delete", null)).StatusCode);
        Assert.Empty((await Week(_gm)).GetProperty("events").EnumerateArray());

        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync($"/api/schedule/{id}/restore", null)).StatusCode);
        Assert.Equal("staff", Assert.Single((await Week(_gm)).GetProperty("events").EnumerateArray()).GetProperty("audience").GetString());
    }

    [Fact]
    public async Task AnEditIsSignedByWhoeverMadeIt()
    {
        var agm = await Joined(Marlow, "agm");
        var id = (await Saved(_gm, new { kind = "other", title = "Draft", firstDay = "2026-12-12" })).GetProperty("id").GetInt64();

        var edited = await Saved(agm, new { id, kind = "other", title = "Draft night", firstDay = "2026-12-12" });

        Assert.Equal("Draft night", edited.GetProperty("title").GetString());
        Assert.Equal("Andrew", edited.GetProperty("createdBy").GetString());
        Assert.Equal("Marlow", edited.GetProperty("updatedBy").GetString());
    }

    [Fact]
    public async Task ATryoutAddedHere_IsASessionInTryoutsToo_AndStaysInStep()
    {
        var tryout = await Saved(_gm, new { kind = "tryout", title = "Elite tryouts", audience = "tiers", tiers = new[] { "Elite" }, firstDay = "2026-12-10", start = "17:00", end = "19:00" });
        var session = tryout.GetProperty("tryoutSessionId").GetInt64();

        // In Tryouts, with its day and times.
        var listed = (await Rpc(_gm, "tryout.get", new { sessionId = session })).GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("sessionId").GetInt64() == session);
        Assert.Equal(("Elite tryouts", "2026-12-10", "17:00", "19:00"),
            (listed.GetProperty("name").GetString(), listed.GetProperty("date").GetString(), listed.GetProperty("start").GetString(), listed.GetProperty("end").GetString()));

        // Renamed in Tryouts: the Scheduler shows the new name.
        await Rpc(_gm, "tryout.renameSession", new { sessionId = session, name = "Elite tryouts, week 2" });
        Assert.Equal("Elite tryouts, week 2", Assert.Single((await Week(_gm)).GetProperty("events").EnumerateArray()).GetProperty("title").GetString());

        // Not deleted from the Scheduler: it holds players and scores.
        Assert.Equal(HttpStatusCode.Conflict, (await _gm.PostAsync($"/api/schedule/{tryout.GetProperty("id").GetInt64()}/delete", null)).StatusCode);

        // Deleted in Tryouts: gone from the Scheduler too.
        await Rpc(_gm, "tryout.deleteSession", new { sessionId = session });
        Assert.Empty((await Week(_gm)).GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task ANewSessionInTryouts_WithADayAndTimes_GoesOnTheScheduler()
    {
        var made = await Rpc(_gm, "tryout.createSession", new { tierId = Elite, name = "Elite tryouts", date = "2026-12-10", start = "17:00", end = "19:00" });

        var entry = Assert.Single((await Week(_gm)).GetProperty("events").EnumerateArray());
        Assert.Equal(made.GetProperty("sessionId").GetInt64(), entry.GetProperty("tryoutSessionId").GetInt64());
        Assert.Equal(("tryout", "Elite tryouts", "Elite"),
            (entry.GetProperty("kind").GetString(), entry.GetProperty("title").GetString(), entry.GetProperty("tiers")[0].GetString()));

        // Its time changed from Tryouts.
        var changed = await _gm.PostAsJsonAsync("/api/schedule/tryout-time", new { sessionId = made.GetProperty("sessionId").GetInt64(), date = "2026-12-11", start = "18:00", end = "20:00" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("2026-12-11", Assert.Single((await Week(_gm)).GetProperty("events").EnumerateArray()).GetProperty("firstDay").GetString());
    }

    [Fact]
    public async Task AnUnnamedTryoutAddedHere_IsNamedAfterItsTierAndItsOwnDay()
    {
        var tryout = await Saved(_gm, new { kind = "tryout", audience = "tiers", tiers = new[] { "Elite" }, firstDay = "2026-12-10", start = "17:00", end = "19:00" });

        Assert.Equal("Elite 10 Dec", tryout.GetProperty("title").GetString());
    }

    [Fact]
    public async Task ANewSessionWithABadTime_IsNotMadeAtAll()
    {
        var reply = await _gm.PostAsJsonAsync("/api/rpc", new { method = "tryout.createSession", @params = new { tierId = Elite, date = "2026-12-10", start = "19:00", end = "17:00" } });

        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM tryout_sessions;"));
    }

    [Fact]
    public async Task OldSessionsHaveNoDay_AndStayOffTheScheduler()
    {
        var made = await Rpc(_gm, "tryout.createSession", new { tierId = Elite });

        var session = (await Rpc(_gm, "tryout.get", new { })).GetProperty("sessions")[0];
        Assert.Equal(made.GetProperty("sessionId").GetInt64(), session.GetProperty("sessionId").GetInt64());
        Assert.Equal(JsonValueKind.Null, session.GetProperty("date").ValueKind);
        Assert.Empty((await Week(_gm)).GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task AnAgmMayUseIt_AScoutMayNot()
    {
        var agm = await Joined(Marlow, "agm");
        var scout = await Joined(Dace, null, Elite);

        await Saved(agm, new { kind = "other", title = "Tier lock", firstDay = "2026-12-12" });

        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/schedule?from=2026-12-07&to=2026-12-13")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.PostAsJsonAsync("/api/schedule", new { kind = "other", title = "x", firstDay = "2026-12-12" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.PostAsync("/api/schedule/1/delete", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().GetAsync("/api/schedule?from=2026-12-07&to=2026-12-13")).StatusCode);
    }

    [Fact]
    public async Task TheScriptsAreServed_AndTheViewIsRemembered()
    {
        var page = await (await _gm.GetAsync("/hub/")).Content.ReadAsStringAsync();
        var versioned = System.Text.RegularExpressions.Regex.Match(page, "<base href=\"([^\"]+)\"").Groups[1].Value;

        Assert.Contains("web-scheduler.js", await (await _gm.GetAsync(versioned + "scripts/bridge.js")).Content.ReadAsStringAsync());
        Assert.Contains("Scheduler", await (await _gm.GetAsync(versioned + "scripts/web-scheduler.js")).Content.ReadAsStringAsync());
        Assert.Contains("askTryoutTime", await (await _gm.GetAsync(versioned + "scripts/web-tryouts.js")).Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/prefs/scheduler", new { view = "week" })).StatusCode);
        Assert.Equal("week", (await Json(await _gm.GetAsync("/api/prefs/scheduler"))).GetProperty("value").GetProperty("view").GetString());
    }

    [Fact]
    public void TodayIsTheEasternDay()
    {
        // 10 PM in New York on the 6th is already the 7th in London.
        Assert.Equal("2026-12-06", Schedule.TodayEastern(new DateTime(2026, 12, 7, 3, 0, 0, DateTimeKind.Utc)));
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
