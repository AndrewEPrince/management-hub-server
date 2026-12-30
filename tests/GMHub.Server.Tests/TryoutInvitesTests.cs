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
/// Tryouts' list of the longlist (who can be added, and how many tryouts each has been to) and
/// "Invite to next": who it takes off the session, who it only marks, and when the invite goes.
/// </summary>
[Collection("server")]
public sealed class TryoutInvitesTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const long Elite = 3;
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_tryinv_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public TryoutInvitesTests()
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
                ('R2', 'Wren',    @Elite, 1480, 1480, 'Free Agent', 'now'),
                ('R3', 'Avocet',  @Elite, 1450, 1450, 'Free Agent', 'now');
            """, new { Elite });
        LonglistRepository.Add(db, Franchise, "R1", "Kestrel");
        LonglistRepository.Add(db, Franchise, "R2", "Wren");
        LonglistRepository.Add(db, Franchise, "R3", "Avocet");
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

    private async Task<JsonElement> Rpc(string method, object args) => await Rpc(_gm, method, args);

    private static async Task<JsonElement> Rpc(HttpClient browser, string method, object args)
    {
        var reply = await Ask(browser, method, args);
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        return (await Json(reply)).GetProperty("result");
    }

    private async Task<long> Session(string name, params string[] players)
    {
        var session = (await Rpc("tryout.createSession", new { tierId = Elite, name })).GetProperty("sessionId").GetInt64();
        foreach (var player in players) await Rpc("tryout.addPlayer", new { sessionId = session, name = player });
        return session;
    }

    /// <summary>The longlist as Tryouts lists it with this session open.</summary>
    private async Task<JsonElement[]> Listed(long session)
        => (await Rpc("tryout.get", new { sessionId = session })).GetProperty("longlist").EnumerateArray().ToArray();

    private static string Name(JsonElement row) => row.GetProperty("playerName").GetString()!;

    private async Task<int> Tryouts(long session, string player)
        => (await Listed(session)).Single(r => Name(r) == player).GetProperty("tryouts").GetInt32();

    private async Task<bool> Invited(long session, string player)
        => (await Listed(session)).Single(r => Name(r) == player).GetProperty("invited").GetBoolean();

    private async Task<JsonElement> Card(long session, string player)
        => (await Rpc("tryout.get", new { sessionId = session })).GetProperty("participants").EnumerateArray()
            .Single(p => p.GetProperty("playerName").GetString() == player);

    private async Task<long> Seat(long session, string player) => (await Card(session, player)).GetProperty("seat").GetInt64();

    private static IEnumerable<int> Seats(JsonElement game)
        => game.GetProperty("blue").EnumerateArray().Concat(game.GetProperty("orange").EnumerateArray()).Select(s => s.GetInt32());

    /// <summary>A session of six where round 1 has a score (so all six have played), and a
    /// seventh, Wren, added afterwards who has not.</summary>
    private async Task<long> PlayedSession()
    {
        var session = await Session("Elite tryout", "Kestrel", "Guest 1", "Guest 2", "Guest 3", "Guest 4", "Guest 5");
        await Rpc("tryout.setResult", new { sessionId = session, rotation = 1, lobby = 1, blue = 3, orange = 1 });
        await Rpc("tryout.addPlayer", new { sessionId = session, name = "Wren" });
        return session;
    }

    [Fact]
    public async Task TheList_IsTheLonglist_LessThoseInTheSession_ByName()
    {
        var session = await Session("Elite tryout", "Wren");

        var listed = await Listed(session);

        Assert.Equal(["Avocet", "Kestrel"], listed.Select(Name));
        var kestrel = listed[1];
        Assert.Equal("R1", kestrel.GetProperty("rscId").GetString());
        Assert.Equal(1512, kestrel.GetProperty("mmr").GetDouble());
        Assert.Equal(0, kestrel.GetProperty("tryouts").GetInt32());
        Assert.False(kestrel.GetProperty("invited").GetBoolean());

        // Added from it, they leave it.
        await Rpc("tryout.addPlayer", new { sessionId = session, name = "Kestrel", rscId = "R1" });
        Assert.Equal(["Avocet"], (await Listed(session)).Select(Name));
    }

    [Fact]
    public async Task ADndPlayer_IsNotListed_AndIsBackOnceTakenOffTheDndList()
    {
        var session = await Session("Elite tryout");
        var added = await Json(await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R1", reason = "Toxic in comms" }));
        Assert.DoesNotContain("Kestrel", (await Listed(session)).Select(Name));

        var id = (await Json(await _gm.GetAsync("/api/dnd"))).GetProperty("players")[0].GetProperty("id").GetInt64();
        Assert.True((await _gm.PostAsync($"/api/dnd/{id}/remove", null)).IsSuccessStatusCode, added.GetRawText());
        Assert.Contains("Kestrel", (await Listed(session)).Select(Name));
    }

    [Fact]
    public async Task TheCounter_CountsTryoutsPlayedIn_NotOnesOnlyAddedTo()
    {
        var first = await PlayedSession();
        var open = await Session("Next tryout");

        // Kestrel played a game with a score; Wren was added and never played; Avocet was not there.
        Assert.Equal(1, await Tryouts(open, "Kestrel"));
        Assert.Equal(1, await Tryouts(open, "Guest 3"));
        Assert.Equal(0, await Tryouts(open, "Wren"));
        Assert.Equal(0, await Tryouts(open, "Avocet"));

        // Left out after playing, they were still there.
        await Rpc("tryout.setLeftOut", new { sessionId = first, seat = await Seat(first, "Kestrel"), leftOut = true });
        Assert.Equal(1, await Tryouts(open, "Kestrel"));

        // The session that is open is not in anyone's count: from the first session, the second
        // (no games, nobody in it) adds nothing, and the first's own players are not listed.
        var fromFirst = await Listed(first);
        Assert.DoesNotContain("Kestrel", fromFirst.Select(Name));
        Assert.Equal(0, fromFirst.Single(r => Name(r) == "Avocet").GetProperty("tryouts").GetInt32());
    }

    [Fact]
    public async Task ALonglistCard_SaysHowManyTryoutsThePlayerHasBeenTo()
    {
        await PlayedSession();

        async Task<int> OnTheCard(string player)
            => (await Rpc("longlist.get", new { })).GetProperty("entries").EnumerateArray()
                .Single(e => Name(e) == player).GetProperty("tryouts").GetInt32();

        // Kestrel played a scored game; Wren was added and never played; Avocet was not there.
        Assert.Equal(1, await OnTheCard("Kestrel"));
        Assert.Equal(0, await OnTheCard("Wren"));
        Assert.Equal(0, await OnTheCard("Avocet"));

        // A second tryout played in makes two, with no session left out of the count.
        var second = await Session("Second tryout", "Kestrel", "Guest 1", "Guest 2", "Guest 3", "Guest 4", "Guest 5");
        await Rpc("tryout.setResult", new { sessionId = second, rotation = 1, lobby = 1, blue = 3, orange = 1 });
        Assert.Equal(2, await OnTheCard("Kestrel"));

        // Seated in a tryout nobody has played yet is not having been to it.
        await Session("Not played yet", "Avocet");
        Assert.Equal(0, await OnTheCard("Avocet"));
    }

    [Fact]
    public async Task APlayersProfile_ListsTheTryoutsStillToCome_AndSaysWhichTheyAreIn()
    {
        await Session("No day yet", "Kestrel");   // no day on the Scheduler: not something to invite anyone to
        var soon = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var later = DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd");
        var second = (await Rpc("tryout.createSession", new { tierId = Elite, name = "Later tryout", date = later, start = "20:00", end = "22:00" })).GetProperty("sessionId").GetInt64();
        var first = (await Rpc("tryout.createSession", new { tierId = Elite, name = "Sooner tryout", date = soon, start = "19:30", end = "21:00" })).GetProperty("sessionId").GetInt64();
        var gone = (await Rpc("tryout.createSession", new { tierId = Elite, name = "Past tryout", date = soon, start = "19:00", end = "21:00" })).GetProperty("sessionId").GetInt64();
        using (var db = Db())
            db.Execute("UPDATE server_schedule_events SET first_day = '2026-01-05', last_day = '2026-01-05' WHERE tryout_session_id = @gone;", new { gone });

        async Task<JsonElement> Coming(HttpClient who) => await Json(await who.GetAsync("/api/tryouts/upcoming?rscId=R1&name=Kestrel"));
        var list = (await Coming(_gm)).GetProperty("sessions").EnumerateArray().ToArray();
        Assert.Equal(new[] { first, second }, list.Select(s => s.GetProperty("sessionId").GetInt64()));   // soonest first; no undated, no past
        Assert.Equal(soon, list[0].GetProperty("date").GetString());
        Assert.Equal("19:30", list[0].GetProperty("start").GetString());
        Assert.All(list, s => Assert.False(s.GetProperty("in").GetBoolean()));

        // Invited: added to that session, and the list then says so.
        await Rpc("tryout.addPlayer", new { sessionId = first, name = "Kestrel", rscId = "R1" });
        list = (await Coming(_gm)).GetProperty("sessions").EnumerateArray().ToArray();
        Assert.True(list[0].GetProperty("in").GetBoolean());
        Assert.False(list[1].GetProperty("in").GetBoolean());

        // An AGM can; a scout cannot.
        var agm = await Joined(Marlow, "agm");
        Assert.Equal(HttpStatusCode.OK, (await agm.GetAsync("/api/tryouts/upcoming?rscId=R1&name=Kestrel")).StatusCode);
        var scout = await Joined(Dace);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/tryouts/upcoming?rscId=R1&name=Kestrel")).StatusCode);
    }

    [Fact]
    public async Task ASessionWithNoScores_CountsEveryoneOnIt_UnlessItIsOnADayStillToCome()
    {
        var open = await Session("Open tryout");

        // No scores typed in, no day: everyone on it counts.
        await Session("Unscored tryout", "Kestrel");
        Assert.Equal(1, await Tryouts(open, "Kestrel"));

        // On the Scheduler for a day still to come: nobody has been to it yet.
        var later = DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd");
        var coming = (await Rpc("tryout.createSession", new { tierId = Elite, name = "Coming tryout", date = later, start = "20:00", end = "22:00" }))
            .GetProperty("sessionId").GetInt64();
        await Rpc("tryout.addPlayer", new { sessionId = coming, name = "Kestrel", rscId = "R1" });
        await Rpc("tryout.addPlayer", new { sessionId = coming, name = "Wren", rscId = "R2" });
        Assert.Equal(1, await Tryouts(open, "Kestrel"));
        Assert.Equal(0, await Tryouts(open, "Wren"));

        // Once that day has been, it counts like any other with no scores.
        using (var db = Db())
            Assert.Equal(1, db.Execute("UPDATE server_schedule_events SET first_day = '2026-01-05', last_day = '2026-01-05' WHERE tryout_session_id = @coming;", new { coming }));
        Assert.Equal(2, await Tryouts(open, "Kestrel"));
        Assert.Equal(1, await Tryouts(open, "Wren"));
    }

    [Fact]
    public async Task TheCounter_MatchesANameTypedInByHand_AndCountsASessionOnce()
    {
        var open = await Session("Open tryout");
        var other = await Session("Unscored tryout", "Guest 1");
        using (var db = Db())
        {
            // Typed in by hand, in other letters, and there twice: still Kestrel, at one tryout.
            db.Execute("INSERT INTO tryout_participants (session_id, seat, player_name) VALUES (@other, 7, 'KESTREL'), (@other, 8, 'kestrel');", new { other });
        }

        Assert.Equal(1, await Tryouts(open, "Kestrel"));
        Assert.Equal(0, await Tryouts(open, "Wren"));
    }

    [Fact]
    public async Task InvitingSomeoneWhoHasNotPlayed_TakesThemOffTheSession_AndPutsThemFirst()
    {
        var session = await PlayedSession();
        var seat = await Seat(session, "Wren");

        var invited = await Rpc("tryout.inviteNext", new { sessionId = session, seat, invited = true });

        Assert.True(invited.GetProperty("ok").GetBoolean());
        Assert.True(invited.GetProperty("removed").GetBoolean());
        var got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(6, got.GetProperty("participants").GetArrayLength());
        Assert.DoesNotContain(got.GetProperty("participants").EnumerateArray(), p => p.GetProperty("playerName").GetString() == "Wren");
        // The games still to come were dealt again without them.
        Assert.All(got.GetProperty("rotations").EnumerateArray(), game => Assert.DoesNotContain((int)seat, Seats(game)));
        Assert.All(got.GetProperty("bench").EnumerateObject(), round => Assert.DoesNotContain((int)seat, round.Value.EnumerateArray().Select(s => s.GetInt32())));

        var listed = got.GetProperty("longlist").EnumerateArray().ToArray();
        Assert.Equal(["Wren", "Avocet"], listed.Select(Name));
        Assert.True(listed[0].GetProperty("invited").GetBoolean());
        Assert.Equal("Andrew", listed[0].GetProperty("invitedByName").GetString());
        Assert.False(listed[1].GetProperty("invited").GetBoolean());
    }

    [Fact]
    public async Task InvitingSomeoneWhoHasPlayed_KeepsTheirCard_AndOnlyMarksThem()
    {
        var session = await PlayedSession();
        var seat = await Seat(session, "Kestrel");
        var before = (await Rpc("tryout.get", new { sessionId = session })).GetProperty("rotations").GetRawText();

        var invited = await Rpc("tryout.inviteNext", new { sessionId = session, seat, invited = true });

        Assert.True(invited.GetProperty("ok").GetBoolean());
        Assert.False(invited.GetProperty("removed").GetBoolean());
        var got = await Rpc("tryout.get", new { sessionId = session });
        Assert.Equal(7, got.GetProperty("participants").GetArrayLength());
        var card = await Card(session, "Kestrel");
        Assert.True(card.GetProperty("invited").GetBoolean());
        Assert.True(card.GetProperty("hasPlayed").GetBoolean());
        Assert.False(card.GetProperty("leftOut").GetBoolean());
        // Nothing was dealt again, and nobody else is marked.
        Assert.Equal(before, got.GetProperty("rotations").GetRawText());
        Assert.False((await Card(session, "Guest 1")).GetProperty("invited").GetBoolean());

        // In every other session they are first on the list.
        var next = await Session("Next tryout");
        var listed = await Listed(next);
        Assert.Equal("Kestrel", Name(listed[0]));
        Assert.True(listed[0].GetProperty("invited").GetBoolean());

        // Pressed again, the invite is taken back and the card still stays.
        var back = await Rpc("tryout.inviteNext", new { sessionId = session, seat, invited = false });
        Assert.False(back.GetProperty("invited").GetBoolean());
        Assert.False((await Card(session, "Kestrel")).GetProperty("invited").GetBoolean());
        Assert.False(await Invited(next, "Kestrel"));
    }

    [Fact]
    public async Task TheInvited_ComeFirst_NewestInviteAtTheTop_ThenEveryoneElseByName()
    {
        var session = await PlayedSession();
        await Rpc("tryout.inviteNext", new { sessionId = session, seat = await Seat(session, "Guest 4"), invited = true });
        await Rpc("tryout.inviteNext", new { sessionId = session, seat = await Seat(session, "Wren"), invited = true });
        await Rpc("tryout.inviteNext", new { sessionId = session, seat = await Seat(session, "Kestrel"), invited = true });

        var next = await Session("Next tryout");

        Assert.Equal(["Kestrel", "Wren", "Guest 4", "Avocet", "Guest 1", "Guest 2", "Guest 3", "Guest 5"], (await Listed(next)).Select(Name));

        // Invited again, they go back to the top.
        await Rpc("tryout.inviteNext", new { sessionId = session, seat = await Seat(session, "Guest 4"), invited = false });
        await Rpc("tryout.inviteNext", new { sessionId = session, seat = await Seat(session, "Guest 4"), invited = true });
        Assert.Equal(["Guest 4", "Kestrel", "Wren"], (await Listed(next)).Take(3).Select(Name));
    }

    [Fact]
    public async Task TheInviteGoes_WhenTheyAreAddedToASession_UnInvited_OrTakenOffTheLonglist()
    {
        var session = await PlayedSession();
        foreach (var player in new[] { "Wren", "Kestrel", "Guest 1" })
            await Rpc("tryout.inviteNext", new { sessionId = session, seat = await Seat(session, player), invited = true });
        var next = await Session("Next tryout");
        Assert.Equal(["Guest 1", "Kestrel", "Wren"], (await Listed(next)).Take(3).Select(Name));

        // Added to a session: there now, so no longer waiting for the next one.
        await Rpc("tryout.addPlayer", new { sessionId = next, name = "Wren", rscId = "R2" });
        Assert.False((await Card(next, "Wren")).GetProperty("invited").GetBoolean());
        var third = await Session("Third tryout");
        Assert.False(await Invited(third, "Wren"));

        // Un-invited from the list (the only way for someone whose card is gone).
        var cleared = await Rpc("tryout.uninvite", new { name = "Kestrel", rscId = "R1" });
        Assert.True(cleared.GetProperty("cleared").GetBoolean());
        Assert.False(await Invited(third, "Kestrel"));
        Assert.False((await Card(session, "Kestrel")).GetProperty("invited").GetBoolean());

        // Taken off the longlist, and put back on it later: not invited any more.
        var entry = (await Listed(third)).Single(r => Name(r) == "Guest 1");
        Assert.True(entry.GetProperty("invited").GetBoolean());
        await Rpc("longlist.remove", new { entryId = entry.GetProperty("entryId").GetInt64() });
        Assert.DoesNotContain("Guest 1", (await Listed(third)).Select(Name));
        await Rpc("longlist.add", new { playerName = "Guest 1" });
        Assert.False(await Invited(third, "Guest 1"));
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_invites;"));
    }

    [Fact]
    public async Task AnInvite_PutsThemOnTheLonglist_IfTheyWereNotThere()
    {
        var session = await PlayedSession();
        using (var db = Db()) db.Execute("DELETE FROM longlist_entries WHERE player_name = 'Guest 2';");

        var invited = await Rpc("tryout.inviteNext", new { sessionId = session, seat = await Seat(session, "Guest 2"), invited = true });

        Assert.True(invited.GetProperty("addedToLonglist").GetBoolean());
        var next = await Session("Next tryout");
        Assert.Equal("Guest 2", Name((await Listed(next))[0]));

        // Already there, a second card is not made for them.
        var again = await Rpc("tryout.inviteNext", new { sessionId = session, seat = await Seat(session, "Kestrel"), invited = true });
        Assert.False(again.GetProperty("addedToLonglist").GetBoolean());
        using var check = Db();
        Assert.Equal(1, check.ExecuteScalar<long>("SELECT COUNT(*) FROM longlist_entries WHERE rsc_id = 'R1' OR lower(player_name) = 'kestrel';"));
    }

    [Fact]
    public async Task ADndPlayer_IsNotInvited()
    {
        var session = await PlayedSession();
        var seat = await Seat(session, "Wren");
        await Rpc("tryout.setVerdict", new { sessionId = session, seat, verdict = "dnd", reason = "No-show twice" });

        var refused = await Rpc("tryout.inviteNext", new { sessionId = session, seat, invited = true });

        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal("on the DND list", refused.GetProperty("reason").GetString());
        // Still on the session, and not invited.
        Assert.False((await Card(session, "Wren")).GetProperty("invited").GetBoolean());
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_invites;"));
    }

    [Fact]
    public async Task SomeoneNoLongerInTheSession_CannotBeInvitedFromAnOldCard()
    {
        var session = await PlayedSession();
        var seat = await Seat(session, "Wren");
        await Rpc("tryout.removePlayer", new { sessionId = session, seat });

        Assert.Equal(HttpStatusCode.BadRequest, (await Ask(_gm, "tryout.inviteNext", new { sessionId = session, seat, invited = true })).StatusCode);
    }

    [Fact]
    public async Task ACardFromBeforeItsSeatWasGivenToSomeoneElse_InvitesNobody()
    {
        var session = await PlayedSession();
        var seat = await Seat(session, "Wren");
        // Another device takes Wren off and adds Avocet, who is given the same seat number.
        await Rpc("tryout.removePlayer", new { sessionId = session, seat });
        await Rpc("tryout.addPlayer", new { sessionId = session, name = "Avocet", rscId = "R3" });
        Assert.Equal(seat, await Seat(session, "Avocet"));

        // Wren's old card is pressed: it says who it is of, and that is not who sits there now.
        var stale = await Ask(_gm, "tryout.inviteNext", new { sessionId = session, seat, invited = true, name = "Wren", rscId = "R2" });
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Contains("no longer in this tryout", (await Json(stale)).GetProperty("error").GetString());
        var byName = await Ask(_gm, "tryout.inviteNext", new { sessionId = session, seat, invited = true, name = "Wren" });
        Assert.Equal(HttpStatusCode.BadRequest, byName.StatusCode);

        Assert.False((await Card(session, "Avocet")).GetProperty("invited").GetBoolean());
        using (var db = Db())
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_invites;"));

        // Avocet's own card still invites Avocet.
        var own = await Rpc("tryout.inviteNext", new { sessionId = session, seat, invited = true, name = "avocet", rscId = "R3" });
        Assert.True(own.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task NobodyIsSeatedTwiceInOneTryout()
    {
        var session = await Session("Elite tryout", "Kestrel", "Guest 1");

        async Task Refused(object args)
        {
            var reply = await Ask(_gm, "tryout.addPlayer", args);
            Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
            Assert.Contains("is already in this tryout", (await Json(reply)).GetProperty("error").GetString());
        }
        // By the longlist's row (its RSC ID), by the name typed, and a guest typed again.
        await Refused(new { sessionId = session, name = "Kestrel", rscId = "R1" });
        await Refused(new { sessionId = session, name = "kestrel" });
        await Refused(new { sessionId = session, name = "GUEST 1" });
        Assert.Equal(2, (await Rpc("tryout.get", new { sessionId = session })).GetProperty("participants").GetArrayLength());

        // Two players in the pool who share a name are two people.
        using (var db = Db())
            db.Execute("INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, current_mmr, contract_status, synced_at) VALUES ('R9', 'Wren', @Elite, 1300, 1300, 'Free Agent', 'now');", new { Elite });
        await Rpc("tryout.addPlayer", new { sessionId = session, name = "Wren", rscId = "R2" });
        await Rpc("tryout.addPlayer", new { sessionId = session, name = "Wren", rscId = "R9" });
        await Refused(new { sessionId = session, name = "Wren", rscId = "R9" });
        Assert.Equal(4, (await Rpc("tryout.get", new { sessionId = session })).GetProperty("participants").GetArrayLength());

        // The same person can be at another tryout, and comes back once taken off this one.
        var other = await Session("Another tryout", "Kestrel");
        Assert.Single((await Rpc("tryout.get", new { sessionId = other })).GetProperty("participants").EnumerateArray());
        await Rpc("tryout.removePlayer", new { sessionId = session, seat = await Seat(session, "Kestrel") });
        await Rpc("tryout.addPlayer", new { sessionId = session, name = "Kestrel", rscId = "R1" });
    }

    [Fact]
    public async Task ANameTypedWithAccents_IsOnePlayerHoweverItsLettersAreCased()
    {
        var first = await Session("First tryout", "ÉRIC TEST");
        var second = await Session("Second tryout", "éric test");

        // Invited from the first tryout's card (and taken off it: they had not played).
        var invited = await Rpc("tryout.inviteNext", new { sessionId = first, seat = await Seat(first, "ÉRIC TEST"), invited = true });
        Assert.True(invited.GetProperty("removed").GetBoolean());
        // The same person's card at the second tryout says so...
        Assert.True((await Card(second, "éric test")).GetProperty("invited").GetBoolean());

        // ...and takes the invite back, however that card spells them.
        var seat = await Seat(second, "éric test");
        using (var db = Db())
            db.Execute("UPDATE tryout_participants SET player_name = 'Éric Test' WHERE session_id = @second;", new { second });
        var again = await Ask(_gm, "tryout.inviteNext", new { sessionId = second, seat, invited = false });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        using (var db = Db())
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_invites;"));

        // Invited twice under two spellings is one invite, never an error, and it goes when
        // they are added to a session under a third.
        using (var db = Db())
            TryoutInvites.Add(db, Franchise, null, "ÉRIC TEST", first, "111", "Andrew");
        using (var db = Db())
        {
            TryoutInvites.Add(db, Franchise, null, "éric test", second, "111", "Andrew");
            Assert.Equal(1, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_invites;"));
            Assert.True(TryoutInvites.OnLonglist(db, Franchise, null, "ÉRIC test"));
        }
        await Rpc("tryout.addPlayer", new { sessionId = first, name = "Éric TEST" });
        using (var db = Db())
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_tryout_invites;"));
    }

    [Fact]
    public async Task AScout_CanDoNoneOfIt_AndIsSentNoneOfIt_ButAnAgmCanInvite()
    {
        var session = await PlayedSession();
        var seat = await Seat(session, "Kestrel");
        var dace = await Joined(Dace, tiers: Elite);
        await Take(dace, "R1");

        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(dace, "tryout.inviteNext", new { sessionId = session, seat, invited = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(dace, "tryout.uninvite", new { name = "Kestrel", rscId = "R1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(dace, "tryout.get", new { sessionId = session })).StatusCode);

        var marlow = await Joined(Marlow, role: "agm");
        var invited = await Rpc(marlow, "tryout.inviteNext", new { sessionId = session, seat, invited = true });
        Assert.True(invited.GetProperty("ok").GetBoolean());
        Assert.Equal("Marlow", (await Listed(await Session("Next tryout")))[0].GetProperty("invitedByName").GetString());

        // The scout's page holds the player, and nothing about the invite or the tryouts.
        var page = await dace.GetStringAsync("/api/scout");
        Assert.Contains("Kestrel", page);
        Assert.DoesNotContain("invit", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tryout", page, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
