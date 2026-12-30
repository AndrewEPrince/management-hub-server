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
/// The elevated scout, through the real server: a scout the GM lets into the hub, for the tiers
/// they are given and the tabs the GM has left on. Most of this is about what one must NOT be
/// able to reach: the role is let into nothing that is not opened for it by name.
/// </summary>
[Collection("server")]
public sealed class ElevatedScoutTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");
    private static readonly DiscordUser Ines = new("444", "Ines");

    private const long Elite = 3, Veteran = 4, Amateur = 9;   // the hub's own tier ids
    private const string Franchise = "The Shrine";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_elevated_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;
    private readonly long _kestrel;

    public ElevatedScoutTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services =>
            {
                services.AddSingleton<IDiscord>(_discord);
                services.AddSingleton<IReleaseNotes>(new StubNotes());
            }));

        // The first person to sign in owns the server. Their franchise plays in two tiers.
        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();

        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', @Franchise);", new { Franchise });
        db.Execute("INSERT INTO franchises (franchise_id, franchise_name) VALUES (1, @Franchise), (2, 'Krakens');", new { Franchise });
        db.Execute("INSERT INTO teams (franchise_id, tier_id, name) VALUES (1, @Elite, 'Kirin'), (1, @Veteran, 'Kitsune'), (2, @Amateur, 'Squid');",
            new { Elite, Veteran, Amateur });
        db.Execute(
            """
            INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, current_mmr, contract_status, synced_at) VALUES
                ('R1', 'Kestrel', @Elite,   1512, 1512, 'Free Agent', 'now'),
                ('R2', 'Wren',    @Veteran, 1480, 1480, 'Free Agent', 'now');
            """, new { Elite, Veteran });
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

    /// <summary>Someone who has joined and been accepted, then given a role and tiers by the GM.</summary>
    private async Task<HttpClient> Joined(DiscordUser user, string? role = null, params long[] tiers)
    {
        var browser = Browser();
        var link = (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString();
        await SignIn(browser, user, link);
        await _gm.PostAsync($"/api/team/members/{user.Id}/accept", null);
        if (role is not null)
            Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/role", new { role })).StatusCode);
        foreach (var tier in tiers)
            await _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/tiers", new { tierId = tier, on = true });
        return browser;
    }

    /// <summary>The GM switches elevated scouts on (or off) in Settings, with these tabs changed.</summary>
    private async Task<JsonElement> Switch(bool enabled, object? tabs = null)
    {
        var reply = await _gm.PostAsJsonAsync("/api/elevated-scouts", new { enabled, tabs });
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return await Json(reply);
    }

    /// <summary>An elevated scout, with the role switched on first.</summary>
    private async Task<HttpClient> Elevated(DiscordUser user, params long[] tiers)
    {
        await Switch(true);
        return await Joined(user, "elevated", tiers);
    }

    private static Task<HttpResponseMessage> Ask(HttpClient browser, string method, object? args = null)
        => browser.PostAsJsonAsync("/api/rpc", new { method, @params = args ?? new { } });

    private static async Task<JsonElement> Rpc(HttpClient browser, string method, object? args = null)
    {
        var reply = await Ask(browser, method, args);
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        return (await Json(reply)).GetProperty("result");
    }

    private static async Task<JsonElement> Me(HttpClient browser) => await Json(await browser.GetAsync("/api/me"));

    private static async Task<string?> RoleOf(HttpClient browser) => (await Me(browser)).GetProperty("role").GetString();

    private async Task<string?> RoleOnTeamPage(DiscordUser user)
        => (await Json(await _gm.GetAsync("/api/team"))).GetProperty("members").EnumerateArray()
            .Single(m => m.GetProperty("id").GetString() == user.Id).GetProperty("role").GetString();

    private static string[] Names(JsonElement obj) => obj.EnumerateObject().Select(p => p.Name).ToArray();

    // ---- the role, and its switch ----

    [Fact]
    public async Task Nobody_can_be_made_an_elevated_scout_while_the_role_is_switched_off()
    {
        await Joined(Marlow);

        var refused = await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "elevated" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("switched off", (await Json(refused)).GetProperty("error").GetString());
        Assert.Equal("scout", await RoleOnTeamPage(Marlow));

        // A role that does not exist is still told what the roles are, as before.
        var nonsense = await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "owner" });
        Assert.Equal("A member can be made an AGM or a scout.", (await Json(nonsense)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_scout_made_elevated_is_one_on_the_team_page_and_to_themselves_and_keeps_their_tiers()
    {
        await Switch(true);
        var marlow = await Joined(Marlow, null, Elite);

        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "elevated" })).StatusCode);

        Assert.Equal("elevated", await RoleOnTeamPage(Marlow));
        Assert.Equal("elevated", await RoleOf(marlow));
        using (var db = Db())
        {
            // Stored as a scout with a mark, so anything that reads the column alone sees a scout.
            var row = db.QuerySingle<(string Role, long Elevated)>("SELECT role, elevated FROM server_members WHERE discord_id = @Id;", new { Marlow.Id });
            Assert.Equal(("scout", 1L), row);
        }
        Assert.Equal([Elite], (await Me(marlow)).GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("id").GetInt64()));

        // Back to a scout, and on to an AGM: the mark goes each time, the tiers stay.
        await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "scout" });
        Assert.Equal("scout", await RoleOf(marlow));
        await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "elevated" });
        await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "agm" });
        Assert.Equal("agm", await RoleOf(marlow));
        using (var db = Db())
        {
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT elevated FROM server_members WHERE discord_id = @Id;", new { Marlow.Id }));
            Assert.Equal(Elite, db.ExecuteScalar<long>("SELECT tier_id FROM server_scout_tiers WHERE discord_id = @Id;", new { Marlow.Id }));
        }
    }

    [Fact]
    public async Task Switching_the_role_off_makes_every_elevated_scout_a_plain_scout_and_on_again_brings_them_back()
    {
        var marlow = await Elevated(Marlow, Elite);
        Assert.Equal(HttpStatusCode.OK, (await Ask(marlow, "auth.get")).StatusCode);

        await Switch(false);

        Assert.Equal("scout", await RoleOf(marlow));
        Assert.Equal("scout", await RoleOnTeamPage(Marlow));
        Assert.False((await Me(marlow)).TryGetProperty("tabs", out _));
        // The hub turns them away as it does any scout, sending the page back to the scouts' own.
        var hub = await Ask(marlow, "auth.get");
        Assert.Equal(HttpStatusCode.Forbidden, hub.StatusCode);
        Assert.True((await Json(hub)).GetProperty("home").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await marlow.GetAsync("/api/schedule?from=2026-01-01&to=2026-01-07")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await marlow.GetAsync("/api/scout-criteria")).StatusCode);

        await Switch(true);

        Assert.Equal("elevated", await RoleOf(marlow));
        Assert.Equal([Elite], (await Me(marlow)).GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("id").GetInt64()));
    }

    [Fact]
    public async Task The_team_page_lists_the_GM_then_AGMs_then_elevated_scouts_then_scouts()
    {
        await Switch(true);
        await Joined(Marlow);                  // a scout, who joined first
        await Joined(Dace, "elevated");
        await Joined(Ines, "agm");

        var team = await Json(await _gm.GetAsync("/api/team"));
        Assert.True(team.GetProperty("elevatedScouts").GetBoolean());
        Assert.Equal(["gm", "agm", "elevated", "scout"],
            team.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("role").GetString()));

        await Switch(false);
        team = await Json(await _gm.GetAsync("/api/team"));
        Assert.False(team.GetProperty("elevatedScouts").GetBoolean());
        // Scouts both, so in the order they joined.
        Assert.Equal(["Andrew", "Ines", "Marlow", "Dace"],
            team.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("name").GetString()));
    }

    // ---- Settings: the switch and the tabs ----

    [Fact]
    public async Task Elevated_scouts_start_switched_off_with_every_tab_on()
    {
        var state = await Json(await _gm.GetAsync("/api/elevated-scouts"));

        Assert.False(state.GetProperty("enabled").GetBoolean());
        Assert.Equal(["tryout", "players", "draft", "roster", "scheduler", "longlist"], Names(state.GetProperty("tabs")));
        Assert.All(state.GetProperty("tabs").EnumerateObject(), tab => Assert.True(tab.Value.GetBoolean()));
    }

    [Fact]
    public async Task The_GM_switches_the_role_on_and_tabs_off_and_a_tab_left_unsaid_stays_as_it_was()
    {
        var saved = await Switch(true, new { draft = false, roster = false });
        Assert.True(saved.GetProperty("enabled").GetBoolean());
        Assert.False(saved.GetProperty("tabs").GetProperty("draft").GetBoolean());
        Assert.True(saved.GetProperty("tabs").GetProperty("players").GetBoolean());

        // Only one tab named: the rest are untouched, and so is the switch when it is not named.
        var reply = await _gm.PostAsJsonAsync("/api/elevated-scouts", new { tabs = new { draft = true } });
        var state = await Json(reply);
        Assert.True(state.GetProperty("enabled").GetBoolean());
        Assert.True(state.GetProperty("tabs").GetProperty("draft").GetBoolean());
        Assert.False(state.GetProperty("tabs").GetProperty("roster").GetBoolean());

        using (var db = Db())
        {
            Assert.Equal("true", SettingsRepository.Get(db, "elevated_scouts"));
            Assert.Equal("tryout,players,draft,scheduler,longlist", SettingsRepository.Get(db, "elevated_tabs"));
        }

        // Every tab off is kept as none, not read back as "never set".
        var none = await Switch(true, new { tryout = false, players = false, draft = false, roster = false, scheduler = false, longlist = false });
        Assert.All(none.GetProperty("tabs").EnumerateObject(), tab => Assert.False(tab.Value.GetBoolean()));
    }

    [Fact]
    public async Task A_tab_that_is_not_one_of_the_six_is_refused_and_nothing_is_saved()
    {
        var reply = await _gm.PostAsJsonAsync("/api/elevated-scouts", new { enabled = true, tabs = new { settings = true } });

        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.False((await Json(await _gm.GetAsync("/api/elevated-scouts"))).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Only_the_GM_reads_or_changes_the_elevated_scout_settings()
    {
        var elevated = await Elevated(Marlow, Elite);
        var agm = await Joined(Dace, "agm");
        var scout = await Joined(Ines);
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "agm" });

        foreach (var browser in new[] { elevated, agm, scout, _gm, Browser() })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/elevated-scouts")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsJsonAsync("/api/elevated-scouts", new { enabled = false })).StatusCode);
        }
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "" });
        Assert.True((await Json(await _gm.GetAsync("/api/elevated-scouts"))).GetProperty("enabled").GetBoolean());
    }

    // ---- /api/me ----

    [Fact]
    public async Task An_elevated_scout_is_told_their_role_the_tabs_that_are_on_and_the_tiers_they_hold()
    {
        var marlow = await Elevated(Marlow, Veteran, Elite);
        await Switch(true, new { draft = false });

        var me = await Me(marlow);

        Assert.Equal("elevated", me.GetProperty("role").GetString());
        Assert.Equal(["tryout", "players", "roster", "scheduler", "longlist"], me.GetProperty("tabs").EnumerateArray().Select(t => t.GetString()));
        // Highest tier first, by name: the page shows them.
        Assert.Equal(["Elite", "Veteran"], me.GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.Equal(JsonValueKind.Null, me.GetProperty("canScout").ValueKind);
        Assert.False(me.GetProperty("canViewAs").GetBoolean());
        Assert.False(me.TryGetProperty("elevatedScouts", out _));
    }

    [Fact]
    public async Task An_elevated_scout_with_no_tiers_holds_none()
    {
        var marlow = await Elevated(Marlow);

        Assert.Empty((await Me(marlow)).GetProperty("tiers").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, (await Rpc(marlow, "ui.getSelectedTier")).GetProperty("tierId").ValueKind);
    }

    [Fact]
    public async Task Nobody_else_is_sent_tabs_or_tiers_and_only_the_GM_is_told_the_role_is_on()
    {
        await Switch(true);
        var agm = await Joined(Marlow, "agm", Elite);
        var scout = await Joined(Dace, null, Elite);

        foreach (var browser in new[] { _gm, agm, scout })
        {
            var me = await Me(browser);
            Assert.False(me.TryGetProperty("tabs", out _));
            Assert.False(me.TryGetProperty("tiers", out _));
        }
        Assert.True((await Me(_gm)).GetProperty("elevatedScouts").GetBoolean());
        Assert.False((await Me(agm)).TryGetProperty("elevatedScouts", out _));
        Assert.True((await Me(scout)).GetProperty("canScout").GetBoolean());
    }

    /// <summary>
    /// The role adds nothing to what anyone but the GM is told about themselves. A plain scout's
    /// reply is, to the letter, what it was before the role existed (v0.1.4): the same seven
    /// names in the same order, with the role switched on or off.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plain_scout_is_told_about_themselves_exactly_what_they_were_before_the_role_existed(bool roleOn)
    {
        await Switch(roleOn);
        var scout = await Joined(Dace, null, Elite);
        var agm = await Joined(Ines, "agm");

        Assert.Equal(
            """{"name":"Dace","role":"scout","status":"active","viewingAs":null,"canViewAs":false,"franchise":"The Shrine","canScout":true}""",
            await scout.GetStringAsync("/api/me"));
        Assert.Equal(
            """{"name":"Ines","role":"agm","status":"active","viewingAs":null,"canViewAs":false,"franchise":"The Shrine","canScout":null}""",
            await agm.GetStringAsync("/api/me"));
        // The GM's own pages are the ones that ask whether the role is there to offer.
        Assert.Equal(roleOn, (await Me(_gm)).GetProperty("elevatedScouts").GetBoolean());
        // And still when the GM is looking as someone else: the "View as" bar offers the role.
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "agm" });
        Assert.Equal(roleOn, (await Me(_gm)).GetProperty("elevatedScouts").GetBoolean());
    }

    // ---- view as ----

    [Fact]
    public async Task The_GM_can_look_as_an_elevated_scout_only_while_the_role_is_on_and_then_holds_every_franchise_tier()
    {
        var off = await _gm.PostAsJsonAsync("/api/view-as", new { role = "elevated" });
        Assert.Equal(HttpStatusCode.BadRequest, off.StatusCode);
        Assert.Equal("Choose AGM or scout.", (await Json(off)).GetProperty("error").GetString());

        await Switch(true);
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/view-as", new { role = "elevated" })).StatusCode);

        var me = await Me(_gm);
        Assert.Equal("elevated", me.GetProperty("role").GetString());
        Assert.Equal("elevated", me.GetProperty("viewingAs").GetString());
        Assert.Equal([Elite, Veteran], me.GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("id").GetInt64()));
        // Held to what an elevated scout is held to, by the same checks.
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.GetAsync("/api/team")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(_gm, "trade.franchises")).StatusCode);
        Assert.Equal(["Elite", "Veteran"], Named((await Rpc(_gm, "roster.get")).GetProperty("view").GetProperty("tiers"), "tier"));
        // In season with MMR, as an elevated scout is; none while the Off season box is checked.
        Assert.NotEmpty(MmrSaid(await Rpc(_gm, "players.table")));
        Assert.False((await Me(_gm)).GetProperty("hidesMmr").GetBoolean());
        Season(off: true);
        Assert.Equal(2, (await Rpc(_gm, "players.table")).GetProperty("rows").GetArrayLength());
        Assert.Empty(MmrSaid(await Rpc(_gm, "players.table")));
        Assert.True((await Me(_gm)).GetProperty("hidesMmr").GetBoolean());
        Season(off: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.GetAsync("/api/elevated-scouts")).StatusCode);

        // ...and can always switch back.
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "" });
        Assert.Equal("gm", await RoleOf(_gm));
    }

    [Fact]
    public async Task A_GM_looking_as_an_elevated_scout_is_the_GM_again_once_the_role_is_switched_off()
    {
        await Switch(true);
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "elevated" });
        using (var db = Db()) SettingsRepository.Set(db, "elevated_scouts", "false");

        var me = await Me(_gm);
        Assert.Equal("gm", me.GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, me.GetProperty("viewingAs").ValueKind);
    }

    // ---- everything that stays closed ----

    /// <summary>Who an endpoint is for.</summary>
    private enum For { Staff, GmOnly }

    private sealed record Door(For Who, HttpMethod Verb, string Path, object? Body = null)
    {
        public override string ToString() => $"{Verb} {Path}";
    }

    /// <summary>Every endpoint that is for the GM and AGMs, or the GM alone, and is not opened
    /// for an elevated scout.</summary>
    private Door[] ClosedDoors() =>
    [
        new(For.Staff, HttpMethod.Get, "/api/team"),
        new(For.Staff, HttpMethod.Post, $"/api/team/members/{Ines.Id}/tiers", new { tierId = Veteran, on = true }),
        new(For.Staff, HttpMethod.Post, "/api/sync/run"),
        new(For.Staff, HttpMethod.Get, "/api/roster/notes"),
        new(For.Staff, HttpMethod.Get, "/api/roster/contracts"),
        new(For.Staff, HttpMethod.Post, "/api/roster/note", new { rscId = "R1", note = "A thought." }),
        new(For.Staff, HttpMethod.Get, "/api/board/rounds"),
        new(For.Staff, HttpMethod.Get, "/api/whatsnew"),
        new(For.Staff, HttpMethod.Get, "/api/whatsnew/notes"),
        new(For.Staff, HttpMethod.Post, "/api/whatsnew/seen"),
        new(For.Staff, HttpMethod.Post, "/api/note-locks/hold", new { key = "roster:R1" }),

        new(For.GmOnly, HttpMethod.Get, "/api/elevated-scouts"),
        new(For.GmOnly, HttpMethod.Get, "/api/updates"),
        new(For.GmOnly, HttpMethod.Post, "/api/updates/automatic", new { on = false }),
        new(For.GmOnly, HttpMethod.Post, "/api/team/address", new { address = "" }),
        new(For.GmOnly, HttpMethod.Post, "/api/team/invites"),
        new(For.GmOnly, HttpMethod.Post, "/api/team/invites/delete", new { code = "NOPE-NOPE" }),
        new(For.GmOnly, HttpMethod.Post, "/api/team/members/999/accept"),
        new(For.GmOnly, HttpMethod.Post, "/api/team/members/999/remove"),
        new(For.GmOnly, HttpMethod.Post, "/api/team/members/999/role", new { role = "agm" }),
        new(For.GmOnly, HttpMethod.Post, "/api/scout-criteria", new { label = "Speed" }),
        new(For.GmOnly, HttpMethod.Post, "/api/scout-criteria/order", new { keys = Array.Empty<string>() }),
        new(For.GmOnly, HttpMethod.Post, "/api/scout-criteria/nothing/archive"),
        new(For.GmOnly, HttpMethod.Post, "/api/branding/remove"),
        new(For.GmOnly, HttpMethod.Post, "/api/backdrop/picture/remove"),
        new(For.GmOnly, HttpMethod.Post, "/api/setup/franchise", new { name = "" }),
    ];

    /// <summary>The endpoints for the GM and AGMs that are opened for an elevated scout, each by
    /// a tab the GM can switch off and for the tiers they hold. Still closed to a scout.</summary>
    private Door[] OpenedDoors() =>
    [
        new(For.Staff, HttpMethod.Post, "/api/schedule", new { kind = "scrim", title = "Scrim", date = "2030-01-05", start = "20:00", end = "21:00" }),
        new(For.Staff, HttpMethod.Post, "/api/schedule/999/delete"),
        new(For.Staff, HttpMethod.Post, "/api/schedule/999/restore"),
        new(For.Staff, HttpMethod.Post, "/api/schedule/tryout-time", new { sessionId = 999, date = "2030-01-05", start = "20:00", end = "21:00" }),
        new(For.Staff, HttpMethod.Get, "/api/dnd"),
        new(For.Staff, HttpMethod.Post, "/api/dnd", new { rscId = "R2", name = "Wren", reason = "No." }),
        new(For.Staff, HttpMethod.Post, "/api/dnd/999/reason", new { reason = "Still no." }),
        new(For.Staff, HttpMethod.Post, "/api/dnd/999/remove"),
        new(For.Staff, HttpMethod.Post, "/api/dnd/999/restore"),
        new(For.Staff, HttpMethod.Get, "/api/longlist/left-out"),
        new(For.Staff, HttpMethod.Get, $"/api/longlist/{_kestrel}/scouts"),
        new(For.Staff, HttpMethod.Post, $"/api/longlist/{_kestrel}/scouts/nobody/leave-out", new { reason = "Too kind." }),
        new(For.Staff, HttpMethod.Post, $"/api/longlist/{_kestrel}/scouts/nobody/reason", new { reason = "Too kind." }),
        new(For.Staff, HttpMethod.Post, $"/api/longlist/{_kestrel}/scouts/nobody/count-again"),
        new(For.Staff, HttpMethod.Get, "/api/tryouts/upcoming?rscId=R1&name=Kestrel"),
        new(For.Staff, HttpMethod.Get, $"/api/longlist/{_kestrel}/assign"),
        new(For.Staff, HttpMethod.Post, $"/api/longlist/{_kestrel}/assign/nobody", new { on = true }),
        new(For.Staff, HttpMethod.Get, "/api/tracker-links/R1"),
        new(For.Staff, HttpMethod.Post, "/api/tracker-link", new { rscId = "R1", url = "" }),
        new(For.Staff, HttpMethod.Get, "/api/note-locks"),
    ];

    private static async Task<HttpResponseMessage> Knock(HttpClient browser, Door door)
        => door.Verb == HttpMethod.Get ? await browser.GetAsync(door.Path)
            : await browser.PostAsJsonAsync(door.Path, door.Body ?? new { });

    [Fact]
    public async Task Every_endpoint_for_the_GM_and_AGMs_or_the_GM_alone_turns_an_elevated_scout_away()
    {
        var marlow = await Elevated(Marlow, Elite, Veteran);
        await Joined(Ines);

        var letIn = new List<string>();
        foreach (var door in ClosedDoors())
        {
            var reply = await Knock(marlow, door);
            if (reply.StatusCode != HttpStatusCode.Forbidden) letIn.Add($"{door}: {(int)reply.StatusCode}");
        }

        Assert.Empty(letIn);
        // Nothing was written on the way to being refused.
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_scout_tiers WHERE discord_id = @Id;", new { Ines.Id }));
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_dnd;"));
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_schedule_events;"));
    }

    [Fact]
    public async Task The_same_endpoints_still_let_the_GM_and_AGMs_in_and_still_turn_a_scout_away()
    {
        await Switch(true);
        var agm = await Joined(Marlow, "agm");
        var scout = await Joined(Dace, null, Elite);
        await Joined(Ines);

        var wrong = new List<string>();
        foreach (var door in ClosedDoors().Concat(OpenedDoors()))
        {
            var asScout = (await Knock(scout, door)).StatusCode;
            if (asScout != HttpStatusCode.Forbidden) wrong.Add($"scout {door}: {(int)asScout}");

            var asAgm = (await Knock(agm, door)).StatusCode;
            if (asAgm == HttpStatusCode.Forbidden != (door.Who == For.GmOnly)) wrong.Add($"AGM {door}: {(int)asAgm}");
        }
        // The GM last: some of these change the server the others are then asked about.
        foreach (var door in ClosedDoors().Concat(OpenedDoors()))
        {
            var asGm = (await Knock(_gm, door)).StatusCode;
            if (asGm is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) wrong.Add($"GM {door}: {(int)asGm}");
        }

        Assert.Empty(wrong);
    }

    [Fact]
    public async Task An_elevated_scout_cannot_give_themselves_or_anyone_a_tier()
    {
        var marlow = await Elevated(Marlow, Elite);
        await Joined(Dace);

        var own = await marlow.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/tiers", new { tierId = Veteran, on = true });
        var other = await marlow.PostAsJsonAsync($"/api/team/members/{Dace.Id}/tiers", new { tierId = Elite, on = true });
        var dropped = await marlow.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/tiers", new { tierId = Elite, on = false });

        Assert.All(new[] { own, other, dropped }, reply => Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode));
        Assert.Equal([Elite], (await Me(marlow)).GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("id").GetInt64()));
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_scout_tiers WHERE discord_id = @Id;", new { Dace.Id }));

        // The GM and an AGM both still can, for a scout and for an elevated scout.
        var agm = await Joined(Ines, "agm");
        Assert.Equal(HttpStatusCode.OK, (await agm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/tiers", new { tierId = Veteran, on = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync($"/api/team/members/{Dace.Id}/tiers", new { tierId = Elite, on = true })).StatusCode);
        Assert.Equal(2, (await Me(marlow)).GetProperty("tiers").GetArrayLength());
    }

    // ---- the little that is open ----

    [Fact]
    public async Task An_elevated_scout_reads_the_scheduler_only_while_that_tab_is_on()
    {
        var marlow = await Elevated(Marlow, Elite);
        const string week = "/api/schedule?from=2026-01-01&to=2026-01-07";

        var open = await marlow.GetAsync(week);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        // Everything, every tier's: the Scheduler is not cut down to their tiers.
        Assert.Equal(2, (await Json(open)).GetProperty("tiers").GetArrayLength());

        await Switch(true, new { scheduler = false });
        var closed = await marlow.GetAsync(week);
        Assert.Equal(HttpStatusCode.Forbidden, closed.StatusCode);
        Assert.False((await Json(closed)).TryGetProperty("home", out _));
    }

    [Fact]
    public async Task An_elevated_scout_reads_the_scouting_criteria_keeps_their_own_preferences_and_is_sent_no_expiring_contracts()
    {
        var marlow = await Elevated(Marlow, Elite);

        // The criteria in use, to rate on: their keys, names and order, and the list's version.
        // None of what Settings > Scouting shows the GM beside them: how many ratings and
        // scouts each has (across every tier), the removed ones, who removed them, the limits.
        await Rpc(_gm, "longlist.setRating", new { entryId = _kestrel, category = "possession", value = 7 });
        var removed = Named((await Json(await _gm.GetAsync("/api/scout-criteria"))).GetProperty("criteria"), "key").First(key => key != "possession");
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync($"/api/scout-criteria/{removed}/archive", null)).StatusCode);
        var gms = await Json(await _gm.GetAsync("/api/scout-criteria"));
        Assert.Contains(gms.GetProperty("criteria").EnumerateArray(), c => c.GetProperty("ratings").GetInt64() > 0);
        Assert.Equal(1, gms.GetProperty("removed").GetArrayLength());

        var read = await marlow.GetAsync("/api/scout-criteria");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var theirs = await Json(read);
        Assert.Equal(["criteria", "rev"], Names(theirs));
        Assert.All(theirs.GetProperty("criteria").EnumerateArray(), c => Assert.Equal(["key", "label", "short"], Names(c)));
        Assert.Equal(Named(gms.GetProperty("criteria"), "key"), Named(theirs.GetProperty("criteria"), "key"));
        Assert.Equal(gms.GetProperty("rev").GetRawText(), theirs.GetProperty("rev").GetRawText());
        Assert.DoesNotContain(removed, Named(theirs.GetProperty("criteria"), "key"));
        Assert.DoesNotContain("Andrew", theirs.GetRawText());   // who removed it

        Assert.Equal(HttpStatusCode.OK, (await marlow.PostAsJsonAsync("/api/prefs/scheduler", new { view = "week" })).StatusCode);
        Assert.Equal("week", (await Json(await marlow.GetAsync("/api/prefs/scheduler"))).GetProperty("value").GetProperty("view").GetString());
        // What their tryout cards show is theirs to choose too.
        Assert.Equal(HttpStatusCode.OK, (await marlow.PostAsJsonAsync("/api/prefs/tryout-cards", new { points = true, games = true })).StatusCode);
        Assert.True((await Json(await marlow.GetAsync("/api/prefs/tryout-cards"))).GetProperty("value").GetProperty("games").GetBoolean());

        var expiring = await Json(await marlow.GetAsync("/api/expiring-contracts"));
        Assert.False(expiring.GetProperty("offSeason").GetBoolean());
        Assert.Empty(expiring.GetProperty("players").EnumerateArray());
    }

    [Fact]
    public async Task An_elevated_scout_is_told_a_sync_is_running_and_never_what_one_said()
    {
        var marlow = await Elevated(Marlow, Elite);

        var status = await Json(await marlow.GetAsync("/api/sync/status"));
        Assert.Equal(JsonValueKind.Null, status.GetProperty("label").ValueKind);
        Assert.Empty(status.GetProperty("warnings").EnumerateArray());
        Assert.Empty(status.GetProperty("errors").EnumerateArray());

        Assert.Equal(["running", "lastSyncUtc"], Names(await Rpc(marlow, "sync.state")));
        // The GM's own is as it was.
        Assert.Contains("automatic", Names(await Rpc(_gm, "sync.state")));
    }

    // ---- the hub's requests ----

    [Fact]
    public async Task The_hub_answers_an_elevated_scout_what_its_page_needs_to_open()
    {
        var marlow = await Elevated(Marlow, Elite);

        Assert.Equal("pong", (await Rpc(marlow, "ping")).GetProperty("reply").GetString());
        Assert.Equal("Marlow", (await Rpc(marlow, "auth.get")).GetProperty("name").GetString());
        Assert.False((await Rpc(marlow, "updates.check")).GetProperty("available").GetBoolean());
        // Which season it is, and none of the standings the Season page reads from the same request.
        Assert.Equal(["currentSeason"], Names(await Rpc(marlow, "season.get")));

        Assert.False((await Rpc(marlow, "auth.logout")).GetProperty("loggedIn").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await marlow.GetAsync("/api/me")).StatusCode);
    }

    [Theory]
    [InlineData("invites.save")]
    [InlineData("invites.reset")]
    [InlineData("invites.poll")]
    [InlineData("invites.pullBoard")]
    [InlineData("board.get")]
    [InlineData("trade.players")]
    [InlineData("trade.franchises")]
    [InlineData("board.options")]
    [InlineData("season.schedule")]
    [InlineData("settings.get")]
    [InlineData("settings.getSheets")]
    [InlineData("settings.getFlags")]
    [InlineData("settings.setFranchise")]
    [InlineData("settings.setTierMakerOutdated")]
    [InlineData("franchises.list")]
    [InlineData("sync.run")]
    [InlineData("sync.setAutomatic")]
    [InlineData("updates.apply")]
    [InlineData("auth.login")]
    [InlineData("no.such.thing")]
    [InlineData("")]
    public async Task The_hub_refuses_an_elevated_scout_everything_else_without_sending_the_page_home(string method)
    {
        var marlow = await Elevated(Marlow, Elite, Veteran);

        var reply = await Ask(marlow, method, new { tierId = Elite, rscId = "R1", entryId = _kestrel, query = "Kes", name = Franchise, value = true });

        Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
        var body = await Json(reply);
        // "home" sends the page to the front door, which sends an elevated scout straight back.
        Assert.False(body.TryGetProperty("home", out _));
        // The same words for a request the hub knows and one it does not.
        Assert.Equal("That is not open to elevated scouts.", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_hub_still_answers_the_GM_and_an_AGM_and_still_sends_a_scout_home()
    {
        await Switch(true);
        var agm = await Joined(Marlow, "agm");
        var scout = await Joined(Dace, null, Elite);

        foreach (var staff in new[] { _gm, agm })
        {
            Assert.Equal(HttpStatusCode.OK, (await Ask(staff, "roster.get")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Ask(staff, "longlist.get")).StatusCode);
            Assert.Contains("seasons", Names(await Rpc(staff, "season.get")));
        }
        var refused = await Ask(scout, "ping");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.True((await Json(refused)).GetProperty("home").GetBoolean());
    }

    [Fact]
    public async Task The_tier_an_elevated_scout_is_on_is_their_own_and_always_one_they_hold()
    {
        var marlow = await Elevated(Marlow, Veteran);
        var dace = await Joined(Dace, "elevated", Elite, Veteran);
        // The GM is on Elite: the hub remembers one tier for everybody else.
        await Rpc(_gm, "ui.setSelectedTier", new { tierId = Elite });

        // Not the GM's tier, which Marlow does not hold: the highest of their own.
        Assert.Equal(Veteran, (await Rpc(marlow, "ui.getSelectedTier")).GetProperty("tierId").GetInt64());
        Assert.Equal(Elite, (await Rpc(dace, "ui.getSelectedTier")).GetProperty("tierId").GetInt64());

        // A tier they hold is remembered, for them alone.
        await Rpc(dace, "ui.setSelectedTier", new { tierId = Veteran });
        Assert.Equal(Veteran, (await Rpc(dace, "ui.getSelectedTier")).GetProperty("tierId").GetInt64());
        Assert.Equal(Elite, (await Rpc(_gm, "ui.getSelectedTier")).GetProperty("tierId").GetInt64());

        // One they do not hold is refused, and one in another franchise's tier too.
        foreach (var tier in new[] { Elite, Amateur })
        {
            var refused = await Ask(marlow, "ui.setSelectedTier", new { tierId = tier });
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.False((await Json(refused)).TryGetProperty("home", out _));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Ask(marlow, "ui.setSelectedTier", new { tierId = "Elite" })).StatusCode);
        Assert.Equal(Veteran, (await Rpc(marlow, "ui.getSelectedTier")).GetProperty("tierId").GetInt64());

        // A remembered tier that is taken away is forgotten.
        await _gm.PostAsJsonAsync($"/api/team/members/{Dace.Id}/tiers", new { tierId = Veteran, on = false });
        Assert.Equal(Elite, (await Rpc(dace, "ui.getSelectedTier")).GetProperty("tierId").GetInt64());
    }

    // ---- scouts' assignments, and the scouts' own page ----

    private async Task<JsonElement> Picker()
    {
        var reply = await _gm.GetAsync($"/api/longlist/{_kestrel}/assign");
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return await Json(reply);
    }

    private static string[] ScoutsIn(JsonElement picker, string list = "scouts")
        => picker.GetProperty(list).EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task Making_a_scout_elevated_takes_back_the_players_they_were_assigned_and_assign_scout_stops_listing_them()
    {
        await Switch(true);
        await Joined(Marlow, null, Elite);
        await Joined(Dace, null, Elite);
        var picker = await Picker();
        Assert.Equal(["Dace", "Marlow"], ScoutsIn(picker));
        foreach (var scout in picker.GetProperty("scouts").EnumerateArray())
            await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/assign/{scout.GetProperty("key").GetString()}", new { on = true });

        await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "elevated" });

        picker = await Picker();
        Assert.Equal(["Dace"], ScoutsIn(picker));
        // Not left behind as an assignment to someone who is "no longer a scout".
        Assert.Empty(ScoutsIn(picker, "stale"));
        Assert.Equal(["Dace"], picker.GetProperty("assigned").EnumerateArray().Select(n => n.GetString()));
        using (var db = Db())
            Assert.Equal([Dace.Id], db.Query<string>("SELECT discord_id FROM server_scout_players WHERE how = 'assigned';"));

        // Made a scout again, they can be assigned again, with the tier they kept.
        await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/role", new { role = "scout" });
        Assert.Equal(["Dace", "Marlow"], ScoutsIn(await Picker()));
    }

    [Fact]
    public async Task Players_assigned_while_the_role_was_off_are_taken_back_when_it_is_switched_on_again()
    {
        await Elevated(Marlow, Elite);
        await Switch(false);
        // A plain scout for now, so the GM can give them a player.
        var picker = await Picker();
        Assert.Equal(["Marlow"], ScoutsIn(picker));
        await _gm.PostAsJsonAsync($"/api/longlist/{_kestrel}/assign/{picker.GetProperty("scouts")[0].GetProperty("key").GetString()}", new { on = true });

        await Switch(true);

        picker = await Picker();
        Assert.Empty(ScoutsIn(picker));
        Assert.Empty(ScoutsIn(picker, "stale"));
    }

    [Fact]
    public async Task On_the_scouts_own_page_an_elevated_scout_finds_only_players_of_the_tiers_they_hold()
    {
        var marlow = await Elevated(Marlow, Elite);

        async Task<string?[]> Found(HttpClient browser, string q)
            => (await Json(await browser.GetAsync($"/api/scout/search?q={q}"))).GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("name").GetString()).ToArray();

        Assert.Equal(["Kestrel"], await Found(marlow, "Kestrel"));
        Assert.Empty(await Found(marlow, "Wren"));
        Assert.Equal(HttpStatusCode.Forbidden, (await marlow.PostAsJsonAsync("/api/scout/add", new { rscId = "R2" })).StatusCode);

        // With no tiers, nobody.
        await _gm.PostAsJsonAsync($"/api/team/members/{Marlow.Id}/tiers", new { tierId = Elite, on = false });
        Assert.Empty(await Found(marlow, "Kestrel"));
        Assert.False((await Json(await marlow.GetAsync("/api/scout"))).GetProperty("canScout").GetBoolean());
    }

    // ---- which of the hub's requests are theirs: the allow-list ----

    /// <summary>Every request the running server's hub answers to, the server's own included.</summary>
    private IReadOnlyCollection<string> HubRequests()
    {
        var router = _factory.Services.GetRequiredService<HubRouter>().Router;
        Assert.NotNull(router);
        var handlers = router.GetType().GetField("_handlers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(router) as System.Collections.IDictionary;
        Assert.NotNull(handlers);
        return handlers.Keys.Cast<string>().ToList();
    }

    private static readonly IReadOnlySet<string>[] Lists =
        [GMHub.Server.Elevated.ShellMethods, GMHub.Server.Elevated.TabMethods.Keys.ToHashSet(), GMHub.Server.Elevated.NeverMethods];

    /// <summary>The hub's requests are the hub's to add to. One added there is refused to an
    /// elevated scout until somebody decides otherwise, and this is what makes somebody decide.</summary>
    [Fact]
    public void Every_request_the_hub_answers_is_listed_once_as_the_shells_a_tabs_or_never_an_elevated_scouts()
    {
        var known = HubRequests();
        Assert.True(known.Count > 70, $"Only {known.Count} requests were found: is the hub's list being read?");

        var unlisted = known.Where(m => Lists.Count(list => list.Contains(m)) == 0).Order().ToList();
        Assert.True(unlisted.Count == 0, "Not said to be an elevated scout's or not (see Elevated.TabMethods / NeverMethods): " + string.Join(", ", unlisted));

        var twice = known.Where(m => Lists.Count(list => list.Contains(m)) > 1).Order().ToList();
        Assert.True(twice.Count == 0, "In more than one of Elevated's lists: " + string.Join(", ", twice));

        // And nothing is listed that the hub no longer answers: a stale name is a decision about
        // nothing. (What only the desktop app answers is not in the server's hub at all; it is
        // listed as never theirs all the same.)
        Assert.All(HubOnServer.DesktopOnly, m => Assert.Contains(m, GMHub.Server.Elevated.NeverMethods));
        var gone = Lists.SelectMany(list => list).Where(m => !known.Contains(m) && !HubOnServer.DesktopOnly.Contains(m)).Order().ToList();
        Assert.True(gone.Count == 0, "Listed for elevated scouts, and not a request the hub knows: " + string.Join(", ", gone));
    }

    [Fact]
    public void Every_tabs_request_belongs_to_tabs_the_GM_can_switch_and_only_a_tabs_request_can_be_made_ready()
    {
        Assert.All(GMHub.Server.Elevated.TabMethods, m =>
        {
            Assert.NotEmpty(m.Value);
            Assert.All(m.Value, tab => Assert.Contains(tab, GMHub.Server.Elevated.AllTabs));
        });
        // The scheduler is read over its own endpoints, so it has no hub request; every other tab has some.
        Assert.Equal(
            GMHub.Server.Elevated.AllTabs.Where(t => t != "scheduler").Order(),
            GMHub.Server.Elevated.TabMethods.Values.SelectMany(t => t).Distinct().Order());
        Assert.All(GMHub.Server.Elevated.ReadyMethods, m => Assert.Contains(m, GMHub.Server.Elevated.TabMethods.Keys));
    }

    [Theory]
    [InlineData("players", "players.table", "longlist.get")]
    [InlineData("longlist", "longlist.setRating", "players.table")]
    [InlineData("tryout", "tryout.setResult", "longlist.get")]
    [InlineData("draft", "invites.setFlag", "tryout.get")]
    [InlineData("roster", "shortlist.reorder", "draft.board")]
    public async Task A_tab_switched_on_allows_its_own_requests_and_no_other_tabs(string tab, string own, string anothers)
    {
        var allOff = GMHub.Server.Elevated.AllTabs.ToDictionary(t => t, t => t == tab);
        await Switch(true, allOff);
        using var db = Db();

        Assert.True(GMHub.Server.Elevated.Allows(db, own));
        Assert.False(GMHub.Server.Elevated.Allows(db, anothers));
        // Exactly the requests that name this tab, whichever others they name too.
        Assert.Equal(
            GMHub.Server.Elevated.TabMethods.Where(m => m.Value.Contains(tab)).Select(m => m.Key).Order(),
            GMHub.Server.Elevated.TabMethods.Keys.Where(m => GMHub.Server.Elevated.Allows(db, m)).Order());
        // The shell is not a tab: it is answered whichever are on.
        Assert.All(GMHub.Server.Elevated.ShellMethods, m => Assert.True(GMHub.Server.Elevated.Allows(db, m)));
        Assert.All(GMHub.Server.Elevated.NeverMethods, m => Assert.False(GMHub.Server.Elevated.Allows(db, m)));
    }

    [Fact]
    public async Task A_request_two_tabs_make_stays_allowed_until_both_are_off()
    {
        async Task<bool> Allowed(string method, object tabs)
        {
            await Switch(true, tabs);
            using var db = Db();
            return GMHub.Server.Elevated.Allows(db, method);
        }

        // A player's scouting card opens from Players and from the Team Builder.
        Assert.True(await Allowed("scouting.get", new { players = false, roster = true }));
        Assert.True(await Allowed("scouting.get", new { players = true, roster = false }));
        Assert.False(await Allowed("scouting.get", new { players = false, roster = false }));
        // The longlist's "add a player" box searches the way Tryouts does.
        Assert.True(await Allowed("tryout.search", new { tryout = false, longlist = true }));
        Assert.False(await Allowed("tryout.search", new { tryout = false, longlist = false }));
    }

    [Fact]
    public async Task With_every_tab_off_only_the_shell_is_allowed_and_with_the_role_off_nothing_is()
    {
        await Switch(true, GMHub.Server.Elevated.AllTabs.ToDictionary(t => t, _ => false));
        using (var db = Db())
        {
            Assert.All(GMHub.Server.Elevated.TabMethods.Keys, m => Assert.False(GMHub.Server.Elevated.Allows(db, m)));
            Assert.All(GMHub.Server.Elevated.ShellMethods, m => Assert.True(GMHub.Server.Elevated.MayCall(db, m)));
        }

        await Switch(false, GMHub.Server.Elevated.AllTabs.ToDictionary(t => t, _ => true));
        using (var db = Db())
            Assert.All(Lists.SelectMany(list => list).Append("no.such.thing"), m =>
            {
                Assert.False(GMHub.Server.Elevated.Allows(db, m));
                Assert.False(GMHub.Server.Elevated.MayCall(db, m));
            });
    }

    /// <summary>
    /// The hub's own replies carry every tier and every MMR. A tab's request is answered for an
    /// elevated scout only once the server checks and filters it (Elevated.ReadyMethods); until
    /// then it is refused with every tab on, the same way a request they never get is. As each
    /// is made ready it leaves this test by itself.
    /// </summary>
    [Fact]
    public async Task A_tabs_request_that_is_not_ready_to_be_filtered_is_refused_with_every_tab_on()
    {
        var marlow = await Elevated(Marlow, Elite, Veteran);
        var session = (await Rpc(_gm, "tryout.createSession", new { tierId = Elite, name = "Elite tryout" })).GetProperty("sessionId").GetInt64();
        using (var db = Db())
            Assert.All(GMHub.Server.Elevated.TabMethods.Keys, m => Assert.True(GMHub.Server.Elevated.Allows(db, m)));

        foreach (var method in GMHub.Server.Elevated.TabMethods.Keys.Except(GMHub.Server.Elevated.ReadyMethods))
        {
            var reply = await Ask(marlow, method, new
            {
                tierId = Elite, rscId = "R1", entryId = _kestrel, sessionId = session, seat = 1, query = "Kes", name = "Kestrel",
                playerName = "Kestrel", notes = "x", note = "x", category = "mechanics", value = 5, designation = "draft", round = 2,
            });

            Assert.True(reply.StatusCode == HttpStatusCode.Forbidden, $"{method} answered {(int)reply.StatusCode}");
            var body = await Json(reply);
            Assert.False(body.TryGetProperty("home", out _));
            Assert.Equal("That is not open to elevated scouts.", body.GetProperty("error").GetString());
        }

        // Nothing was written on the way to being refused.
        using var after = Db();
        Assert.Equal(1, after.ExecuteScalar<long>("SELECT COUNT(*) FROM longlist_entries;"));
        Assert.Equal(0, after.ExecuteScalar<long>("SELECT COUNT(*) FROM shortlist_entries;"));
        Assert.Equal(1, after.ExecuteScalar<long>("SELECT COUNT(*) FROM tryout_sessions;"));
    }

    [Fact]
    public async Task The_hubs_never_requests_are_refused_whatever_is_switched_on()
    {
        var marlow = await Elevated(Marlow, Elite, Veteran);

        foreach (var method in GMHub.Server.Elevated.NeverMethods)
        {
            var reply = await Ask(marlow, method, new { tierId = Elite, name = Franchise, value = true, key = "sheet_contracts", season = "S27", tier = "Elite", team = "Kirin" });
            Assert.True(reply.StatusCode == HttpStatusCode.Forbidden, $"{method} answered {(int)reply.StatusCode}");
            Assert.False((await Json(reply)).TryGetProperty("home", out _));
        }
        using var db = Db();
        Assert.Equal(Franchise, SettingsRepository.Get(db, Setup.FranchiseKey));
    }

    // ---- which tier a player is in for them: the Rolling Tier List in the off season ----

    private void OffSeasonIs(bool on)
    {
        using var db = Db();
        SettingsRepository.Set(db, OffSeason.OutdatedKey, on ? "false" : "true");
    }

    /// <summary>
    /// The two states an elevated scout is in. Off season: the box is checked and the Rolling
    /// Tier List has been read, here saying of every player just what the pool says, so "their
    /// tiers" are the same players either way and a test can be run in both. In season: the box
    /// is unchecked and there is no list.
    /// </summary>
    private void Season(bool off)
    {
        using var db = Db();
        SettingsRepository.Set(db, OffSeason.OutdatedKey, off ? "false" : "true");
        db.Execute("DELETE FROM server_rolling_tiers;");
        if (off)
            db.Execute(
                """
                INSERT INTO server_rolling_tiers (rsc_id, tier_id, read_at)
                SELECT rsc_id, tier_id, '2026-12-01T00:00:00.0000000Z' FROM player_pool WHERE tier_id IS NOT NULL;
                """);
    }

    private void TheRollingTierListSays(params (string RscId, long Tier)[] players)
    {
        using var db = Db();
        db.Execute("DELETE FROM server_rolling_tiers;");
        db.Execute("INSERT INTO server_rolling_tiers (rsc_id, tier_id, read_at) VALUES (@RscId, @Tier, '2026-12-01T00:00:00.0000000Z');",
            players.Select(p => new { p.RscId, p.Tier }));
    }

    [Fact]
    public async Task An_elevated_scout_is_told_whether_their_tiers_go_by_the_rolling_tier_list_whether_it_has_been_read_and_whether_MMR_is_hidden()
    {
        var marlow = await Elevated(Marlow, Elite);

        var inSeason = await Me(marlow);
        Assert.False(inSeason.GetProperty("rollingTiers").GetBoolean());
        Assert.True(inSeason.GetProperty("rollingTiersRead").GetBoolean());
        // In season they are shown MMR as an AGM is, and the page is told so outright.
        Assert.Equal(JsonValueKind.False, inSeason.GetProperty("hidesMmr").ValueKind);

        OffSeasonIs(true);
        var unread = await Me(marlow);
        Assert.True(unread.GetProperty("rollingTiers").GetBoolean());
        Assert.False(unread.GetProperty("rollingTiersRead").GetBoolean());
        Assert.Equal(JsonValueKind.True, unread.GetProperty("hidesMmr").ValueKind);

        TheRollingTierListSays(("R1", Elite));
        Assert.True((await Me(marlow)).GetProperty("rollingTiersRead").GetBoolean());

        // Nobody else is told either: it is about what an elevated scout is shown.
        Assert.False((await Me(_gm)).TryGetProperty("rollingTiers", out _));
        Assert.False((await Me(_gm)).TryGetProperty("hidesMmr", out _));

        // Unchecked again: shown MMR again.
        OffSeasonIs(false);
        Assert.False((await Me(marlow)).GetProperty("hidesMmr").GetBoolean());
    }

    [Fact]
    public async Task A_player_is_an_elevated_scouts_only_when_the_tier_they_resolve_to_is_one_they_hold()
    {
        await Elevated(Marlow, Elite);
        var agm = await Joined(Dace, "agm");
        using var db = Db();
        Member Who(DiscordUser user) => Members.Find(db, user.Id)!;

        // In season: the pool's tiers. Kestrel is Elite, Wren is Veteran.
        Assert.True(GMHub.Server.Elevated.HoldsPlayer(db, Who(Marlow), "R1"));
        Assert.False(GMHub.Server.Elevated.HoldsPlayer(db, Who(Marlow), "R2"));
        // A member read by id, not from a login, is nobody's "View as": they hold what they
        // were given and no more. (Only the GM looking as one holds every tier.)
        Assert.Equal([Elite], GMHub.Server.Elevated.TiersOf(db, Who(Marlow)).Select(t => t.Id));
        Assert.False(Who(Marlow).IsViewingAs);
        Assert.False(Who(Gm).IsViewingAs);
        Assert.False(GMHub.Server.Elevated.HoldsPlayer(db, Who(Marlow), null));
        Assert.False(GMHub.Server.Elevated.HoldsPlayer(db, Who(Marlow), "R404"));
        // Never a way in for anyone who is not an elevated scout.
        Assert.False(GMHub.Server.Elevated.HoldsPlayer(db, Who(Dace), "R1"));
        Assert.False(GMHub.Server.Elevated.HoldsPlayer(db, Who(Gm), "R1"));
        _ = agm;

        // Off season, the list not read yet: nobody.
        OffSeasonIs(true);
        Assert.False(GMHub.Server.Elevated.HoldsPlayer(db, Who(Marlow), "R1"));

        // The list moves Wren up to Elite and Kestrel down: it alone decides.
        TheRollingTierListSays(("R1", Veteran), ("R2", Elite));
        Assert.False(GMHub.Server.Elevated.HoldsPlayer(db, Who(Marlow), "R1"));
        Assert.True(GMHub.Server.Elevated.HoldsPlayer(db, Who(Marlow), "R2"));

        // With the role switched off they are a plain scout, and hold nobody this way.
        await Switch(false);
        Assert.False(GMHub.Server.Elevated.HoldsPlayer(db, Who(Marlow), "R2"));
    }

    [Fact]
    public async Task In_the_off_season_the_scouts_own_page_shows_an_elevated_scout_the_rolling_tier_lists_players_and_a_scout_the_pools()
    {
        var marlow = await Elevated(Marlow, Elite);
        var dace = await Joined(Dace, null, Elite);
        OffSeasonIs(true);

        async Task<string?[]> Found(HttpClient browser, string q)
            => (await Json(await browser.GetAsync($"/api/scout/search?q={q}"))).GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("name").GetString()).ToArray();

        // Not read yet: an elevated scout finds nobody. A plain scout is not affected by the list at all.
        Assert.Empty(await Found(marlow, "Kestrel"));
        Assert.Equal(["Kestrel"], await Found(dace, "Kestrel"));

        // The list has Wren in Elite and does not have Kestrel.
        TheRollingTierListSays(("R2", Elite));
        Assert.Empty(await Found(marlow, "Kestrel"));
        Assert.Equal(["Wren"], await Found(marlow, "Wren"));
        Assert.Equal(HttpStatusCode.Forbidden, (await marlow.PostAsJsonAsync("/api/scout/add", new { rscId = "R1" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await marlow.PostAsJsonAsync("/api/scout/add", new { rscId = "R2" })).StatusCode);
        var mine = (await Json(await marlow.GetAsync("/api/scout"))).GetProperty("players").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()).ToArray();
        Assert.Equal(["Wren"], mine);

        Assert.Equal(["Kestrel"], await Found(dace, "Kestrel"));
        Assert.Empty(await Found(dace, "Wren"));

        // The list moves Wren out of their tier: gone from their page, as from their hub.
        TheRollingTierListSays(("R2", Veteran));
        Assert.Empty((await Json(await marlow.GetAsync("/api/scout"))).GetProperty("players").EnumerateArray());
    }

    // ---- the tabs, answered: only their tiers all year, and no MMR while Off season is checked ----

    /// <summary>Where things are once both of the franchise's tiers have been worked on.</summary>
    private sealed record Busy(long EliteSession, long VeteranSession, long WrenCard, long EliteEntry, long VeteranEntry);

    /// <summary>
    /// Both tiers in use, with everything MMR touches filled in. Elite: Kestrel (R1), Avocet (R3),
    /// Kite (R5, signed), Egret (R7), Dunlin (R8). Veteran: Wren (R2), Bittern (R4), Wagtail (R6,
    /// signed). The Veteran tryout is the newer one, so it is the one the hub opens by itself.
    /// </summary>
    private async Task<Busy> BothTiersAreBusy()
    {
        using (var db = Db())
        {
            db.Execute("UPDATE player_pool SET effective_mmr = current_mmr + 5, keeper_round = 2, count_round = 3;");
            db.Execute(
                """
                INSERT INTO player_pool (rsc_id, player_name, franchise_name, team_name, tier_id, base_mmr, current_mmr, effective_mmr, keeper_round, count_round, contract_status, synced_at) VALUES
                    ('R3', 'Avocet',  NULL, NULL, @Elite,   1530, 1530, 1535, 1, 1, 'Draft Eligible', 'now'),
                    ('R4', 'Bittern', NULL, NULL, @Veteran, 1300, 1300, 1305, 4, 4, 'Draft Eligible', 'now'),
                    ('R5', 'Kite',    @Franchise, 'Kirin',   @Elite,   1490, 1490, 1495, 3, 3, 'Contract', 'now'),
                    ('R6', 'Wagtail', @Franchise, 'Kitsune', @Veteran, 1290, 1290, 1295, 5, 5, 'Contract', 'now'),
                    ('R7', 'Egret',   NULL, NULL, @Elite,   1450, 1450, 1455, 4, 4, 'Free Agent', 'now'),
                    ('R8', 'Dunlin',  NULL, NULL, @Elite,   1440, 1440, 1445, 5, 5, 'Free Agent', 'now');
                """, new { Elite, Veteran, Franchise });
            db.Execute("INSERT OR REPLACE INTO tier_defs (tier_id, team_count, cap, synced_at) VALUES (@Elite, 16, 4500, 'now'), (@Veteran, 16, 3900, 'now');", new { Elite, Veteran });
            db.Execute(
                """
                INSERT INTO player_stats (rsc_id, season, season_num, tier_id, player_name, games_played, synced_at) VALUES
                    ('R1', 'S26', 26, @Elite, 'Kestrel', 20, 'now'), ('R2', 'S26', 26, @Veteran, 'Wren', 20, 'now');
                """, new { Elite, Veteran });
            db.Execute("INSERT INTO player_season_mmr (rsc_id, season, mmr, synced_at) VALUES ('R1', 'S26', 1499, 'now'), ('R2', 'S26', 1470, 'now');");
        }

        await Rpc(_gm, "longlist.add", new { playerName = "Wren", rscId = "R2" });
        await Rpc(_gm, "longlist.add", new { playerName = "Egret", rscId = "R7" });
        await Rpc(_gm, "longlist.add", new { playerName = "Somebody Typed" });
        var elite = (await Rpc(_gm, "tryout.createSession", new { tierId = Elite, name = "Elite tryout" })).GetProperty("sessionId").GetInt64();
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = elite, name = "Kestrel", rscId = "R1" });
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = elite, name = "Avocet", rscId = "R3" });
        var veteran = (await Rpc(_gm, "tryout.createSession", new { tierId = Veteran, name = "Veteran tryout" })).GetProperty("sessionId").GetInt64();
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = veteran, name = "Wren", rscId = "R2" });
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = veteran, name = "Bittern", rscId = "R4" });
        await Rpc(_gm, "shortlist.add", new { tierId = Elite, playerName = "Kestrel", rscId = "R1" });
        await Rpc(_gm, "shortlist.add", new { tierId = Veteran, playerName = "Wren", rscId = "R2" });
        await Rpc(_gm, "plan.set", new { tierId = Veteran, notes = "Keep the Veteran core." });
        // The franchise's signed players become the draft page's baseline.
        await Rpc(_gm, "invites.get", new { showAll = true });

        using var after = Db();
        // The hub stamps a session to the moment: put the Veteran one clearly after.
        after.Execute("UPDATE tryout_sessions SET created_at = '2026-12-02T00:00:00Z' WHERE session_id = @veteran;", new { veteran });
        after.Execute("UPDATE tryout_sessions SET created_at = '2026-12-01T00:00:00Z' WHERE session_id = @elite;", new { elite });
        var busy = new Busy(elite, veteran,
            after.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id = 'R2';"),
            after.ExecuteScalar<long>("SELECT entry_id FROM shortlist_entries WHERE rsc_id = 'R1';"),
            after.ExecuteScalar<long>("SELECT entry_id FROM shortlist_entries WHERE rsc_id = 'R2';"));
        await Rpc(_gm, "roster.place", new { entryId = busy.EliteEntry });
        await Rpc(_gm, "roster.place", new { entryId = busy.VeteranEntry });
        return busy;
    }

    private static string?[] Named(JsonElement list, string name = "playerName")
        => list.EnumerateArray().Select(row => row.GetProperty(name).GetString()).ToArray();

    /// <summary>Every field of a reply, however deep, with the path to it.</summary>
    private static IEnumerable<(string Path, string Name, JsonElement Value)> Fields(JsonElement node, string path = "")
    {
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var field in node.EnumerateObject())
            {
                yield return ($"{path}/{field.Name}", field.Name, field.Value);
                foreach (var inner in Fields(field.Value, $"{path}/{field.Name}")) yield return inner;
            }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray())
                foreach (var inner in Fields(item, path + "[]")) yield return inner;
    }

    /// <summary>The fields of a reply that say something worked out from MMR: named for MMR, a
    /// tier's cap, or a keeper or count round. Written out here and not borrowed from the server,
    /// so the two have to agree.</summary>
    private static List<string> MmrSaid(JsonElement reply)
        => Fields(reply)
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(f.Name, "mmr", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                || f.Name is "cap" or "keeperRound" or "countRound")
            .Where(f => f.Value.ValueKind != JsonValueKind.Null)
            .Select(f => f.Path).ToList();

    private static bool NamedForMmr(string name)
        => System.Text.RegularExpressions.Regex.IsMatch(name, "mmr", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            || name is "cap" or "keeperRound" or "countRound";

    /// <summary>The Veteran players of <see cref="BothTiersAreBusy"/>: the ones an elevated scout
    /// who holds Elite is not shown.</summary>
    private static readonly string[] VeteranPlayers = ["R2", "R4", "R6", "R11"];

    /// <summary>Whether this part of a GM's or AGM's reply is about the Veteran tier or one of its
    /// players, and so no part of what an elevated scout who holds Elite is sent.</summary>
    private static bool OfVeteran(JsonElement node)
        => node.TryGetProperty("rscId", out var id)
            ? id.ValueKind == JsonValueKind.String && VeteranPlayers.Contains(id.GetString())
            : node.TryGetProperty("tierId", out var tier) && tier.ValueKind == JsonValueKind.Number && tier.GetInt64() == Veteran;

    /// <summary>
    /// Everything a reply says that is worked out from MMR (an MMR, a cap, a keeper or count
    /// round), in the order it says it, each with where it is, whose it is (the player's RSC ID,
    /// or the tier) and its value. <paramref name="heldOnly"/> reads a GM's or AGM's reply as an
    /// elevated scout who holds Elite should get it: without the Veteran tier and its players.
    /// </summary>
    private static List<string> MmrOf(JsonElement reply, bool heldOnly = false)
    {
        var said = new List<string>();
        void Walk(JsonElement node, string path, string whose)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in node.EnumerateArray()) Walk(item, path + "[]", whose);
                return;
            }
            if (node.ValueKind != JsonValueKind.Object || (heldOnly && OfVeteran(node))) return;
            if (node.TryGetProperty("rscId", out var id) && id.ValueKind == JsonValueKind.String) whose = id.GetString()!;
            else if (node.TryGetProperty("tierId", out var tier) && tier.ValueKind == JsonValueKind.Number) whose = $"tier {tier.GetInt64()}";
            foreach (var field in node.EnumerateObject())
            {
                if (!NamedForMmr(field.Name)) Walk(field.Value, $"{path}/{field.Name}", whose);
                else if (field.Value.ValueKind != JsonValueKind.Null)
                    said.Add($"{path}/{field.Name} of {whose} = "
                        + (field.Value.ValueKind == JsonValueKind.Number ? field.Value.GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture) : field.Value.GetRawText()));
            }
        }
        Walk(reply, "", "nobody");
        return said;
    }

    /// <summary>Every list of players in a reply, in the order the reply has them: the hub puts
    /// most of them best MMR first. <paramref name="heldOnly"/> as for <see cref="MmrOf"/>.</summary>
    private static List<string> OrderOf(JsonElement reply, bool heldOnly = false)
    {
        var lists = new List<string>();
        void Walk(JsonElement node, string path)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                var players = node.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.Object && !(heldOnly && OfVeteran(item))
                        && item.TryGetProperty("rscId", out var id) && id.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetProperty("rscId").GetString()).ToList();
                if (players.Count > 0) lists.Add($"{path}: {string.Join(" ", players)}");
                foreach (var item in node.EnumerateArray()) Walk(item, path + "[]");
            }
            else if (node.ValueKind == JsonValueKind.Object && !(heldOnly && OfVeteran(node)))
                foreach (var field in node.EnumerateObject()) Walk(field.Value, $"{path}/{field.Name}");
        }
        Walk(reply, "");
        return lists;
    }

    /// <summary>
    /// The tier limits are the same all year. What changes with the Off season box is only MMR:
    /// hidden while it is checked, with the lists the hub puts best first put by name; shown
    /// while it is not, with the hub's own order.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task In_and_out_of_season_every_page_shows_an_elevated_scout_only_the_tier_they_hold(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        Season(offSeason);
        string[] ByMmrOrByName(string[] byMmr) => offSeason ? byMmr.Order(StringComparer.OrdinalIgnoreCase).ToArray() : byMmr;

        // Players: the pool's Elite players. Best MMR first, as the hub has them, in season
        // (Avocet 1530, Kestrel 1512, Kite 1490, Egret 1450, Dunlin 1440); by name out of it.
        var table = (await Rpc(marlow, "players.table")).GetProperty("rows");
        Assert.Equal(ByMmrOrByName(["Avocet", "Kestrel", "Kite", "Egret", "Dunlin"]), Named(table));
        Assert.Equal(offSeason, MmrSaid(table).Count == 0);
        Assert.All(table.EnumerateArray(), row =>
        {
            Assert.Equal("Elite", row.GetProperty("currentTier").GetString());
            Assert.Equal(Elite, row.GetProperty("tierId").GetInt64());
        });
        var listed = Named((await Rpc(marlow, "players.list")).GetProperty("players"));
        Assert.Equal(["Avocet", "Dunlin", "Egret", "Kestrel", "Kite"], listed.Order());
        if (offSeason) Assert.Equal(listed.Order(), listed);
        else Assert.Equal(Named((await Rpc(_gm, "players.list")).GetProperty("players")).Where(listed.Contains), listed);
        var profile = await Rpc(marlow, "players.profile", new { rscId = "R1" });
        Assert.True(profile.GetProperty("found").GetBoolean());
        Assert.Equal("Elite", profile.GetProperty("profile").GetProperty("tier").GetString());
        Assert.Equal(1, profile.GetProperty("profile").GetProperty("seasons").GetArrayLength());
        Assert.Equal(["Elite tryout"], Named((await Rpc(marlow, "scouting.get", new { rscId = "R1" })).GetProperty("tryouts"), "sessionName"));

        // Longlist: the Elite players' cards. Not Wren's or Bittern's (Veteran), not the typed name (no tier).
        var cards = (await Rpc(marlow, "longlist.get")).GetProperty("entries");
        Assert.Equal(["Kestrel", "Egret", "Avocet"], Named(cards));
        Assert.All(cards.EnumerateArray(), card => Assert.Equal("Elite", card.GetProperty("tier").GetString()));

        // Tryouts: opens on the Elite session, though the Veteran one is newer, and whichever is asked for.
        foreach (var asked in new object[] { new { }, new { sessionId = busy.VeteranSession }, new { sessionId = 99999 }, new { sessionId = "x" } })
        {
            var tryouts = await Rpc(marlow, "tryout.get", asked);
            Assert.Equal(busy.EliteSession, tryouts.GetProperty("sessionId").GetInt64());
            Assert.Equal(["Elite tryout"], Named(tryouts.GetProperty("sessions"), "name"));
            Assert.Equal(["Elite"], Named(tryouts.GetProperty("tiers"), "name"));
            Assert.Equal(["Kestrel", "Avocet"], Named(tryouts.GetProperty("participants")));
            // The longlist it adds from: Egret. Kestrel is in the session already; Wren is Veteran.
            Assert.Equal(["Egret"], Named(tryouts.GetProperty("longlist")));
        }
        // "Add a player" finds their tier only (Wren has the same letters, in Veteran): best
        // MMR first with the MMR in season, as the hub's search has it; by name and without out of it.
        var found = (await Rpc(marlow, "tryout.search", new { query = "re" })).GetProperty("results");
        Assert.Equal(ByMmrOrByName(["Kestrel", "Egret"]), Named(found));
        Assert.Equal(offSeason ? [] : ["[]/mmr", "[]/keeperRound", "[]/mmr", "[]/keeperRound"], MmrSaid(found));
        if (!offSeason) Assert.Equal(1512, found[0].GetProperty("mmr").GetDouble());
        Assert.Empty(Named((await Rpc(marlow, "tryout.search", new { query = "Wren" })).GetProperty("results")));

        // Draft: their tier's board, with nobody asked for. Everyone else best first in season
        // (Avocet 1530, Egret 1450, Dunlin 1440), by name out of it.
        var board = await Rpc(marlow, "draft.board");
        Assert.Equal(Elite, board.GetProperty("tierId").GetInt64());
        Assert.Equal(["Elite"], Named(board.GetProperty("tiers"), "name"));
        Assert.Equal(["Kestrel"], Named(board.GetProperty("rows"), "name"));
        Assert.Equal(["Kite"], Named(board.GetProperty("oursOffList"), "name"));
        Assert.Equal(ByMmrOrByName(["Avocet", "Egret", "Dunlin"]), Named(board.GetProperty("rest"), "name"));
        Assert.Equal(offSeason, MmrSaid(board).Count == 0);
        if (!offSeason)
            Assert.Equal((await Rpc(_gm, "draft.board", new { tierId = Elite })).GetProperty("rest").GetRawText(), board.GetProperty("rest").GetRawText());
        Assert.Equal(["Kite"], Named((await Rpc(marlow, "invites.get", new { showAll = true })).GetProperty("picks")));
        Assert.Equal(1, (await Rpc(marlow, "invites.get", new { showAll = true })).GetProperty("baselineCount").GetInt32());

        // Team Builder: their tier's team and shortlist.
        var teams = (await Rpc(marlow, "roster.get")).GetProperty("view").GetProperty("tiers");
        Assert.Equal(["Elite"], Named(teams, "tier"));
        Assert.Equal(["Kite"], Named(teams[0].GetProperty("roster"), "name"));
        var shortlist = await Rpc(marlow, "shortlist.get", new { tierId = Elite });
        Assert.Equal("Elite", shortlist.GetProperty("tierName").GetString());
        Assert.Equal(["Kestrel"], Named(shortlist.GetProperty("entries")));
        Assert.Equal(["Egret"], Named((await Rpc(marlow, "shortlist.search", new { query = "re", tierId = Elite })).GetProperty("results")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_elevated_scout_with_no_tiers_is_shown_empty_pages(bool offSeason)
    {
        await BothTiersAreBusy();
        var dace = await Elevated(Dace);
        Season(offSeason);

        Assert.Empty(Named((await Rpc(dace, "players.table")).GetProperty("rows")));
        Assert.Empty(Named((await Rpc(dace, "longlist.get")).GetProperty("entries")));
        Assert.Empty(Named((await Rpc(dace, "tryout.search", new { query = "re" })).GetProperty("results")));
        var tryouts = await Rpc(dace, "tryout.get");
        Assert.Equal(JsonValueKind.Null, tryouts.GetProperty("sessionId").ValueKind);
        foreach (var list in new[] { "sessions", "tiers", "participants", "rotations", "longlist" })
            Assert.Equal(0, tryouts.GetProperty(list).GetArrayLength());
        var board = await Rpc(dace, "draft.board");
        Assert.Equal(JsonValueKind.Null, board.GetProperty("tierId").ValueKind);
        foreach (var list in new[] { "tiers", "rows", "oursOffList", "rest" })
            Assert.Equal(0, board.GetProperty(list).GetArrayLength());
        Assert.Empty(Named((await Rpc(dace, "invites.get", new { showAll = true })).GetProperty("picks")));
        Assert.Equal(0, (await Rpc(dace, "roster.get")).GetProperty("view").GetProperty("tiers").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(dace, "shortlist.get", new { tierId = Elite })).StatusCode);
    }

    [Fact]
    public async Task In_the_off_season_a_players_tier_is_the_rolling_tier_lists_on_every_page()
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        OffSeasonIs(true);

        // The list has not been read: nobody has a tier, so no player is theirs anywhere.
        Assert.Empty(Named((await Rpc(marlow, "players.table")).GetProperty("rows")));
        Assert.Empty(Named((await Rpc(marlow, "longlist.get")).GetProperty("entries")));
        Assert.Empty(Named((await Rpc(marlow, "tryout.search", new { query = "re" })).GetProperty("results")));
        Assert.Empty(Named((await Rpc(marlow, "draft.board")).GetProperty("rest"), "name"));
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(marlow, "players.profile", new { rscId = "R1" })).StatusCode);

        // The list puts Wren and Bittern in Elite and Kestrel in Veteran, and has nobody else.
        // The pool still says the opposite.
        TheRollingTierListSays(("R1", Veteran), ("R2", Elite), ("R4", Elite));

        var table = (await Rpc(marlow, "players.table")).GetProperty("rows");
        Assert.Equal(["Bittern", "Wren"], Named(table));
        Assert.All(table.EnumerateArray(), row =>
        {
            Assert.Equal("Elite", row.GetProperty("currentTier").GetString());
            Assert.Equal(Elite, row.GetProperty("tierId").GetInt64());
        });
        Assert.Equal(["Bittern", "Wren"], Named((await Rpc(marlow, "players.list")).GetProperty("players")));
        Assert.Equal("Elite", (await Rpc(marlow, "players.profile", new { rscId = "R2" })).GetProperty("profile").GetProperty("tier").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(marlow, "players.profile", new { rscId = "R1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(marlow, "scouting.get", new { rscId = "R3" })).StatusCode);

        var cards = (await Rpc(marlow, "longlist.get")).GetProperty("entries");
        Assert.Equal(["Wren", "Bittern"], Named(cards));
        Assert.Equal("Elite", cards[0].GetProperty("tier").GetString());
        Assert.Equal(["Wren"], Named((await Rpc(marlow, "tryout.search", new { query = "re" })).GetProperty("results")));

        // A session of their tier is shown whole, with each player's tier as the list has it.
        var tryouts = await Rpc(marlow, "tryout.get");
        Assert.Equal(busy.EliteSession, tryouts.GetProperty("sessionId").GetInt64());
        Assert.Equal(["Kestrel", "Avocet"], Named(tryouts.GetProperty("participants")));
        // Kestrel is the list's Veteran now: in the session still, by name, and nothing more.
        Assert.Equal([null, null], Named(tryouts.GetProperty("participants"), "poolTier"));
        Assert.Equal(["Bittern", "Wren"], Named(tryouts.GetProperty("longlist")));
        Assert.Equal("Elite", tryouts.GetProperty("longlist")[0].GetProperty("tier").GetString());

        // So is their tier's shortlist; the draft board lists players, so only the list's Elite.
        var shortlist = await Rpc(marlow, "shortlist.get", new { tierId = Elite });
        Assert.Equal(["Kestrel"], Named(shortlist.GetProperty("entries")));
        Assert.Equal("Veteran", shortlist.GetProperty("entries")[0].GetProperty("tier").GetString());
        Assert.Empty(shortlist.GetProperty("scouting").EnumerateObject());   // what the longlist says of Kestrel is not theirs
        var board = await Rpc(marlow, "draft.board");
        Assert.Empty(Named(board.GetProperty("rows"), "name"));
        Assert.Equal(["Bittern", "Wren"], Named(board.GetProperty("rest"), "name"));
        Assert.Equal(["Wren"], Named((await Rpc(marlow, "shortlist.search", new { query = "re", tierId = Elite })).GetProperty("results")));

        // What they may change goes by the list too. Wren's card goes onto the Elite shortlist,
        // where the list has them, not the Veteran one the pool would file them under.
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(marlow, "longlist.setNote", new { entryId = _kestrel, note = "x" })).StatusCode);
        var filed = await Rpc(marlow, "longlist.toShortlist", new { entryId = busy.WrenCard });
        Assert.True(filed.GetProperty("added").GetBoolean());
        Assert.Equal("Elite", filed.GetProperty("tier").GetString());
        Assert.Equal(["Wren", "Bittern"], Named(filed.GetProperty("state").GetProperty("entries")));
        using var db = Db();
        Assert.Equal([Elite, Veteran], db.Query<long>("SELECT tier_id FROM shortlist_entries WHERE rsc_id = 'R2' ORDER BY tier_id;"));
    }

    /// <summary>One of an elevated scout's requests, asked for real; the reply's "result".</summary>
    private delegate Task<JsonElement> Asking(string method, object? args = null);

    /// <summary>What the GM is sent MMR in: the pages these two tests would notice it missing from.</summary>
    private static (string Method, object Args)[] PagesWithMmr(Busy busy) =>
    [
        ("players.table", new { }), ("players.list", new { }), ("players.profile", new { rscId = "R1" }),
        ("longlist.get", new { }), ("tryout.get", new { sessionId = busy.EliteSession }), ("tryout.search", new { query = "re" }),
        ("draft.board", new { tierId = Elite }), ("roster.get", new { }), ("shortlist.get", new { tierId = Elite }),
        ("shortlist.search", new { query = "re", tierId = Elite }),
    ];

    /// <summary>
    /// Every request an elevated scout is answered, asked for real with all of it filled in: the
    /// same ones in the off season and in season, so both tests read every reply there is.
    /// A request that becomes theirs later has to be added here, or both fail.
    /// </summary>
    private async Task EveryRequestIsAsked(Asking they)
    {
        // The longlist, and everything done to a card.
        var card = (await they("longlist.add", new { playerName = "Avocet", rscId = "R3" })).GetProperty("state").GetProperty("entries")
            .EnumerateArray().Single(c => c.GetProperty("rscId").GetString() == "R3").GetProperty("entryId").GetInt64();
        await they("longlist.setDesignation", new { entryId = card, designation = "draft" });
        await they("longlist.setPriority", new { entryId = card, priority = true });
        await they("longlist.setRound", new { entryId = card, round = 2 });
        await they("longlist.setRating", new { entryId = card, category = "possession", value = 7 });
        await they("longlist.setNote", new { entryId = card, note = "Quick." });
        Assert.True((await they("longlist.toShortlist", new { entryId = card })).GetProperty("ok").GetBoolean());
        await they("longlist.get");
        await they("longlist.history", new { rscId = "R1" });

        // A tryout of their own, run from making it to deleting it.
        var session = (await they("tryout.createSession", new { tierId = Elite, name = "Theirs" })).GetProperty("sessionId").GetInt64();
        await they("tryout.renameSession", new { sessionId = session, name = "Theirs, renamed" });
        foreach (var (name, rscId) in new[] { ("Kestrel", "R1"), ("Avocet", "R3"), ("Kite", "R5"), ("Egret", "R7"), ("Dunlin", "R8") })
            await they("tryout.addPlayer", new { sessionId = session, name, rscId });
        await they("tryout.addPlayer", new { sessionId = session, name = "Typed By Hand" });
        await they("tryout.addPlayer", new { sessionId = session, name = "Gone Again" });
        long Seat(JsonElement tryout, string name) => tryout.GetProperty("participants").EnumerateArray()
            .Single(p => p.GetProperty("playerName").GetString() == name).GetProperty("seat").GetInt64();
        var open = await they("tryout.get", new { sessionId = session });
        Assert.Equal(7, open.GetProperty("participants").GetArrayLength());
        await they("tryout.removePlayer", new { sessionId = session, seat = Seat(open, "Gone Again") });
        open = await they("tryout.get", new { sessionId = session });
        var (kestrel, avocet, egret) = (Seat(open, "Kestrel"), Seat(open, "Avocet"), Seat(open, "Egret"));
        await they("tryout.setNote", new { sessionId = session, seat = kestrel, note = "Reads the play." });
        await they("tryout.setVerdict", new { sessionId = session, seat = kestrel, verdict = "offer" });
        await they("tryout.setRound", new { sessionId = session, seat = kestrel, round = 3 });
        await they("tryout.toLonglist", new { sessionId = session, seat = egret });
        await they("tryout.toShortlist", new { sessionId = session, seat = egret });
        await they("tryout.setLeftOut", new { sessionId = session, seat = avocet, leftOut = true });
        await they("tryout.setLeftOut", new { sessionId = session, seat = avocet, leftOut = false });
        await they("tryout.setAlwaysIn", new { sessionId = session, seat = avocet, alwaysIn = true });
        var game = (await they("tryout.get", new { sessionId = session })).GetProperty("rotations")[0];
        // A lineup changed by hand, and handed back.
        await they("tryout.swap", new
        {
            sessionId = session, rotation = game.GetProperty("rotationNumber").GetInt64(), lobby = game.GetProperty("lobby").GetInt64(),
            seat = game.GetProperty("blue")[0].GetInt64(), with = game.GetProperty("orange")[0].GetInt64(),
        });
        Assert.True((await they("tryout.get", new { sessionId = session })).GetProperty("rotations")[0].GetProperty("byHand").GetBoolean());
        await they("tryout.dealAgain", new { sessionId = session, rotation = game.GetProperty("rotationNumber").GetInt64() });
        await they("tryout.setResult", new
        {
            sessionId = session, rotation = game.GetProperty("rotationNumber").GetInt64(), lobby = game.GetProperty("lobby").GetInt64(), blue = 1, orange = 0,
        });
        await they("tryout.inviteNext", new { sessionId = session, seat = egret, rscId = "R7", name = "Egret" });
        await they("tryout.get", new { sessionId = session });
        await they("tryout.uninvite", new { name = "Egret", rscId = "R7" });
        await they("tryout.search", new { query = "re" });
        await they("tryout.get");
        await they("tryout.deleteSession", new { sessionId = session });

        // The Team Builder.
        await they("shortlist.search", new { query = "re", tierId = Elite });
        Assert.True((await they("shortlist.add", new { tierId = Elite, playerName = "Dunlin", rscId = "R8" })).GetProperty("added").GetBoolean());
        long dunlin;
        using (var db = Db()) dunlin = db.ExecuteScalar<long>("SELECT entry_id FROM shortlist_entries WHERE rsc_id = 'R8';");
        await they("shortlist.place", new { entryId = dunlin, rank = 1 });
        await they("shortlist.reorder", new { entryId = dunlin, newRank = 2 });
        await they("shortlist.setNotes", new { entryId = dunlin, notes = "Worth a pick." });
        await they("roster.place", new { entryId = dunlin });
        await they("plan.set", new { tierId = Elite, notes = "Two strikers." });
        var shortlist = await they("shortlist.get", new { tierId = Elite });
        Assert.True(shortlist.GetProperty("entries").GetArrayLength() >= 3);
        Assert.NotEmpty(shortlist.GetProperty("scouting").EnumerateObject());
        await they("roster.get");
        await they("scouting.get", new { rscId = "R1" });
        await they("roster.unplace", new { entryId = dunlin });
        await they("shortlist.unplace", new { entryId = dunlin });
        await they("shortlist.remove", new { entryId = dunlin });

        // Players, and the draft.
        await they("players.table");
        await they("players.list");
        Assert.Equal(1, (await they("players.profile", new { rscId = "R1" })).GetProperty("profile").GetProperty("seasons").GetArrayLength());
        Assert.True((await they("draft.board")).GetProperty("rows").GetArrayLength() > 0);
        Assert.Equal(["Kite"], Named((await they("invites.get", new { showAll = true })).GetProperty("picks")));
        await they("invites.setFlag", new { rscId = "R5", flag = "invited", value = true });
        await they("longlist.remove", new { entryId = card });

    }

    /// <summary>
    /// WHILE THE OFF SEASON BOX IS CHECKED: every request an elevated scout is answered, and every
    /// reply read through. Nothing in any of them says an MMR, a cap, or a keeper or count round.
    /// </summary>
    [Fact]
    public async Task In_the_off_season_no_reply_an_elevated_scout_can_get_says_anything_worked_out_from_MMR()
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        Season(off: true);
        var asked = new HashSet<string>();
        var said = new List<string>();

        // The same pages do say all of it to the GM, off season or not: this test would notice.
        foreach (var (method, args) in PagesWithMmr(busy))
            { var gms = await Rpc(_gm, method, args); Assert.True(MmrSaid(gms).Count > 0, $"{method} says no MMR to the GM either: {gms}"); }
        Assert.Contains("/profile/seasons[]/mmr", MmrSaid(await Rpc(_gm, "players.profile", new { rscId = "R1" })));

        await EveryRequestIsAsked(async (method, args) =>
        {
            asked.Add(method);
            var reply = await Ask(marlow, method, args);
            var text = await reply.Content.ReadAsStringAsync();
            Assert.True(reply.IsSuccessStatusCode, $"{method}: {text}");
            var result = JsonDocument.Parse(text).RootElement.GetProperty("result");
            said.AddRange(MmrSaid(result).Select(path => $"{method} {path}"));
            return result;
        });

        Assert.True(said.Count == 0, "Said to an elevated scout:\n" + string.Join("\n", said));
        // Every request they are answered was asked, so one added later cannot be missed here.
        Assert.Equal(GMHub.Server.Elevated.ReadyMethods.Order(), asked.Order());
        Assert.Equal(GMHub.Server.Elevated.TabMethods.Keys.Order(), asked.Order());
    }

    /// <summary>
    /// IN SEASON (the Off season box unchecked): the same requests, every one. Each reply says of
    /// the tier they hold exactly what an AGM's says of it: the same MMRs, caps, keeper and count
    /// rounds, in the same places, and the same players in the same (the hub's) order. The AGM is
    /// asked the same thing straight afterwards and that reply is read without the Veteran tier
    /// and its players. Only the tier limits differ from an AGM.
    /// </summary>
    [Fact]
    public async Task In_season_every_reply_an_elevated_scout_can_get_says_of_their_tier_what_an_AGMs_says_MMR_and_order_included()
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        var agm = await Joined(Dace, "agm");
        Season(off: false);
        var asked = new HashSet<string>();
        var saidMmr = new Dictionary<string, int>();
        // The requests whose reply is a page, or part of one: an AGM is asked the same.
        string[] pages =
        [
            "players.table", "players.list", "players.profile", "scouting.get", "longlist.get", "longlist.history",
            "tryout.get", "tryout.search", "draft.board", "invites.get",
            "roster.get", "shortlist.get", "shortlist.search",
        ];

        await EveryRequestIsAsked(async (method, args) =>
        {
            asked.Add(method);
            var reply = await Ask(marlow, method, args);
            var text = await reply.Content.ReadAsStringAsync();
            Assert.True(reply.IsSuccessStatusCode, $"{method}: {text}");
            var result = JsonDocument.Parse(text).RootElement.GetProperty("result");

            JsonElement theirs, agms;
            if (pages.Contains(method))
            {
                // Asked for no session or no tier, they are opened their own (an AGM, the newest
                // or the highest of any tier): the AGM is asked for the one they were given.
                object? same = method switch
                {
                    "tryout.get" => new { sessionId = result.GetProperty("sessionId").GetInt64() },
                    "draft.board" => new { tierId = result.GetProperty("tierId").GetInt64() },
                    _ => args,
                };
                (theirs, agms) = (result, await Rpc(agm, method, same));
            }
            // A change to the longlist answers with the longlist as it now is.
            else if (method.StartsWith("longlist.", StringComparison.Ordinal) && result.TryGetProperty("state", out var state))
                (theirs, agms) = (state, await Rpc(agm, "longlist.get"));
            else
            {
                // Any other change says only how it went. If one ever says an MMR, it needs
                // comparing with an AGM's above.
                Assert.True(MmrOf(result).Count == 0, $"{method} says MMR and is compared with nothing: {text}");
                return result;
            }

            var (expected, got) = (MmrOf(agms, heldOnly: true), MmrOf(theirs));
            Assert.True(expected.SequenceEqual(got),
                $"{method}: MMR said to an AGM of the Elite tier:\n  {string.Join("\n  ", expected)}\nand to the elevated scout:\n  {string.Join("\n  ", got)}");
            var (order, theirOrder) = (OrderOf(agms, heldOnly: true), OrderOf(theirs));
            Assert.True(order.SequenceEqual(theirOrder),
                $"{method}: an AGM's lists, Elite only:\n  {string.Join("\n  ", order)}\nand the elevated scout's:\n  {string.Join("\n  ", theirOrder)}");
            saidMmr[method] = Math.Max(saidMmr.GetValueOrDefault(method), got.Count);
            return result;
        });

        // Not equal by both being empty: each page the GM is sent MMR in says it to them too.
        // (All but the Team Builder's search: by the time it is asked here everyone it would
        // find is on the shortlist already. What it says in season is in the Team Builder's test.)
        foreach (var (method, _) in PagesWithMmr(busy).Where(page => page.Method != "shortlist.search"))
            Assert.True(saidMmr.GetValueOrDefault(method) > 0, $"{method} said no MMR to the elevated scout in season");
        Assert.True(saidMmr["longlist.add"] > 0);

        // And by value, so it is not two wrong answers agreeing. The hub's order: best MMR first.
        var table = (await Rpc(marlow, "players.table")).GetProperty("rows");
        Assert.Equal(["Avocet", "Kestrel", "Kite", "Egret", "Dunlin"], Named(table));
        var shortlist = await Rpc(marlow, "shortlist.get", new { tierId = Elite });
        Assert.Equal(4500, shortlist.GetProperty("cap").GetDouble());
        Assert.Equal(1512, shortlist.GetProperty("entries")[0].GetProperty("currentMmr").GetDouble());
        Assert.Equal(2, shortlist.GetProperty("entries")[0].GetProperty("keeperRound").GetInt64());
        var said = MmrOf(await Rpc(marlow, "players.profile", new { rscId = "R1" }));
        Assert.Contains("/profile/currentMmr of R1 = 1512", said);
        Assert.Contains(said, s => s.StartsWith("/profile/seasons[]/mmr of ", StringComparison.Ordinal) && s.EndsWith(" = 1499", StringComparison.Ordinal));
        // The count round is on the Players table (the tier hub).
        Assert.Contains("[]/countRound of R1 = 3", MmrOf(table));
        Assert.Contains("[]/keeperRound of R1 = 2", MmrOf(table));
        // The tier limits are as they are all year: nothing of Veteran, MMR or otherwise.
        Assert.DoesNotContain(MmrOf(await Rpc(marlow, "roster.get")), s => s.Contains("tier 4") || VeteranPlayers.Any(s.Contains));
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(marlow, "shortlist.get", new { tierId = Veteran })).StatusCode);

        // Every request they are answered was asked, so one added later cannot be missed here.
        Assert.Equal(GMHub.Server.Elevated.ReadyMethods.Order(), asked.Order());
        Assert.Equal(GMHub.Server.Elevated.TabMethods.Keys.Order(), asked.Order());
    }

    [Fact]
    public async Task The_server_blanks_whatever_is_named_for_MMR_however_deep_and_however_it_is_spelt()
    {
        var reply = System.Text.Json.Nodes.JsonNode.Parse(
            """
            { "mmr": 1500, "Cap": 4500, "name": "Kestrel", "isCaptain": true, "poolLeft": 12,
              "rows": [ { "peakMMR": 1600, "keeperRound": 2, "countRound": 3, "deep": { "effectiveMmr": 1, "kept": 5 } } ],
              "byId": { "7": { "currentMmr": 1512.5, "note": "MMR is 1512 in a note someone wrote" } } }
            """)!;

        ElevatedHub.Scrub(reply);

        Assert.Empty(MmrSaid(JsonDocument.Parse(reply.ToJsonString()).RootElement));
        var after = JsonDocument.Parse(reply.ToJsonString()).RootElement;
        // The names stay, empty; everything else is as it was.
        Assert.Equal(JsonValueKind.Null, after.GetProperty("rows")[0].GetProperty("peakMMR").ValueKind);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("Cap").ValueKind);
        Assert.Equal("Kestrel", after.GetProperty("name").GetString());
        Assert.True(after.GetProperty("isCaptain").GetBoolean());
        Assert.Equal(12, after.GetProperty("poolLeft").GetInt32());
        Assert.Equal(5, after.GetProperty("rows")[0].GetProperty("deep").GetProperty("kept").GetInt32());
    }

    [Fact]
    public async Task A_lineup_is_changed_by_hand_by_the_gm_and_an_elevated_scout_of_that_tier_and_by_no_plain_scout()
    {
        var marlow = await Elevated(Marlow, Elite);
        var ines = await Joined(Ines);
        var dace = await Elevated(Dace, Veteran);
        var session = (await Rpc(_gm, "tryout.createSession", new { tierId = Elite, name = "Elite night" })).GetProperty("sessionId").GetInt64();
        for (var i = 0; i < 7; i++) await Rpc(_gm, "tryout.addPlayer", new { sessionId = session, name = $"Guest {i}" });
        var game = (await Rpc(_gm, "tryout.get", new { sessionId = session })).GetProperty("rotations")[0];
        var swap = new { sessionId = session, rotation = 1, lobby = 1, seat = game.GetProperty("blue")[0].GetInt64(), with = game.GetProperty("orange")[0].GetInt64() };
        var before = Everything();

        // A plain scout is sent back to their own page, as for everything in the hub.
        foreach (var method in new[] { "tryout.swap", "tryout.dealAgain" })
        {
            var turned = await Ask(ines, method, swap);
            Assert.Equal(HttpStatusCode.Forbidden, turned.StatusCode);
            Assert.True((await Json(turned)).GetProperty("home").GetBoolean());
        }
        // An elevated scout of another tier is refused, as for the rest of that session.
        foreach (var method in new[] { "tryout.swap", "tryout.dealAgain" })
        {
            var refused = await Ask(dace, method, swap);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(ElevatedHub.NotTheirs, (await Json(refused)).GetProperty("error").GetString());
        }
        Assert.Equal(before, Everything());

        // One who holds the tier changes it, and hands it back. With the Tryouts tab off, neither.
        await Rpc(marlow, "tryout.swap", swap);
        var changed = (await Rpc(marlow, "tryout.get", new { sessionId = session })).GetProperty("rotations")[0];
        Assert.True(changed.GetProperty("byHand").GetBoolean());
        Assert.Contains(swap.with, changed.GetProperty("blue").EnumerateArray().Select(s => s.GetInt64()));
        await Rpc(marlow, "tryout.dealAgain", new { sessionId = session, rotation = 1 });
        Assert.False((await Rpc(_gm, "tryout.get", new { sessionId = session })).GetProperty("rotations")[0].TryGetProperty("byHand", out _));

        await Switch(true, new { tryout = false });
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(marlow, "tryout.swap", swap)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(marlow, "tryout.dealAgain", new { sessionId = session, rotation = 1 })).StatusCode);
    }

    /// <summary>What must not change when an elevated scout is turned away.</summary>
    private string Everything()
    {
        using var db = Db();
        return string.Join("\n", new[]
        {
            "longlist_entries", "shortlist_entries", "tryout_sessions", "tryout_participants", "tryout_rotations",
            "scout_ratings", "draft_invites", "team_plan_notes", "server_dnd", "server_tryout_invites", "server_scout_scores", "server_tryout_seats",
            "server_left_out_ratings", "server_schedule_events", "server_scout_players", "server_tracker_links", "server_tryout_fixed",
        }
        .Select(table => table + ": " + JsonSerializer.Serialize(db.Query($"SELECT * FROM {table} ORDER BY 1, 2;"))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whatever_names_another_tiers_tier_session_entry_card_or_player_is_refused_and_changes_nothing(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        Season(offSeason);
        // Their own session, with a Veteran player in it: seated there by the GM, as a name
        // typed in by hand that is a Veteran player's is not theirs to seat (it is in the list below).
        var theirs = (await Rpc(marlow, "tryout.createSession", new { tierId = Elite, name = "Theirs" })).GetProperty("sessionId").GetInt64();
        Assert.True((await Rpc(_gm, "tryout.addPlayer", new { sessionId = theirs, name = "Wren" })).GetProperty("ok").GetBoolean());
        var wrenSeat = (await Rpc(marlow, "tryout.get", new { sessionId = theirs })).GetProperty("participants")[0].GetProperty("seat").GetInt64();
        var (veteran, wren, entry) = (busy.VeteranSession, busy.WrenCard, busy.VeteranEntry);
        long typed;
        using (var db = Db()) typed = db.ExecuteScalar<long>("SELECT entry_id FROM longlist_entries WHERE rsc_id IS NULL;");
        var before = Everything();
        Assert.Contains("Veteran tryout", before);
        Assert.Contains("Keep the Veteran core.", before);

        var refused = new (string Method, object Args)[]
        {
            // Another tier, by its id. And no tier at all, or one that is not a number.
            ("shortlist.get", new { tierId = Veteran }),
            ("shortlist.search", new { tierId = Veteran, query = "Wr" }),
            ("shortlist.add", new { tierId = Veteran, playerName = "Bittern", rscId = "R4" }),
            ("plan.set", new { tierId = Veteran, notes = "Theirs now." }),
            ("draft.board", new { tierId = Veteran }),
            ("draft.board", new { tierId = "4" }),
            ("tryout.createSession", new { tierId = Veteran, name = "Not theirs" }),
            ("tryout.createSession", new { name = "No tier" }),
            ("shortlist.get", new { tierId = Amateur }),
            ("shortlist.get", new { }),

            // Another tier's tryout session, whatever is asked of it.
            ("tryout.renameSession", new { sessionId = veteran, name = "Renamed" }),
            ("tryout.deleteSession", new { sessionId = veteran }),
            ("tryout.addPlayer", new { sessionId = veteran, name = "Kestrel", rscId = "R1" }),
            ("tryout.removePlayer", new { sessionId = veteran, seat = 0 }),
            ("tryout.setNote", new { sessionId = veteran, seat = 0, note = "x" }),
            ("tryout.setVerdict", new { sessionId = veteran, seat = 0, verdict = "pass" }),
            ("tryout.setVerdict", new { sessionId = veteran, seat = 0, verdict = "dnd", reason = "No." }),
            ("tryout.setRound", new { sessionId = veteran, seat = 0, round = 1 }),
            ("tryout.setResult", new { sessionId = veteran, rotation = 1, lobby = 1, blue = 1, orange = 0 }),
            ("tryout.toLonglist", new { sessionId = veteran, seat = 0 }),
            ("tryout.toShortlist", new { sessionId = veteran, seat = 0 }),
            ("tryout.setLeftOut", new { sessionId = veteran, seat = 0, leftOut = true }),
            ("tryout.setAlwaysIn", new { sessionId = veteran, seat = 0, alwaysIn = true }),
            ("tryout.inviteNext", new { sessionId = veteran, seat = 0 }),
            ("tryout.swap", new { sessionId = veteran, rotation = 1, lobby = 1, seat = 0, with = 1 }),
            ("tryout.swap", new { rotation = 1, lobby = 1, seat = 0, with = 1 }),
            ("tryout.dealAgain", new { sessionId = veteran, rotation = 1 }),
            ("tryout.setNote", new { seat = 0, note = "No session named" }),
            ("tryout.deleteSession", new { sessionId = 99999 }),

            // Another tier's shortlist, by one of its entries.
            ("roster.place", new { entryId = entry }),
            ("roster.unplace", new { entryId = entry }),
            ("shortlist.place", new { entryId = entry, rank = 1 }),
            ("shortlist.unplace", new { entryId = entry }),
            ("shortlist.reorder", new { entryId = entry, newRank = 1 }),
            ("shortlist.setNotes", new { entryId = entry, notes = "x" }),
            ("shortlist.remove", new { entryId = entry }),
            ("shortlist.remove", new { entryId = 99999 }),

            // The longlist card of another tier's player, and of someone with no tier.
            ("longlist.remove", new { entryId = wren }),
            ("longlist.setDesignation", new { entryId = wren, designation = "draft" }),
            ("longlist.setDesignation", new { entryId = wren, designation = "dnd", reason = "No." }),
            ("longlist.setPriority", new { entryId = wren, priority = true }),
            ("longlist.setRound", new { entryId = wren, round = 1 }),
            ("longlist.setRating", new { entryId = wren, category = "possession", value = 9 }),
            ("longlist.setNote", new { entryId = wren, note = "x" }),
            ("longlist.toShortlist", new { entryId = wren }),
            ("longlist.setNote", new { entryId = typed, note = "x" }),
            ("longlist.remove", new { entryId = 99999 }),

            // Another tier's player, by id or by a name only they have. And nobody at all.
            ("longlist.add", new { playerName = "Bittern", rscId = "R4" }),
            ("longlist.add", new { playerName = "Bittern" }),
            ("longlist.add", new { playerName = "Kestrel", rscId = "R4" }),
            ("longlist.add", new { playerName = "Never Heard Of" }),
            ("players.profile", new { rscId = "R2" }),
            ("scouting.get", new { rscId = "R2" }),
            ("longlist.history", new { rscId = "R2" }),
            ("invites.setFlag", new { rscId = "R6", flag = "invited", value = true }),
            ("players.profile", new { rscId = "R404" }),
            ("players.profile", new { }),
            ("tryout.uninvite", new { name = "Wren", rscId = "R2" }),
            ("tryout.uninvite", new { name = "Wren" }),

            // Into or out of their own session or shortlist: still not another tier's player.
            ("tryout.addPlayer", new { sessionId = theirs, name = "Bittern", rscId = "R4" }),
            // ...nor by typing their name, which the hub would link to them: however it is cased.
            ("tryout.addPlayer", new { sessionId = theirs, name = "Bittern" }),
            ("tryout.addPlayer", new { sessionId = theirs, name = " wagtail " }),
            ("tryout.addPlayer", new { sessionId = theirs, name = "Bittern", rscId = (string?)null }),
            // Someone of another tier who is seated in their session is not theirs to invite on.
            ("tryout.inviteNext", new { sessionId = theirs, seat = wrenSeat }),
            ("tryout.inviteNext", new { sessionId = theirs, seat = wrenSeat, invited = false }),
            ("tryout.toLonglist", new { sessionId = theirs, seat = wrenSeat }),
            ("tryout.toShortlist", new { sessionId = theirs, seat = wrenSeat }),
            ("shortlist.add", new { tierId = Elite, playerName = "Bittern", rscId = "R4" }),
        };

        foreach (var (method, args) in refused)
        {
            var reply = await Ask(marlow, method, args);
            var text = await reply.Content.ReadAsStringAsync();
            Assert.True(reply.StatusCode == HttpStatusCode.Forbidden, $"{method} {JsonSerializer.Serialize(args)} answered {(int)reply.StatusCode}: {text}");
            var body = JsonDocument.Parse(text).RootElement;
            Assert.False(body.TryGetProperty("home", out _));
            Assert.Equal(ElevatedHub.NotTheirs, body.GetProperty("error").GetString());
        }
        Assert.Equal(before, Everything());

        // Every kind of request that names something is in that list.
        var guarded = GMHub.Server.Elevated.TabMethods.Keys.Except(
            ["players.table", "players.list", "longlist.get", "roster.get", "invites.get", "tryout.get", "tryout.search"]);
        Assert.Equal(guarded.Order(), refused.Select(r => r.Method).Distinct().Order());

        // And the same things of their own tier are theirs to do.
        Assert.Equal(HttpStatusCode.OK, (await Ask(marlow, "longlist.setNote", new { entryId = _kestrel, note = "Theirs." })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Ask(marlow, "shortlist.setNotes", new { entryId = busy.EliteEntry, notes = "Theirs." })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Ask(marlow, "tryout.renameSession", new { sessionId = busy.EliteSession, name = "Elite, renamed" })).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moving_a_player_to_another_page_needs_that_pages_tab_as_well(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        Season(offSeason);
        await Switch(true, new { roster = false, longlist = false });
        var seat = (await Rpc(marlow, "tryout.get")).GetProperty("participants")[1].GetProperty("seat").GetInt64();   // Avocet

        foreach (var method in new[] { "tryout.toShortlist", "tryout.toLonglist" })
        {
            var reply = await Ask(marlow, method, new { sessionId = busy.EliteSession, seat });
            Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
            Assert.Equal("That is not open to elevated scouts.", (await Json(reply)).GetProperty("error").GetString());
        }
        using (var db = Db())
        {
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM shortlist_entries WHERE rsc_id = 'R3';"));
        }

        // With the Longlist back, a card goes no further than the longlist while the Team Builder is off.
        await Switch(true, new { longlist = true });
        Assert.True((await Rpc(marlow, "tryout.toLonglist", new { sessionId = busy.EliteSession, seat })).GetProperty("ok").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(marlow, "longlist.toShortlist", new { entryId = _kestrel })).StatusCode);
        await Switch(true, new { roster = true });
        Assert.True((await Rpc(marlow, "longlist.toShortlist", new { entryId = _kestrel })).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task The_GM_and_an_AGM_are_answered_exactly_as_before_with_every_tier_and_every_MMR()
    {
        var busy = await BothTiersAreBusy();
        await Elevated(Marlow, Elite);
        var agm = await Joined(Dace, "agm");

        var asked = new (string Method, object Args)[]
        {
            ("players.table", new { }), ("players.list", new { }), ("players.profile", new { rscId = "R2" }),
            ("tryout.get", new { }), ("tryout.search", new { query = "re" }), ("draft.board", new { tierId = Veteran }),
            ("roster.get", new { }), ("shortlist.get", new { tierId = Veteran }), ("shortlist.search", new { query = "re", tierId = Veteran }),
            ("invites.get", new { showAll = true }),
        };
        foreach (var (method, args) in asked)
        {
            // Byte for byte what the GM is sent: nothing of the elevated scout's filter is on an AGM's reply.
            var theirs = await (await Ask(agm, method, args)).Content.ReadAsStringAsync();
            Assert.Equal(await (await Ask(_gm, method, args)).Content.ReadAsStringAsync(), theirs);
            if (method != "invites.get") Assert.True(MmrSaid(JsonDocument.Parse(theirs).RootElement).Count > 0, method);
        }

        // Every tier, and the hub's own order (best MMR first), where an elevated scout gets one tier by name.
        Assert.Equal(["Avocet", "Kestrel", "Kite", "Wren", "Egret", "Dunlin", "Bittern", "Wagtail"], Named((await Rpc(agm, "players.table")).GetProperty("rows")));
        var cards = (await Rpc(agm, "longlist.get")).GetProperty("entries");
        Assert.Equal(["Kestrel", "Wren", "Egret", "Somebody Typed", "Avocet", "Bittern"], Named(cards));
        Assert.Equal(1512, cards[0].GetProperty("mmr").GetDouble());
        Assert.Equal(2, cards[0].GetProperty("keeperRound").GetInt64());
        var tryouts = await Rpc(agm, "tryout.get");
        Assert.Equal(busy.VeteranSession, tryouts.GetProperty("sessionId").GetInt64());   // the newest, whatever its tier
        Assert.Equal(2, tryouts.GetProperty("sessions").GetArrayLength());
        var shortlist = await Rpc(agm, "shortlist.get", new { tierId = Veteran });
        Assert.Equal(3900, shortlist.GetProperty("cap").GetDouble());
        Assert.Equal(1480, shortlist.GetProperty("entries")[0].GetProperty("currentMmr").GetDouble());
        Assert.Equal(["Elite", "Veteran"], Named((await Rpc(agm, "roster.get")).GetProperty("view").GetProperty("tiers"), "tier"));
    }

    // ---- the server's own endpoints that are opened for them ----

    private static async Task<JsonElement> Read(HttpClient browser, string path)
    {
        var reply = await browser.GetAsync(path);
        Assert.True(reply.StatusCode == HttpStatusCode.OK, $"GET {path}: {(int)reply.StatusCode} {await reply.Content.ReadAsStringAsync()}");
        return await Json(reply);
    }

    private static async Task<JsonElement> Send(HttpClient browser, string path, object? body = null)
    {
        var reply = await browser.PostAsJsonAsync(path, body ?? new { });
        Assert.True(reply.StatusCode == HttpStatusCode.OK, $"POST {path}: {(int)reply.StatusCode} {await reply.Content.ReadAsStringAsync()}");
        return await Json(reply);
    }

    /// <summary>Refused the way an elevated scout is: 403, and never sent "home".</summary>
    private static async Task Refused(Task<HttpResponseMessage> asked, string? saying = null)
    {
        var reply = await asked;
        var text = await reply.Content.ReadAsStringAsync();
        Assert.True(reply.StatusCode == HttpStatusCode.Forbidden, $"{reply.RequestMessage?.Method} {reply.RequestMessage?.RequestUri?.PathAndQuery}: {(int)reply.StatusCode} {text}");
        var said = JsonDocument.Parse(text).RootElement;
        Assert.False(said.TryGetProperty("home", out _));
        if (saying is not null) Assert.Equal(saying, said.GetProperty("error").GetString());
    }

    private const string NotTheirs = "That is not in a tier you have been given.";
    private const string NotOpen = "That is not open to elevated scouts.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_every_tab_off_each_endpoint_opened_for_an_elevated_scout_turns_them_away_and_nothing_is_written(bool offSeason)
    {
        var marlow = await Elevated(Marlow, Elite, Veteran);
        Season(offSeason);
        await Switch(true, new { tryout = false, players = false, draft = false, roster = false, scheduler = false, longlist = false });
        var before = Everything();

        foreach (var door in OpenedDoors())
            await Refused(Knock(marlow, door), NotOpen);
        await Refused(marlow.PostAsJsonAsync("/api/note-locks/hold", new { key = "shortlist:1" }), NotOpen);

        Assert.Equal(before, Everything());
    }

    // ---- the Team Builder: the numbers in season, none in the off season, and never a verdict ----

    /// <summary>The GM puts these players on a tier's shortlist and into its team.</summary>
    private async Task Placed(long tier, params (string RscId, string Name)[] players)
    {
        foreach (var (rscId, name) in players)
        {
            await Rpc(_gm, "shortlist.add", new { tierId = tier, playerName = name, rscId });
            long entry;
            using (var db = Db())
                entry = db.ExecuteScalar<long>("SELECT entry_id FROM shortlist_entries WHERE tier_id = @tier AND player_name = @name;", new { tier, name });
            Assert.True((await Rpc(_gm, "roster.place", new { entryId = entry })).GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public async Task The_Team_Builder_never_tells_an_elevated_scout_whether_a_team_fits_and_shows_the_AGMs_numbers_only_in_season()
    {
        await BothTiersAreBusy();   // caps: Elite 4500, Veteran 3900. Kestrel (1512) is placed in Elite.
        var marlow = await Elevated(Marlow, Elite);
        // A team that is over its cap, where a verdict would have something to say: 1512 + 1450 + 1440 + 1530 = 5932.
        await Placed(Elite, ("R7", "Egret"), ("R8", "Dunlin"), ("R3", "Avocet"));
        // Two more to find, whose order by name is not their order by MMR, and a better Veteran one.
        using (var db = Db())
            db.Execute(
                """
                INSERT INTO player_pool (rsc_id, player_name, tier_id, base_mmr, current_mmr, keeper_round, contract_status, synced_at) VALUES
                    ('R9', 'Sandpiper', @Elite, 1400, 1400, 6, 'Free Agent', 'now'), ('R10', 'Sanderling', @Elite, 1300, 1300, 7, 'Free Agent', 'now'),
                    ('R11', 'Sandgrouse', @Veteran, 1350, 1350, 1, 'Free Agent', 'now');
                """, new { Elite, Veteran });

        foreach (var off in new[] { false, true, false })
        {
            Season(off);
            var rail = await Rpc(marlow, "roster.get");
            var pane = await Rpc(marlow, "shortlist.get", new { tierId = Elite });
            var gmsRail = await Rpc(_gm, "roster.get");
            var gmsPane = await Rpc(_gm, "shortlist.get", new { tierId = Elite });

            // No answer to "does it fit", under any name, in either state, for them or for the GM.
            foreach (var reply in new[] { rail, pane, gmsRail, gmsPane })
                Assert.DoesNotContain(Fields(reply), f => f.Name.Contains("fit", StringComparison.OrdinalIgnoreCase)
                    || f.Name is "over" or "under" or "verdict" or "tight" or "room");

            Assert.Equal(["Elite"], Named(rail.GetProperty("view").GetProperty("tiers"), "tier"));
            Assert.Equal(4, pane.GetProperty("entries").GetArrayLength());

            // "Add a player", here and in Tryouts: their tier's players (never the Veteran one).
            // Best MMR first with the MMR in season, as the hub's own searches have them; by name
            // and without it in the off season.
            var toShortlist = (await Rpc(marlow, "shortlist.search", new { query = "sand", tierId = Elite })).GetProperty("results");
            var toTryout = (await Rpc(marlow, "tryout.search", new { query = "sand" })).GetProperty("results");
            string[] expected = off ? ["Sanderling", "Sandpiper"] : ["Sandpiper", "Sanderling"];
            Assert.Equal(expected, Named(toShortlist));
            Assert.Equal(expected, Named(toTryout));
            Assert.Equal(off, MmrSaid(toShortlist).Count == 0);
            Assert.Equal(off, MmrSaid(toTryout).Count == 0);
            if (!off)
            {
                Assert.Equal(MmrOf((await Rpc(_gm, "shortlist.search", new { query = "sand", tierId = Elite })).GetProperty("results"), heldOnly: true), MmrOf(toShortlist));
                Assert.Equal(MmrOf((await Rpc(_gm, "tryout.search", new { query = "sand" })).GetProperty("results"), heldOnly: true), MmrOf(toTryout));
                Assert.Equal(6, toTryout[0].GetProperty("keeperRound").GetInt64());
            }

            if (off)
            {
                // The off season: no MMR, no cap, nothing to add up.
                Assert.Empty(MmrSaid(rail));
                Assert.Empty(MmrSaid(pane));
                Assert.Equal(JsonValueKind.Null, pane.GetProperty("cap").ValueKind);
                continue;
            }
            // In season: the numbers the GM's own Team Builder has for that tier, as they are.
            Assert.Equal(4500, pane.GetProperty("cap").GetDouble());
            Assert.Equal(MmrOf(gmsPane, heldOnly: true), MmrOf(pane));
            Assert.Equal(MmrOf(gmsRail, heldOnly: true), MmrOf(rail));
            Assert.Equal(OrderOf(gmsPane, heldOnly: true), OrderOf(pane));
            Assert.Equal(OrderOf(gmsRail, heldOnly: true), OrderOf(rail));
            Assert.Contains(MmrOf(pane), said => said.Contains("of R3 = 1530"));
            Assert.Equal(gmsPane.GetProperty("entries").GetRawText(), pane.GetProperty("entries").GetRawText());
        }
    }

    // ---- the Scheduler ----

    private const string Day = "2099-01-05";

    private static object Tryout(string tier, string title = "Tryout") => new
    {
        kind = "tryout", title, audience = "tiers", tiers = new[] { tier }, firstDay = Day, start = "17:00", end = "19:00",
    };

    [Fact]
    public async Task An_elevated_scout_adds_changes_deletes_and_brings_back_scheduler_entries_while_that_tab_is_on()
    {
        var marlow = await Elevated(Marlow, Elite);

        // For any tier, as an AGM: the Scheduler is not cut down to theirs.
        var made = (await Send(marlow, "/api/schedule", new { kind = "other", title = "Veteran film night", audience = "tiers", tiers = new[] { "Veteran" }, firstDay = Day, start = "20:00", end = "21:00" })).GetProperty("event");
        var id = made.GetProperty("id").GetInt64();
        Assert.Equal("Marlow", made.GetProperty("createdBy").GetString());
        var changed = await Send(marlow, "/api/schedule", new { id, kind = "other", title = "Film night", audience = "all", firstDay = Day, start = "20:00", end = "22:00" });
        Assert.Equal("Film night", changed.GetProperty("event").GetProperty("title").GetString());
        await Send(marlow, $"/api/schedule/{id}/delete");
        await Send(marlow, $"/api/schedule/{id}/restore");
        // The GM's entries too.
        var gms = (await Send(_gm, "/api/schedule", new { kind = "combine", title = "Combine", audience = "all", firstDay = Day })).GetProperty("event").GetProperty("id").GetInt64();
        await Send(marlow, $"/api/schedule/{gms}/delete");

        await Switch(true, new { scheduler = false });
        await Refused(marlow.PostAsJsonAsync("/api/schedule", new { kind = "other", title = "No", audience = "all", firstDay = Day }), NotOpen);
        await Refused(marlow.PostAsJsonAsync("/api/schedule", new { id, kind = "other", title = "No", audience = "all", firstDay = Day }), NotOpen);
        await Refused(marlow.PostAsync($"/api/schedule/{id}/delete", null), NotOpen);
        await Refused(marlow.PostAsync($"/api/schedule/{gms}/restore", null), NotOpen);
        using var db = Db();
        Assert.Equal(1, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_schedule_events WHERE deleted_at IS NULL;"));
    }

    [Fact]
    public async Task A_tryout_made_or_changed_through_the_scheduler_must_be_of_a_tier_they_hold_and_needs_the_tryouts_tab()
    {
        var marlow = await Elevated(Marlow, Elite);
        long Sessions() { using var db = Db(); return db.ExecuteScalar<long>("SELECT COUNT(*) FROM tryout_sessions;"); }

        // Their tier: a Tryouts session is made with it, as for an AGM.
        var theirs = (await Send(marlow, "/api/schedule", Tryout("Elite", "Elite tryout"))).GetProperty("event");
        Assert.Equal(1, Sessions());
        var session = theirs.GetProperty("tryoutSessionId").GetInt64();
        using (var db = Db()) Assert.Equal(Elite, db.ExecuteScalar<long>("SELECT tier_id FROM tryout_sessions WHERE session_id = @session;", new { session }));
        // And changed there: a new title renames the session.
        await Send(marlow, "/api/schedule", new { id = theirs.GetProperty("id").GetInt64(), kind = "tryout", title = "Elite, second look", firstDay = Day, start = "18:00", end = "19:00" });
        using (var db = Db()) Assert.Equal("Elite, second look", db.ExecuteScalar<string>("SELECT name FROM tryout_sessions WHERE session_id = @session;", new { session }));

        // Another tier: no session, no entry.
        await Refused(marlow.PostAsJsonAsync("/api/schedule", Tryout("Veteran")), NotTheirs);
        Assert.Equal(1, Sessions());

        // The GM's Veteran tryout: not changed, re-timed, deleted or brought back by them.
        var gms = (await Send(_gm, "/api/schedule", Tryout("Veteran", "Veteran tryout"))).GetProperty("event");
        var (gmsId, gmsSession) = (gms.GetProperty("id").GetInt64(), gms.GetProperty("tryoutSessionId").GetInt64());
        var before = Everything();
        await Refused(marlow.PostAsJsonAsync("/api/schedule", new { id = gmsId, kind = "tryout", title = "Mine now", firstDay = Day, start = "10:00", end = "11:00" }), NotTheirs);
        await Refused(marlow.PostAsync($"/api/schedule/{gmsId}/delete", null), NotTheirs);
        await Refused(marlow.PostAsync($"/api/schedule/{gmsId}/restore", null), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/schedule/tryout-time", new { sessionId = gmsSession, date = Day, start = "10:00", end = "11:00" }), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/schedule/tryout-time", new { sessionId = 99999, date = Day, start = "10:00", end = "11:00" }), NotTheirs);
        Assert.Equal(before, Everything());

        // "Change" in Tryouts is the Tryouts tab's, so it works with the Scheduler tab off.
        await Switch(true, new { scheduler = false });
        var retimed = await Send(marlow, "/api/schedule/tryout-time", new { sessionId = session, date = "2099-01-06", start = "17:00", end = "19:00" });
        Assert.Equal("2099-01-06", retimed.GetProperty("event").GetProperty("firstDay").GetString());

        // With the Tryouts tab off, no tryout is theirs to make or move, even of their tier.
        await Switch(true, new { scheduler = true, tryout = false });
        await Refused(marlow.PostAsJsonAsync("/api/schedule", Tryout("Elite")));
        await Refused(marlow.PostAsJsonAsync("/api/schedule", new { id = theirs.GetProperty("id").GetInt64(), kind = "tryout", title = "No", firstDay = Day, start = "18:00", end = "19:00" }), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/schedule/tryout-time", new { sessionId = session, date = Day, start = "17:00", end = "19:00" }), NotOpen);
        Assert.Equal(2, Sessions());
    }

    // ---- a profile's "invite to a tryout" ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_tryouts_still_to_come_are_listed_for_a_player_of_theirs_and_are_the_ones_of_their_tiers(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        Season(offSeason);
        await Send(_gm, "/api/schedule/tryout-time", new { sessionId = busy.EliteSession, date = Day, start = "17:00", end = "19:00" });
        await Send(_gm, "/api/schedule/tryout-time", new { sessionId = busy.VeteranSession, date = Day, start = "19:00", end = "21:00" });
        var marlow = await Elevated(Marlow, Elite);

        // The GM is offered both for anybody.
        Assert.Equal(2, (await Read(_gm, "/api/tryouts/upcoming?rscId=R7&name=Egret")).GetProperty("sessions").GetArrayLength());

        var egret = await Read(marlow, "/api/tryouts/upcoming?rscId=R7&name=Egret");
        Assert.Equal(["Elite tryout"], Named(egret.GetProperty("sessions"), "name"));
        Assert.False(egret.GetProperty("sessions")[0].GetProperty("in").GetBoolean());
        // Nothing of MMR is in this reply for anyone; of the Elite tryout it says what the GM's does.
        Assert.Empty(MmrSaid(egret));
        Assert.Equal((await Read(_gm, "/api/tryouts/upcoming?rscId=R7&name=Egret")).GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("name").GetString() == "Elite tryout").GetRawText(), egret.GetProperty("sessions")[0].GetRawText());
        // By name alone, when it is one pool player's.
        Assert.True((await Read(marlow, "/api/tryouts/upcoming?name=Kestrel")).GetProperty("sessions")[0].GetProperty("in").GetBoolean());

        // Another tier's player, by id or by name; a name that is nobody's; nobody at all.
        await Refused(marlow.GetAsync("/api/tryouts/upcoming?rscId=R2&name=Wren"), NotTheirs);
        await Refused(marlow.GetAsync("/api/tryouts/upcoming?name=Wren"), NotTheirs);
        await Refused(marlow.GetAsync("/api/tryouts/upcoming?name=Somebody%20Typed"), NotTheirs);
        await Refused(marlow.GetAsync("/api/tryouts/upcoming"), NotTheirs);

        await Switch(true, new { tryout = false });
        await Refused(marlow.GetAsync("/api/tryouts/upcoming?rscId=R7&name=Egret"), NotOpen);
    }

    // ---- the DND list ----

    private async Task<long> GmMarksDnd(string rscId, string name)
        => (await Send(_gm, "/api/dnd", new { rscId, name, reason = $"{name}: the GM said no." })).GetProperty("player").GetProperty("id").GetInt64();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_DND_list_shows_an_elevated_scout_the_players_of_their_tiers_and_lets_them_change_only_those(bool offSeason)
    {
        await BothTiersAreBusy();
        Season(offSeason);
        var wren = await GmMarksDnd("R2", "Wren");
        var egret = await GmMarksDnd("R7", "Egret");
        await Send(_gm, "/api/dnd", new { name = "Somebody Typed", reason = "No id, no tier." });
        var marlow = await Elevated(Marlow, Elite);

        // The GM's list has all three, with MMR.
        var gms = await Read(_gm, "/api/dnd");
        Assert.Equal(3, gms.GetProperty("players").GetArrayLength());
        Assert.NotEmpty(MmrSaid(gms));

        var theirs = await Read(marlow, "/api/dnd");
        Assert.Equal(["Egret"], Named(theirs.GetProperty("players"), "name"));
        Assert.Equal("Elite", theirs.GetProperty("players")[0].GetProperty("tier").GetString());
        Assert.Equal("Egret: the GM said no.", theirs.GetProperty("players")[0].GetProperty("reason").GetString());
        // Without MMR while the Off season box is checked. In season, Egret's entry is word for
        // word the one on the GM's list, MMR included.
        JsonElement GmsEntry(JsonElement list, string name) => list.GetProperty("players").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);
        async Task AsTheGmSeesIt(JsonElement player)
        {
            if (offSeason) { Assert.Empty(MmrSaid(player)); return; }
            Assert.Equal(GmsEntry(await Read(_gm, "/api/dnd"), player.GetProperty("name").GetString()!).GetRawText(), player.GetRawText());
            Assert.NotEmpty(MmrSaid(player));
        }
        await AsTheGmSeesIt(theirs.GetProperty("players")[0]);
        if (!offSeason) Assert.Equal(1450, theirs.GetProperty("players")[0].GetProperty("mmr").GetDouble());

        // Theirs to add to, reword, take off and put back, for a player of their tier.
        var added = await Send(marlow, "/api/dnd", new { rscId = "R3", name = "Avocet", reason = "Left two tryouts early." });
        await AsTheGmSeesIt(added.GetProperty("player"));
        Assert.Equal("Elite", added.GetProperty("player").GetProperty("tier").GetString());
        await AsTheGmSeesIt((await Send(marlow, $"/api/dnd/{egret}/reason", new { reason = "Still no." })).GetProperty("player"));
        await Send(marlow, $"/api/dnd/{egret}/remove");
        await AsTheGmSeesIt((await Send(marlow, $"/api/dnd/{egret}/restore")).GetProperty("player"));
        // By a typed name that is one pool player's, of their tier.
        await Send(marlow, "/api/dnd", new { name = "Dunlin", reason = "No." });

        // Not another tier's player, however they are named, nor a name with no player behind it.
        var before = Everything();
        await Refused(marlow.PostAsJsonAsync("/api/dnd", new { rscId = "R4", name = "Bittern", reason = "No." }), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/dnd", new { name = "Bittern", reason = "No." }), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/dnd", new { rscId = "R4", name = "Kestrel", reason = "No." }), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/dnd", new { name = "A Stranger", reason = "No." }), NotTheirs);
        await Refused(marlow.PostAsJsonAsync($"/api/dnd/{wren}/reason", new { reason = "Mine." }), NotTheirs);
        await Refused(marlow.PostAsync($"/api/dnd/{wren}/remove", null), NotTheirs);
        await Refused(marlow.PostAsync($"/api/dnd/{wren}/restore", null), NotTheirs);
        await Refused(marlow.PostAsync("/api/dnd/99999/remove", null), NotTheirs);
        Assert.Equal(before, Everything());

        // The list lives on the Longlist page.
        await Switch(true, new { longlist = false });
        await Refused(marlow.GetAsync("/api/dnd"), NotOpen);
        await Refused(marlow.PostAsJsonAsync("/api/dnd", new { rscId = "R1", name = "Kestrel", reason = "No." }), NotOpen);
        await Refused(marlow.PostAsync($"/api/dnd/{egret}/remove", null), NotOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tryouts_DND_call_is_an_elevated_scouts_to_make_or_take_back_only_for_a_player_of_their_tiers(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        Season(offSeason);
        var marlow = await Elevated(Marlow, Elite);
        long DndRows() { using var db = Db(); return db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_dnd WHERE removed_at IS NULL;"); }
        async Task<long> Seat(string name)
            => (await Rpc(_gm, "tryout.get", new { sessionId = busy.EliteSession })).GetProperty("participants").EnumerateArray()
                .Single(p => p.GetProperty("playerName").GetString() == name).GetProperty("seat").GetInt64();

        // Seated in their session by the GM, by a typed name: the hub links it to Wren, a
        // Veteran player. (Typed by them it is refused: Wren is not theirs to seat.)
        await Refused(Ask(marlow, "tryout.addPlayer", new { sessionId = busy.EliteSession, name = "Wren" }), NotTheirs);
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = busy.EliteSession, name = "Wren" });
        await Rpc(marlow, "tryout.addPlayer", new { sessionId = busy.EliteSession, name = "A Walk-on" });
        var (kestrel, wren, walkOn) = (await Seat("Kestrel"), await Seat("Wren"), await Seat("A Walk-on"));

        // Any other call on them is fine; DND would put a Veteran player on the franchise's list.
        await Rpc(marlow, "tryout.setVerdict", new { sessionId = busy.EliteSession, seat = wren, verdict = "pass" });
        await Refused(Ask(marlow, "tryout.setVerdict", new { sessionId = busy.EliteSession, seat = wren, verdict = "dnd", reason = "No." }), NotTheirs);
        await Refused(Ask(marlow, "tryout.setVerdict", new { sessionId = busy.EliteSession, seat = walkOn, verdict = "dnd", reason = "No." }), NotTheirs);
        Assert.Equal(0, DndRows());

        // Nor is the GM's DND call on that player theirs to take back.
        await Rpc(_gm, "tryout.setVerdict", new { sessionId = busy.EliteSession, seat = wren, verdict = "dnd", reason = "The GM's call." });
        Assert.Equal(1, DndRows());
        await Refused(Ask(marlow, "tryout.setVerdict", new { sessionId = busy.EliteSession, seat = wren, verdict = "pass" }), NotTheirs);
        Assert.Equal(1, DndRows());

        // A player of their tier: onto the list, and off it again.
        await Rpc(marlow, "tryout.setVerdict", new { sessionId = busy.EliteSession, seat = kestrel, verdict = "dnd", reason = "Raged at a teammate." });
        Assert.Equal(2, DndRows());
        Assert.Equal(["Kestrel"], Named((await Read(marlow, "/api/dnd")).GetProperty("players"), "name"));
        await Rpc(marlow, "tryout.setVerdict", new { sessionId = busy.EliteSession, seat = kestrel, verdict = "pass" });
        Assert.Equal(1, DndRows());
    }

    // ---- a longlist card: every scout's ratings, and Assign scout ----

    private void Sheet(long entryId, string scout, string name, long?[] r)
    {
        using var db = Db();
        db.Execute(
            """
            INSERT INTO scout_ratings (entry_id, scout, possession, def_rotations, off_rotations, personality, decision_making, note, updated_at)
            VALUES (@entryId, @scout, @p, @d, @o, @pe, @dm, NULL, '2026-12-02T15:00:00Z');
            """, new { entryId, scout, p = r[0], d = r[1], o = r[2], pe = r[3], dm = r[4] });
        LonglistRepository.NameScout(db, scout, name);
    }

    private static string KeyOf(JsonElement card, string name)
        => card.GetProperty("scouts").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name).GetProperty("key").GetString()!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_scouts_ratings_of_a_card_are_an_elevated_scouts_to_see_and_leave_out_only_for_a_player_of_their_tiers(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        Season(offSeason);
        foreach (var card in new[] { _kestrel, busy.WrenCard })
        {
            Sheet(card, "9001", "Mopsy", [7, 6, 8, 7, 6]);
            Sheet(card, "9002", "Ravenhook", [8, 7, 8, 8, 7]);
        }
        await Send(_gm, $"/api/longlist/{busy.WrenCard}/scouts/{KeyOf(await Read(_gm, $"/api/longlist/{busy.WrenCard}/scouts"), "Mopsy")}/leave-out", new { reason = "Too kind." });
        var marlow = await Elevated(Marlow, Elite);

        // The GM's card has the player's MMR on it.
        Assert.NotEmpty(MmrSaid(await Read(_gm, $"/api/longlist/{_kestrel}/scouts")));

        var theirs = await Read(marlow, $"/api/longlist/{_kestrel}/scouts");
        Assert.Equal(["Mopsy", "Ravenhook"], Named(theirs.GetProperty("scouts"), "name").Order().ToArray());
        Assert.Equal("Elite", theirs.GetProperty("tier").GetString());
        // Without the player's MMR while the Off season box is checked; in season with all the
        // GM's card says worked out from it, the same values in the same places.
        async Task AsTheGmSeesIt(JsonElement card)
        {
            if (offSeason) { Assert.Empty(MmrSaid(card)); return; }
            Assert.Equal(MmrOf(await Read(_gm, $"/api/longlist/{_kestrel}/scouts")), MmrOf(card));
            Assert.NotEmpty(MmrSaid(card));
        }
        await AsTheGmSeesIt(theirs);
        var key = KeyOf(theirs, "Mopsy");
        await AsTheGmSeesIt(await Send(marlow, $"/api/longlist/{_kestrel}/scouts/{key}/leave-out", new { reason = "One game only." }));
        await AsTheGmSeesIt(await Send(marlow, $"/api/longlist/{_kestrel}/scouts/{key}/reason", new { reason = "One game, lagging." }));
        // The cards with a rating left out: theirs, and not the Veteran card the GM marked.
        Assert.Equal([_kestrel.ToString()], Names(await Read(marlow, "/api/longlist/left-out")));
        Assert.Equal(2, Names(await Read(_gm, "/api/longlist/left-out")).Length);
        await AsTheGmSeesIt(await Send(marlow, $"/api/longlist/{_kestrel}/scouts/{key}/count-again"));

        // Another tier's card, and one that is not there, are refused alike and nothing changes.
        var wrenKey = KeyOf(await Read(_gm, $"/api/longlist/{busy.WrenCard}/scouts"), "Ravenhook");
        var before = Everything();
        foreach (var card in new[] { busy.WrenCard, 99999 })
        {
            await Refused(marlow.GetAsync($"/api/longlist/{card}/scouts"), NotTheirs);
            await Refused(marlow.PostAsJsonAsync($"/api/longlist/{card}/scouts/{wrenKey}/leave-out", new { reason = "x" }), NotTheirs);
            await Refused(marlow.PostAsJsonAsync($"/api/longlist/{card}/scouts/{wrenKey}/reason", new { reason = "x" }), NotTheirs);
            await Refused(marlow.PostAsync($"/api/longlist/{card}/scouts/{wrenKey}/count-again", null), NotTheirs);
        }
        Assert.Equal(before, Everything());

        await Switch(true, new { longlist = false });
        await Refused(marlow.GetAsync($"/api/longlist/{_kestrel}/scouts"), NotOpen);
        await Refused(marlow.GetAsync("/api/longlist/left-out"), NotOpen);
        await Refused(marlow.PostAsync($"/api/longlist/{_kestrel}/scouts/{key}/count-again", null), NotOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Assign_scout_is_an_elevated_scouts_to_use_only_on_a_card_of_their_tiers(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        Season(offSeason);
        var marlow = await Elevated(Marlow, Elite);
        await Joined(Dace, null, Elite, Veteran);

        var picker = await Read(marlow, $"/api/longlist/{_kestrel}/assign");
        Assert.Equal(["Dace"], ScoutsIn(picker));
        Assert.Equal("Elite", picker.GetProperty("tier").GetString());
        // The picker says nothing of MMR to anyone; theirs is the GM's own for that card.
        Assert.Empty(MmrSaid(picker));
        Assert.Equal((await Read(_gm, $"/api/longlist/{_kestrel}/assign")).GetRawText(), picker.GetRawText());
        var key = picker.GetProperty("scouts")[0].GetProperty("key").GetString();
        var given = await Send(marlow, $"/api/longlist/{_kestrel}/assign/{key}", new { on = true });
        Assert.True(given.GetProperty("scouts")[0].GetProperty("assigned").GetBoolean());
        Assert.Equal("Marlow", given.GetProperty("scouts")[0].GetProperty("byName").GetString());
        await Send(marlow, $"/api/longlist/{_kestrel}/assign/{key}", new { on = false });

        var wrenKey = (await Read(_gm, $"/api/longlist/{busy.WrenCard}/assign")).GetProperty("scouts")[0].GetProperty("key").GetString();
        var before = Everything();
        await Refused(marlow.GetAsync($"/api/longlist/{busy.WrenCard}/assign"), NotTheirs);
        await Refused(marlow.PostAsJsonAsync($"/api/longlist/{busy.WrenCard}/assign/{wrenKey}", new { on = true }), NotTheirs);
        await Refused(marlow.GetAsync("/api/longlist/99999/assign"), NotTheirs);
        Assert.Equal(before, Everything());

        await Switch(true, new { longlist = false });
        await Refused(marlow.GetAsync($"/api/longlist/{_kestrel}/assign"), NotOpen);
        await Refused(marlow.PostAsJsonAsync($"/api/longlist/{_kestrel}/assign/{key}", new { on = true }), NotOpen);
    }

    // ---- tracker links ----

    [Fact]
    public async Task Tracker_links_are_read_and_saved_by_an_elevated_scout_only_for_a_player_of_their_tiers()
    {
        var marlow = await Elevated(Marlow, Elite);
        const string link = "https://rocketleague.tracker.network/rocket-league/profile/steam/76561198000000001/overview";

        Assert.Equal(JsonValueKind.Null, (await Read(marlow, "/api/tracker-links/R1")).GetProperty("saved").ValueKind);
        await Send(marlow, "/api/tracker-link", new { rscId = "R1", url = link });
        var saved = await Read(marlow, "/api/tracker-links/R1");
        Assert.Equal(JsonValueKind.Object, saved.GetProperty("saved").ValueKind);
        Assert.Empty(MmrSaid(saved));

        await Send(_gm, "/api/tracker-link", new { rscId = "R2", url = link });
        var before = Everything();
        await Refused(marlow.GetAsync("/api/tracker-links/R2"), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/tracker-link", new { rscId = "R2", url = "" }), NotTheirs);
        await Refused(marlow.GetAsync("/api/tracker-links/NOBODY"), NotTheirs);
        Assert.Equal(before, Everything());

        // In the off season "their tiers" is the Rolling Tier List's say, here as everywhere.
        OffSeasonIs(true);
        TheRollingTierListSays(("R2", Elite));
        await Read(marlow, "/api/tracker-links/R2");
        await Refused(marlow.GetAsync("/api/tracker-links/R1"), NotTheirs);
        OffSeasonIs(false);

        // The links open from a profile on the Players page.
        await Switch(true, new { players = false });
        await Refused(marlow.GetAsync("/api/tracker-links/R1"), NotOpen);
        await Refused(marlow.PostAsJsonAsync("/api/tracker-link", new { rscId = "R1", url = "" }), NotOpen);
    }

    // ---- who is writing in a shared note ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_elevated_scout_holds_and_is_told_of_only_the_shared_notes_of_their_tiers_shortlists(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        Season(offSeason);
        var marlow = await Elevated(Marlow, Elite);
        var (elite, veteran) = ($"shortlist:{busy.EliteEntry}", $"shortlist:{busy.VeteranEntry}");

        // The GM is writing in three notes.
        foreach (var key in new[] { elite, veteran, "roster:R5" })
            Assert.True((await Send(_gm, "/api/note-locks/hold", new { key })).GetProperty("held").GetBoolean());
        Assert.Equal(3, Names((await Read(_gm, "/api/note-locks")).GetProperty("locks")).Length);

        // They are told of the one on their tier's shortlist: who by name, never by Discord id.
        var told = await Read(marlow, "/api/note-locks");
        Assert.Equal([elite], Names(told.GetProperty("locks")));
        Assert.Equal("Andrew", told.GetProperty("locks").GetProperty(elite).GetProperty("name").GetString());
        Assert.DoesNotContain(Gm.Id, told.GetRawText());
        Assert.Equal(Marlow.Id, told.GetProperty("me").GetString());

        // Held by the GM: not theirs to take, and saving over it is refused.
        var taken = await Send(marlow, "/api/note-locks/hold", new { key = elite });
        Assert.False(taken.GetProperty("held").GetBoolean());
        Assert.Equal("Andrew", taken.GetProperty("by").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Ask(marlow, "shortlist.setNotes", new { entryId = busy.EliteEntry, notes = "Mine." })).StatusCode);
        await Send(_gm, "/api/note-locks/release", new { key = elite });
        Assert.True((await Send(marlow, "/api/note-locks/hold", new { key = elite })).GetProperty("held").GetBoolean());
        await Rpc(marlow, "shortlist.setNotes", new { entryId = busy.EliteEntry, notes = "Mine." });

        // Another tier's shortlist, the franchise's own players' notes, a note that is not there.
        await Send(_gm, "/api/note-locks/release", new { key = veteran });
        await Refused(marlow.PostAsJsonAsync("/api/note-locks/hold", new { key = veteran }), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/note-locks/hold", new { key = "roster:R1" }), NotTheirs);
        await Refused(marlow.PostAsJsonAsync("/api/note-locks/hold", new { key = "shortlist:99999" }), NotTheirs);
        Assert.Equal(HttpStatusCode.BadRequest, (await marlow.PostAsJsonAsync("/api/note-locks/hold", new { key = "nonsense" })).StatusCode);
        Assert.Equal(["roster:R5", elite], Names((await Read(_gm, "/api/note-locks")).GetProperty("locks")).Order().ToArray());

        await Switch(true, new { roster = false });
        await Refused(marlow.GetAsync("/api/note-locks"), NotOpen);
        await Refused(marlow.PostAsJsonAsync("/api/note-locks/hold", new { key = elite }), NotOpen);
    }

    // ---- live events ----

    private static List<string> Heard(System.Threading.Channels.ChannelReader<string> lines)
    {
        var said = new List<string>();
        while (lines.TryRead(out var line)) said.Add(line);
        return said.Where(l => l.StartsWith("event: hub", StringComparison.Ordinal)).ToList();
    }

    [Fact]
    public void An_elevated_scouts_page_hears_that_something_changed_and_never_what()
    {
        var live = new LiveUpdates();
        var (staffId, staff) = live.Listen(() => LiveAudience.Staff);
        var (elevatedId, elevated) = live.Listen(() => LiveAudience.Elevated);
        var (scoutId, scout) = live.Listen(() => LiveAudience.None);
        var (brokenId, broken) = live.Listen(new Func<LiveAudience>(() => throw new InvalidOperationException("no database")));

        live.Publish("note.saved", new { key = "shortlist:42", note = "Wren is asking for 1480.", by = "111" });
        live.Publish("note.locks", new { locks = new Dictionary<string, object> { ["shortlist:42"] = new { id = "111", name = "Andrew" } } });
        live.Publish("longlist.changed", new { entryId = 42, change = "abc" });
        live.Publish("ratings.leftout", new { entryId = 42, change = "abc" });
        live.Publish("dnd.saved", new { });
        live.Publish("schedule.saved", new { });
        live.Publish("sync.started", new { trigger = "manual" });
        live.Publish("sync.progress", new { step = 2, totalSteps = 9, label = "Reading the Tier Maker", fraction = 0.2 });
        live.Publish("sync.finished", new { ran = true, warnings = new[] { "Off season: the Tier Maker could not be read." }, errors = new[] { "Contracts!A1" } });
        live.Publish("criteria.saved", new { rev = "r7" });
        live.Publish("server.restarting", new { version = "0.2.0" });
        live.Publish("branding.saved", new { });
        live.Publish("backdrop.saved", new { });
        live.Publish("updates.progress", new { stage = "downloading", fraction = 0.5, version = "0.2.0" });
        live.Publish("something.new", new { secret = "of any tier" });

        var whole = Heard(staff);
        Assert.Equal(15, whole.Count);
        Assert.Contains(whole, l => l.Contains("Wren is asking for 1480."));

        var theirs = Heard(elevated);
        // Every one they hear but two says nothing at all.
        string Empty(string name) => $"event: hub\ndata: {{\"event\":\"{name}\",\"payload\":{{}}}}\n\n";
        Assert.Equal(
        [
            Empty("note.saved"), Empty("note.locks"), Empty("longlist.changed"), Empty("ratings.leftout"), Empty("dnd.saved"),
            Empty("schedule.saved"), Empty("sync.started"), Empty("sync.progress"), Empty("sync.finished"),
            "event: hub\ndata: {\"event\":\"criteria.saved\",\"payload\":{\"rev\":\"r7\"}}\n\n",
            "event: hub\ndata: {\"event\":\"server.restarting\",\"payload\":{\"version\":\"0.2.0\"}}\n\n",
            Empty("branding.saved"), Empty("backdrop.saved"),
        ], theirs);

        Assert.Empty(Heard(scout));
        Assert.Empty(Heard(broken));   // a check that cannot be answered is nobody

        // What goes to everyone still does.
        live.Changed();
        live.BrandingChanged();
        Assert.True(elevated.TryRead(out var changed) && changed == "data: changed\n\n");
        Assert.True(scout.TryRead(out _));
        foreach (var id in new[] { staffId, elevatedId, scoutId, brokenId }) live.StopListening(id);
    }

    [Fact]
    public async Task Who_a_page_is_for_live_events_is_asked_of_its_login_as_each_event_is_sent()
    {
        var busy = await BothTiersAreBusy();
        await Elevated(Marlow, Elite);
        await Joined(Dace, null, Elite);
        string marlowsLogin;
        using (var db = Db())
        {
            marlowsLogin = Members.StartSession(db, Marlow.Id, "test");
            Assert.Equal(LiveAudience.Elevated, Members.AudienceOfSession(db, marlowsLogin));
            Assert.Equal(LiveAudience.Staff, Members.AudienceOfSession(db, Members.StartSession(db, Gm.Id, "test")));
            Assert.Equal(LiveAudience.None, Members.AudienceOfSession(db, Members.StartSession(db, Dace.Id, "test")));
            Assert.Equal(LiveAudience.None, Members.AudienceOfSession(db, "not-a-login"));
            Assert.Equal(LiveAudience.None, Members.AudienceOfSession(db, null));
            // Still not staff: nothing that asks "is this the GM or an AGM" lets them in.
            Assert.False(Members.IsStaffSession(db, marlowsLogin));
        }

        // The way /api/events listens: the server's own LiveUpdates, asked afresh each time.
        var live = _factory.Services.GetRequiredService<LiveUpdates>();
        var (id, lines) = live.Listen(() => { using var db = Db(); return Members.AudienceOfSession(db, marlowsLogin); });
        try
        {
            // The GM writes a note on the Veteran shortlist, marks a Veteran player DND and adds a tryout.
            await Rpc(_gm, "shortlist.setNotes", new { entryId = busy.VeteranEntry, notes = "Wren wants 1480 and a captaincy." });
            await Send(_gm, "/api/note-locks/hold", new { key = $"shortlist:{busy.VeteranEntry}" });
            await GmMarksDnd("R2", "Wren");
            await Send(_gm, "/api/schedule", Tryout("Veteran", "Veteran, closed session"));

            var heard = Heard(lines);
            Assert.Contains(heard, l => l.Contains("\"event\":\"note.saved\""));
            Assert.Contains(heard, l => l.Contains("\"event\":\"note.locks\""));
            Assert.Contains(heard, l => l.Contains("\"event\":\"dnd.saved\""));
            Assert.Contains(heard, l => l.Contains("\"event\":\"schedule.saved\""));
            Assert.All(heard, l => Assert.EndsWith("\"payload\":{}}\n\n", l));
            var all = string.Concat(heard);
            foreach (var secret in new[] { "1480", "captaincy", "Wren", "Andrew", Gm.Id, "shortlist:", "closed session" })
                Assert.DoesNotContain(secret, all);

            // Switched off, they are a scout: from the next event on they hear none.
            await Switch(false);
            await Send(_gm, "/api/schedule", new { kind = "other", title = "After", audience = "all", firstDay = Day });
            Assert.Empty(Heard(lines));
        }
        finally { live.StopListening(id); }
    }

    // ---- the browser: what the hub's page is told, and the scripts it is sent ----

    /// <summary>The pages the hub's page says are this person's, or null when it says nothing of the kind.</summary>
    private static async Task<string[]?> PagesSaid(HttpClient browser)
    {
        var page = await browser.GetStringAsync("/hub/");
        var meta = System.Text.RegularExpressions.Regex.Match(page, "<meta name=\"gmhub-access\" content=\"elevated\" data-tabs=\"([a-z,]*)\" data-hides-mmr=\"(?:true|false)\" />");
        if (!meta.Success)
        {
            Assert.DoesNotContain("gmhub-access", page);
            Assert.DoesNotContain("data-role=", page);
            Assert.DoesNotContain("web-elevated.css", page);
            return null;
        }
        Assert.Contains("<html lang=\"en\" data-role=\"elevated\"", page);
        Assert.Contains("styles/web-elevated.css", page);
        return meta.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public async Task The_hubs_page_tells_an_elevated_scout_their_pages_before_it_draws_and_tells_nobody_else_anything()
    {
        var marlow = await Elevated(Marlow, Veteran);
        var agm = await Joined(Dace, "agm");

        Assert.Equal(new[] { "draft", "longlist", "players", "roster", "scheduler", "tryout" }, (await PagesSaid(marlow))!.Order());
        Assert.Null(await PagesSaid(_gm));
        Assert.Null(await PagesSaid(agm));

        // A page switched off is gone from the list, so the sidebar never shows it.
        await Switch(true, new { roster = false, draft = false });
        Assert.Equal(new[] { "longlist", "players", "scheduler", "tryout" }, (await PagesSaid(marlow))!.Order());

        // Every page off: still an elevated scout's page, with none to open.
        await Switch(true, new { players = false, scheduler = false, longlist = false, tryout = false });
        Assert.Empty((await PagesSaid(marlow))!);

        // The role switched off: a scout again, and the page says nothing.
        await Switch(false);
        Assert.Null(await PagesSaid(marlow));
    }

    [Fact]
    public async Task The_hubs_page_is_an_elevated_scouts_for_a_GM_looking_as_one_and_the_GMs_again_after()
    {
        await Switch(true, new { draft = false });
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "elevated" });
        Assert.Equal(new[] { "longlist", "players", "roster", "scheduler", "tryout" }, (await PagesSaid(_gm))!.Order());

        await _gm.PostAsJsonAsync("/api/view-as", new { role = "" });
        Assert.Null(await PagesSaid(_gm));
    }

    private static async Task<string?> HidesMmrSaid(HttpClient browser)
    {
        var meta = System.Text.RegularExpressions.Regex.Match(await browser.GetStringAsync("/hub/"), "<meta name=\"gmhub-access\"[^>]* data-hides-mmr=\"([a-z]*)\" />");
        return meta.Success ? meta.Groups[1].Value : null;
    }

    [Fact]
    public async Task The_hubs_page_tells_an_elevated_scout_whether_MMR_is_hidden_from_them_and_tells_nobody_else()
    {
        var marlow = await Elevated(Marlow, Elite);
        var agm = await Joined(Dace, "agm");

        // In season: shown, as an AGM is. With the Off season box checked: hidden.
        Assert.Equal("false", await HidesMmrSaid(marlow));
        OffSeasonIs(true);
        Assert.Equal("true", await HidesMmrSaid(marlow));
        Assert.Null(await HidesMmrSaid(_gm));
        Assert.Null(await HidesMmrSaid(agm));
        // The GM looking as one is told what one is told.
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "elevated" });
        Assert.Equal("true", await HidesMmrSaid(_gm));
        OffSeasonIs(false);
        Assert.Equal("false", await HidesMmrSaid(_gm));
        Assert.Equal("false", await HidesMmrSaid(marlow));
    }

    [Fact]
    public async Task The_page_says_why_nobody_is_shown_before_the_rolling_tier_list_has_been_read()
        => Assert.Contains("The Rolling Tier List has not been read yet", await _gm.GetStringAsync("/hub/scripts/web-access.js"));

    [Fact]
    public async Task The_pages_hide_MMR_by_the_servers_one_answer_and_have_no_verdict_on_a_team_to_show()
    {
        // One place reads what the server wrote on the page, and marks the page for the layout rules.
        var access = await _gm.GetStringAsync("/hub/scripts/web-access.js");
        Assert.Contains("export const hidesMmr", access);
        Assert.Contains("dataset.hidesMmr === \"true\"", access);
        Assert.Contains("dataset.nommr", access);

        // The rules that take the MMR tracks out of a row apply only to a page so marked.
        var styles = await _gm.GetStringAsync("/hub/styles/web-elevated.css");
        Assert.Contains("html[data-nommr] .pl-line", styles);
        foreach (var rule in new[] { ".pl-line", ".pl-hit", ".df-row", ".ty-result", ".ph-mmr" })
            Assert.DoesNotMatch($@"html\[data-role=""elevated""\][^{{}}]*{System.Text.RegularExpressions.Regex.Escape(rule)}\b", styles);

        // Every script that leaves MMR out asks that one helper, and none words or draws a verdict.
        var scripts = new[] { "web-access", "roster", "teampane", "web-lists", "playertable", "players", "draft", "scouting", "longlist", "tryout", "web-dnd", "web-elevated" };
        foreach (var name in scripts)
        {
            var script = await _gm.GetStringAsync($"/hub/scripts/{name}.js");
            foreach (var gone in new[] { "FIT_SAYS", "fitWords", "fitChip", "ph-fit", ".fit", "over the cap", "fits under" })
                Assert.False(script.Contains(gone), $"{name}.js still has {gone}");
            if (name is not ("web-access" or "web-elevated")) Assert.Contains("hidesMmr()", script);
        }
        Assert.DoesNotContain("ph-fit", styles);
    }

    [Theory]
    [InlineData("playertable")]
    [InlineData("players")]
    [InlineData("draft")]
    [InlineData("scouting")]
    public async Task A_hub_script_the_server_wraps_keeps_everything_the_hubs_own_gives(string name)
    {
        var wrapper = await _gm.GetStringAsync($"/hub/scripts/{name}.js");
        var own = await _gm.GetAsync($"/hub/scripts/desk-{name}.js");

        // The wrapper hands on all of the hub's own script, which is still served under another name.
        Assert.Contains($"export * from \"./desk-{name}.js\";", wrapper);
        Assert.Contains("web-access.js", wrapper);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        var hubs = await own.Content.ReadAsStringAsync();
        Assert.DoesNotContain($"desk-{name}.js", hubs);
        Assert.Contains("export ", hubs);
    }

    // ---- what a review found, each closed ----

    private static Task<HttpResponseMessage> Raw(HttpClient browser, string json)
        => browser.PostAsync("/api/rpc", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    private static JsonElement Seated(JsonElement tryout, string name)
        => tryout.GetProperty("participants").EnumerateArray().Single(p => p.GetProperty("playerName").GetString() == name);

    /// <summary>
    /// A name typed into "add a player" is linked by the hub to the one pool player who has it.
    /// So a typed name is checked as that player: another tier's is refused like their id is,
    /// with nothing written (no seat, no longlist card even with the Longlist tab off, and the
    /// GM's invite of them to the next tryout left alone). A name the pool does not have is a guest.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_name_typed_into_a_tryout_that_is_another_tiers_player_is_not_seated_and_a_name_that_is_nobodys_is_a_guest(bool offSeason, bool longlistOff)
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        // The GM has Wagtail (Veteran) invited to the next tryout.
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = busy.VeteranSession, name = "Wagtail", rscId = "R6" });
        var wagtail = Seated(await Rpc(_gm, "tryout.get", new { sessionId = busy.VeteranSession }), "Wagtail").GetProperty("seat").GetInt64();
        Assert.True((await Rpc(_gm, "tryout.inviteNext", new { sessionId = busy.VeteranSession, seat = wagtail })).GetProperty("invited").GetBoolean());
        Season(offSeason);
        if (longlistOff) await Switch(true, new { longlist = false });
        var before = Everything();
        Assert.Contains("\"R6\"", before[before.IndexOf("server_tryout_invites", StringComparison.Ordinal)..]);

        foreach (var name in new[] { "Bittern", "bittern", " WAGTAIL ", "Wren" })
        {
            var reply = await Ask(marlow, "tryout.addPlayer", new { sessionId = busy.EliteSession, name });
            Assert.True(reply.StatusCode == HttpStatusCode.Forbidden, $"{name}: {(int)reply.StatusCode} {await reply.Content.ReadAsStringAsync()}");
            Assert.Equal(ElevatedHub.NotTheirs, (await Json(reply)).GetProperty("error").GetString());
        }
        Assert.Equal(before, Everything());
        Assert.Equal(["Kestrel", "Avocet"], Named((await Rpc(marlow, "tryout.get", new { sessionId = busy.EliteSession })).GetProperty("participants")));

        // A player of theirs by name is seated as that player; a name the pool has not got, as a guest.
        Assert.True((await Rpc(marlow, "tryout.addPlayer", new { sessionId = busy.EliteSession, name = "egret" })).GetProperty("ok").GetBoolean());
        Assert.True((await Rpc(marlow, "tryout.addPlayer", new { sessionId = busy.EliteSession, name = "A Guest" })).GetProperty("ok").GetBoolean());
        var open = await Rpc(marlow, "tryout.get", new { sessionId = busy.EliteSession });
        Assert.Equal("R7", Seated(open, "egret").GetProperty("rscId").GetString());
        Assert.Equal(JsonValueKind.Null, Seated(open, "A Guest").GetProperty("rscId").ValueKind);
    }

    /// <summary>
    /// Someone of another tier can still be sitting in a session of theirs (seated by the GM or
    /// an AGM). They are shown by name, with nothing the pool says of them, in season as out;
    /// their seat is theirs to note, give a round and call; and nothing about them outside the
    /// session is theirs: not "Invite to next" (which would also say whether they are DND), the
    /// longlist, a shortlist or the DND list.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Someone_of_another_tier_seated_in_their_tryout_is_shown_by_name_only_and_is_theirs_only_inside_the_session(bool offSeason)
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        await Rpc(_gm, "tryout.addPlayer", new { sessionId = busy.EliteSession, name = "Bittern", rscId = "R4" });
        // ...and the GM has them invited to the next tryout, from the Veteran session they were in.
        var there = Seated(await Rpc(_gm, "tryout.get", new { sessionId = busy.VeteranSession }), "Bittern").GetProperty("seat").GetInt64();
        Assert.True((await Rpc(_gm, "tryout.inviteNext", new { sessionId = busy.VeteranSession, seat = there })).GetProperty("invited").GetBoolean());
        Season(offSeason);

        var gms = Seated(await Rpc(_gm, "tryout.get", new { sessionId = busy.EliteSession }), "Bittern");
        Assert.Equal(1300, gms.GetProperty("mmr").GetDouble());
        Assert.Equal("Veteran", gms.GetProperty("poolTier").GetString());
        Assert.True(gms.GetProperty("invited").GetBoolean());

        var open = await Rpc(marlow, "tryout.get", new { sessionId = busy.EliteSession });
        Assert.Equal(["Kestrel", "Avocet", "Bittern"], Named(open.GetProperty("participants")));
        var theirs = Seated(open, "Bittern");
        foreach (var kept in new[] { "mmr", "keeperRound", "contractStatus", "poolTier" })
            Assert.True(theirs.GetProperty(kept).ValueKind == JsonValueKind.Null, $"{kept}: {theirs}");
        Assert.False(theirs.GetProperty("invited").GetBoolean());
        Assert.Empty(MmrSaid(theirs));
        // A player of theirs beside them is as ever: with their MMR in season.
        Assert.Equal(offSeason, Seated(open, "Kestrel").GetProperty("mmr").ValueKind == JsonValueKind.Null);
        Assert.Equal("Elite", Seated(open, "Kestrel").GetProperty("poolTier").GetString());

        var seat = theirs.GetProperty("seat").GetInt64();
        var before = Everything();
        async Task TurnedAway(string method, object args)
        {
            var reply = await Ask(marlow, method, args);
            Assert.True(reply.StatusCode == HttpStatusCode.Forbidden, $"{method}: {(int)reply.StatusCode} {await reply.Content.ReadAsStringAsync()}");
            Assert.Equal(ElevatedHub.NotTheirs, (await Json(reply)).GetProperty("error").GetString());
        }
        await TurnedAway("tryout.inviteNext", new { sessionId = busy.EliteSession, seat });
        await TurnedAway("tryout.inviteNext", new { sessionId = busy.EliteSession, seat, rscId = "R4", name = "Bittern" });
        await TurnedAway("tryout.inviteNext", new { sessionId = busy.EliteSession, seat, invited = false });
        await TurnedAway("tryout.toLonglist", new { sessionId = busy.EliteSession, seat });
        await TurnedAway("tryout.toShortlist", new { sessionId = busy.EliteSession, seat });
        await TurnedAway("tryout.setVerdict", new { sessionId = busy.EliteSession, seat, verdict = "dnd", reason = "Not for us at all." });
        Assert.Equal(before, Everything());

        // Inside the session the seat is theirs, as a guest's is.
        Assert.True((await Rpc(marlow, "tryout.setNote", new { sessionId = busy.EliteSession, seat, note = "Calm on the ball." })).GetProperty("ok").GetBoolean());
        Assert.True((await Rpc(marlow, "tryout.setRound", new { sessionId = busy.EliteSession, seat, round = 4 })).GetProperty("ok").GetBoolean());
        Assert.True((await Rpc(marlow, "tryout.setVerdict", new { sessionId = busy.EliteSession, seat, verdict = "pass" })).GetProperty("ok").GetBoolean());
        using (var db = Db())
            Assert.Equal(("Calm on the ball.", "pass", 4L), db.QuerySingle<(string, string, long)>(
                "SELECT note, verdict, target_round FROM tryout_participants WHERE session_id = @s AND seat = @seat;", new { s = busy.EliteSession, seat }));

        // "Invite to next" is refused in the same words once they are on the DND list: it does
        // not say which they are.
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsJsonAsync("/api/dnd", new { rscId = "R4", reason = "Toxic in comms." })).StatusCode);
        await TurnedAway("tryout.inviteNext", new { sessionId = busy.EliteSession, seat });
    }

    /// <summary>The draft board's "also ours" is listed by pick and then best MMR first. While
    /// MMR is hidden the last part is by name; a pick's round and number still come first.</summary>
    [Fact]
    public async Task In_the_off_season_the_draft_boards_also_ours_is_by_pick_and_then_by_name_not_by_MMR()
    {
        await BothTiersAreBusy();
        using (var db = Db())
            db.Execute(
                """
                INSERT INTO player_pool (rsc_id, player_name, franchise_name, team_name, tier_id, base_mmr, current_mmr, effective_mmr, keeper_round, count_round, contract_status, synced_at) VALUES
                    ('R9',  'Zebra',    @Franchise, 'Kirin', @Elite, 1600, 1600, 1605, 1, 1, 'Contract', 'now'),
                    ('R10', 'Aardvark', @Franchise, 'Kirin', @Elite, 1400, 1400, 1405, 6, 6, 'Contract', 'now'),
                    ('R11', 'Yak',      @Franchise, 'Kirin', @Elite, 1350, 1350, 1355, 6, 6, 'Contract', 'now');
                """, new { Elite, Franchise });
        var marlow = await Elevated(Marlow, Elite);

        // In season, the hub's order: best MMR first (Zebra 1600, Kite 1490, Aardvark 1400, Yak 1350).
        Season(off: false);
        Assert.Equal(["Zebra", "Kite", "Aardvark", "Yak"], Named((await Rpc(_gm, "draft.board", new { tierId = Elite })).GetProperty("oursOffList"), "name"));
        Assert.Equal(["Zebra", "Kite", "Aardvark", "Yak"], Named((await Rpc(marlow, "draft.board")).GetProperty("oursOffList"), "name"));

        Season(off: true);
        Assert.Equal(["Aardvark", "Kite", "Yak", "Zebra"], Named((await Rpc(marlow, "draft.board")).GetProperty("oursOffList"), "name"));

        // A pick's place in the draft is not anyone's MMR: it still comes first.
        Season(off: false);
        await Rpc(_gm, "invites.get", new { showAll = true });
        using (var db = Db())
            Assert.Equal(2, db.Execute("UPDATE draft_invites SET round = CASE rsc_id WHEN 'R11' THEN 1 ELSE 2 END, pick = 7 WHERE rsc_id IN ('R9', 'R11');"));
        Season(off: true);
        Assert.Equal(["Yak", "Zebra", "Aardvark", "Kite"], Named((await Rpc(marlow, "draft.board")).GetProperty("oursOffList"), "name"));
    }

    /// <summary>While tiers go by the Rolling Tier List, the Team Builder's "add a player" says
    /// each player's tier the list's way, and a team named beside a tier is not the other tier's.</summary>
    [Fact]
    public async Task In_the_off_season_the_team_builders_search_and_the_draft_say_the_rolling_tier_lists_tier_and_no_other_tiers_team()
    {
        await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite, Veteran);
        OffSeasonIs(true);
        // The list swaps the two signed players: Kite (the pool's Elite, on Kirin) is Veteran,
        // Wagtail (the pool's Veteran, on Kitsune) is Elite. Bittern moves up to Elite; Egret stays.
        TheRollingTierListSays(("R5", Veteran), ("R6", Elite), ("R4", Elite), ("R7", Elite));

        var found = (await Rpc(marlow, "shortlist.search", new { query = "itt", tierId = Elite })).GetProperty("results");
        Assert.Equal(["Bittern"], Named(found));
        Assert.Equal("Elite", found[0].GetProperty("tier").GetString());
        Assert.Equal(Elite, found[0].GetProperty("tierId").GetInt64());
        // (The GM's own search says the pool's.)
        Assert.Equal("Veteran", (await Rpc(_gm, "shortlist.search", new { query = "itt", tierId = Elite })).GetProperty("results")[0].GetProperty("tier").GetString());

        var picks = (await Rpc(marlow, "invites.get", new { showAll = true })).GetProperty("picks").EnumerateArray()
            .ToDictionary(p => p.GetProperty("playerName").GetString()!, p => (p.GetProperty("tier").GetString(), p.GetProperty("team").GetString()));
        Assert.Equal(("Veteran", null), picks["Kite"]);
        Assert.Equal(("Elite", null), picks["Wagtail"]);
        var ours = (await Rpc(marlow, "draft.board", new { tierId = Elite })).GetProperty("oursOffList");
        Assert.Equal(["Kite"], Named(ours, "name"));
        Assert.Equal("Veteran", ours[0].GetProperty("tierName").GetString());
        Assert.Equal(JsonValueKind.Null, ours[0].GetProperty("teamName").ValueKind);

        // Where the list and the pool agree, the team stays.
        TheRollingTierListSays(("R5", Elite), ("R6", Veteran));
        picks = (await Rpc(marlow, "invites.get", new { showAll = true })).GetProperty("picks").EnumerateArray()
            .ToDictionary(p => p.GetProperty("playerName").GetString()!, p => (p.GetProperty("tier").GetString(), p.GetProperty("team").GetString()));
        Assert.Equal(("Elite", "Kirin"), picks["Kite"]);
        Assert.Equal(("Veteran", "Kitsune"), picks["Wagtail"]);
        Assert.Equal("Kirin", (await Rpc(marlow, "draft.board", new { tierId = Elite })).GetProperty("oursOffList")[0].GetProperty("teamName").GetString());
    }

    /// <summary>
    /// The draft's replies carry the Invites page's settings and a count across the league. An
    /// elevated scout's board keeps what its Invite button writes the welcome from; the picks
    /// have none of the settings; the count is over the tiers they hold. With no tiers the hub
    /// is not asked about any tier at all, Legend (tier 0) included.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_draft_says_nothing_of_the_invites_pages_settings_or_of_the_whole_leagues_pool(bool offSeason)
    {
        await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        var dace = await Joined(Dace, "elevated");
        await Rpc(_gm, "invites.save", new { template = "Welcome {player} to {franchise}!", discordInvite = "https://discord.gg/shrine", gm = "Andrew", prefix = "SHR" });
        // A Legend team with something on its board: tier 0 is a real tier.
        using (var db = Db())
        {
            db.Execute("INSERT INTO teams (franchise_id, tier_id, name) VALUES (1, 0, 'Dragons');");
            db.Execute("INSERT INTO player_pool (rsc_id, player_name, franchise_name, team_name, tier_id, current_mmr, contract_status, synced_at) VALUES ('R20', 'Osprey', @Franchise, 'Dragons', 0, 1900, 'Contract', 'now'), ('R21', 'Merlin', NULL, NULL, 0, 1850, 'Draft Eligible', 'now');", new { Franchise });
        }
        Season(offSeason);

        // Draft eligible: Avocet (Elite), Bittern (Veteran), Merlin (Legend).
        var gms = await Rpc(_gm, "draft.board", new { tierId = Elite });
        Assert.Equal(3, gms.GetProperty("poolLeft").GetInt32());
        var board = await Rpc(marlow, "draft.board");
        Assert.Equal(1, board.GetProperty("poolLeft").GetInt32());
        // What the board's own Invite button fills the welcome in from, and nothing else.
        Assert.Equal(["template", "franchise", "prefix", "gm", "discordInvite"], Names(board.GetProperty("invite")));
        Assert.Equal(Names(gms), Names(board));

        var state = await Rpc(marlow, "invites.get", new { showAll = true });
        foreach (var setting in new[] { "template", "discordInvite", "gm", "prefix", "tags", "unknownTags" })
        {
            Assert.True((await Rpc(_gm, "invites.get", new { showAll = true })).TryGetProperty(setting, out _), setting);
            Assert.False(state.TryGetProperty(setting, out _), setting);
        }
        Assert.Equal(1, state.GetProperty("poolLeft").GetInt32());
        Assert.DoesNotContain("discord.gg", state.GetRawText());

        // No tiers: an empty board, and nothing of Legend's or the league's.
        var none = await Rpc(dace, "draft.board");
        Assert.Equal(["franchiseName", "tiers", "tierId", "rows", "oursOffList", "rest"], Names(none));
        Assert.Equal(JsonValueKind.Null, none.GetProperty("tierId").ValueKind);
        Assert.DoesNotContain("Osprey", none.GetRawText());
        Assert.DoesNotContain("discord.gg", none.GetRawText());
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(dace, "draft.board", new { tierId = 0 })).StatusCode);
        Assert.Equal(0, (await Rpc(dace, "invites.get", new { showAll = true })).GetProperty("poolLeft").GetInt32());
    }

    /// <summary>Reading the draft off the league's sheets is a sync (the GM's Google key, the
    /// whole pool, every tier's picks): never an elevated scout's, and their page does not ask.</summary>
    [Fact]
    public async Task Following_the_draft_off_the_leagues_sheets_is_never_an_elevated_scouts_and_their_page_does_not_ask_for_it()
    {
        var marlow = await Elevated(Marlow, Elite, Veteran);
        var before = Everything();

        foreach (var method in new[] { "invites.poll", "invites.pullBoard" })
        {
            Assert.Contains(method, GMHub.Server.Elevated.NeverMethods);
            Assert.DoesNotContain(method, GMHub.Server.Elevated.TabMethods.Keys);
            Assert.DoesNotContain(method, GMHub.Server.Elevated.ReadyMethods);
            var reply = await Ask(marlow, method, new { showAll = true });
            Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
            Assert.Equal("That is not open to elevated scouts.", (await Json(reply)).GetProperty("error").GetString());
        }
        Assert.Equal(before, Everything());

        // Their Draft page's "Refresh" and "Watch draft" read the board again without asking for either.
        var bridge = await _gm.GetStringAsync("/hub/scripts/bridge.js");
        Assert.Contains("if (ELEVATED && (method === \"invites.poll\" || method === \"invites.pullBoard\")) return { ok: true };", bridge);
        Assert.True(bridge.IndexOf("method === \"invites.poll\"", StringComparison.Ordinal) < bridge.IndexOf("fetch(\"/api/rpc\"", StringComparison.Ordinal));
        var draft = await _gm.GetStringAsync("/hub/scripts/draft.js");
        Assert.Contains("read this board again", draft);
        Assert.Contains("draft eligible in your tiers", draft);
    }

    /// <summary>A request that gives one name twice cannot be checked one way and read another:
    /// it is a bad request, answered as one, with nothing written.</summary>
    [Fact]
    public async Task A_request_that_gives_the_same_name_twice_is_a_bad_request_and_writes_nothing()
    {
        var busy = await BothTiersAreBusy();
        var marlow = await Elevated(Marlow, Elite);
        var (theirs, veteran) = (busy.EliteSession, busy.VeteranSession);
        var kestrel = Seated(await Rpc(marlow, "tryout.get", new { sessionId = theirs }), "Kestrel").GetProperty("seat").GetInt64();
        var before = Everything();

        foreach (var body in new[]
        {
            $"{{\"method\":\"tryout.setNote\",\"params\":{{\"sessionId\":{theirs},\"sessionId\":{veteran},\"seat\":0,\"note\":\"hacked\"}}}}",
            $"{{\"method\":\"tryout.setNote\",\"params\":{{\"sessionId\":{veteran},\"sessionId\":{theirs},\"seat\":0,\"note\":\"hacked\"}}}}",
            $"{{\"method\":\"tryout.addPlayer\",\"params\":{{\"sessionId\":{theirs},\"name\":\"A Guest\",\"name\":\"Bittern\"}}}}",
            "{\"method\":\"players.table\",\"params\":{\"a\":1,\"a\":2}}",
        })
        {
            var reply = await Raw(marlow, body);
            var text = await reply.Content.ReadAsStringAsync();
            Assert.True(reply.StatusCode == HttpStatusCode.BadRequest, $"{body} answered {(int)reply.StatusCode}: {text}");
            Assert.Equal(ElevatedHub.Malformed, JsonDocument.Parse(text).RootElement.GetProperty("error").GetString());
        }
        Assert.Equal(before, Everything());
        // The same request said once is answered as ever.
        Assert.Equal(HttpStatusCode.OK, (await Raw(marlow, $"{{\"method\":\"tryout.setNote\",\"params\":{{\"sessionId\":{theirs},\"seat\":{kestrel},\"note\":\"Fine.\"}}}}")).StatusCode);
    }

    /// <summary>The Rolling Tier List can name someone the player pool does not have. Such an
    /// id has a tier and no player behind it: it is not carded, under any name.</summary>
    [Fact]
    public async Task In_the_off_season_an_id_the_rolling_tier_list_has_and_the_pool_does_not_is_not_put_on_the_longlist()
    {
        var marlow = await Elevated(Marlow, Elite);
        OffSeasonIs(true);
        TheRollingTierListSays(("R2", Elite), ("R99", Elite));
        var before = Everything();

        foreach (var name in new[] { "Bittern", "Kestrel", "Anyone At All" })
        {
            var reply = await Ask(marlow, "longlist.add", new { playerName = name, rscId = "R99" });
            Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
            Assert.Equal(ElevatedHub.NotTheirs, (await Json(reply)).GetProperty("error").GetString());
        }
        Assert.Equal(before, Everything());

        // A pool player the list puts in their tier is theirs to add, by id or by name.
        Assert.Equal(HttpStatusCode.OK, (await Ask(marlow, "longlist.add", new { playerName = "Wren" })).StatusCode);
        using var db = Db();
        Assert.Equal(1, db.ExecuteScalar<long>("SELECT COUNT(*) FROM longlist_entries WHERE rsc_id = 'R2';"));
    }

    /// <summary>When the GM checks or unchecks "Off season", an elevated scout's open page is
    /// drawn for the old answer. It asks again after the sync that follows, and loads itself
    /// afresh if the answer changed: only theirs, and never while they are typing.</summary>
    [Fact]
    public async Task An_elevated_scouts_open_page_loads_itself_again_when_whether_MMR_is_hidden_changes_and_waits_for_typing_to_stop()
    {
        var access = await _gm.GetStringAsync("/hub/scripts/web-access.js");

        // Asked again when a sync finishes and when the connection comes back...
        Assert.Contains("bridge.on(\"sync.finished\", ask);", access);
        Assert.Contains(".then(drawnAsBefore).then(say)", access);
        // ...compared with what the page was drawn with, for an elevated scout's reply only...
        Assert.Contains("me.role === \"elevated\" && typeof me.hidesMmr === \"boolean\" && me.hidesMmr !== HIDES_MMR", access);
        Assert.Contains("window.location.reload()", access);
        // ...and held back while the cursor is in a box, until it is left.
        Assert.Contains("if (!typingIn()) { reloading = true; window.location.reload(); return; }", access);
        Assert.Contains("document.addEventListener(\"focusout\"", access);
        Assert.Contains("el.tagName === \"TEXTAREA\"", access);
        // All of it inside the part of the script that runs for an elevated scout alone.
        Assert.True(access.IndexOf("if (ELEVATED) {", StringComparison.Ordinal) < access.IndexOf("const reloadWhenLeft", StringComparison.Ordinal));

        // The answer it compares is the one the server gives them at /api/me.
        var marlow = await Elevated(Marlow, Elite);
        Assert.False((await Me(marlow)).GetProperty("hidesMmr").GetBoolean());
        OffSeasonIs(true);
        Assert.True((await Me(marlow)).GetProperty("hidesMmr").GetBoolean());
    }

    [Fact]
    public async Task The_elevated_scouts_scripts_and_styles_are_served()
    {
        Assert.Contains("mountElevatedSettings", await _gm.GetStringAsync("/hub/scripts/web-elevated.js"));
        Assert.Contains("html[data-role=\"elevated\"]", await _gm.GetStringAsync("/hub/styles/web-elevated.css"));

        // Team Builder's own script is the server's, with what the team pane takes from it.
        var roster = await _gm.GetStringAsync("/hub/scripts/roster.js");
        Assert.Contains("web-access.js", roster);
        foreach (var name in new[] { "fmt", "escapeHtml", "capState", "refreshRailCounts", "PLANNED_SLOTS" })
            Assert.Matches($@"export (async )?(function|const|let) {name}\b|export \{{[^}}]*\b{name}\b", roster);
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }

    // ---- Off season tiers: the GM gives the franchise a tier, or takes one away ----

    private Task<HttpResponseMessage> SetTier(HttpClient browser, long tierId, bool on, string? teamName = null)
        => browser.PostAsJsonAsync("/api/offseason-tiers", new { tierId, on, teamName });

    private static List<long> TierIds(JsonElement reply)
        => reply.GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("tierId").GetInt64()).ToList();

    [Fact]
    public async Task In_the_off_season_the_GM_gives_the_franchise_a_tier_it_had_no_team_in_and_every_page_has_it()
    {
        OffSeasonIs(true);
        const long Legend = 0;

        // A new tier needs its team's name.
        Assert.Equal(HttpStatusCode.BadRequest, (await SetTier(_gm, Legend, true)).StatusCode);
        var saved = await Json(await SetTier(_gm, Legend, true, "  Dragons "));
        var legend = saved.GetProperty("tiers").EnumerateArray().Single(t => t.GetProperty("id").GetInt64() == Legend);
        Assert.True(legend.GetProperty("on").GetBoolean());
        Assert.Equal("Dragons", legend.GetProperty("teamName").GetString());
        Assert.Equal("added", legend.GetProperty("how").GetString());

        // The Team Builder, Tryouts and the Draft list it, and a scout can be given it.
        Assert.Equal([Legend, Elite, Veteran], (await Rpc(_gm, "roster.get")).GetProperty("view").GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("tierId").GetInt64()));
        Assert.Equal([Legend, Elite, Veteran], TierIds(await Rpc(_gm, "tryout.get")));
        Assert.Equal([Legend, Elite, Veteran], TierIds(await Rpc(_gm, "draft.board")));
        using (var db = Db()) Assert.True(Team.SetTier(db, "111", Legend, true));

        // Taken away again with nothing written to it, it goes as it came.
        Assert.True((await SetTier(_gm, Legend, false)).IsSuccessStatusCode);
        using (var db = Db())
        {
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM teams WHERE franchise_id = 1 AND tier_id = 0;"));
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_offseason_tiers;"));
        }
    }

    [Fact]
    public async Task A_tier_taken_from_the_franchise_is_hidden_on_every_page_deleted_nowhere_and_back_when_given_again_or_in_season()
    {
        OffSeasonIs(true);
        Assert.True((await SetTier(_gm, Elite, false)).IsSuccessStatusCode);

        Assert.Equal([Veteran], (await Rpc(_gm, "roster.get")).GetProperty("view").GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("tierId").GetInt64()));
        Assert.Equal([Veteran], TierIds(await Rpc(_gm, "tryout.get")));
        // The draft board does not open on it, asked for by name or not.
        foreach (var args in new object[] { new { }, new { tierId = Elite } })
        {
            var board = await Rpc(_gm, "draft.board", args);
            Assert.Equal([Veteran], TierIds(board));
            Assert.Equal(Veteran, board.GetProperty("tierId").GetInt64());
        }
        using (var db = Db())
        {
            Assert.Equal([Veteran], Team.FranchiseTiers(db).Select(t => t.Id));
            Assert.False(Team.SetTier(db, "111", Elite, true));
            Assert.Equal("Kirin", db.ExecuteScalar<string>("SELECT name FROM teams WHERE franchise_id = 1 AND tier_id = @Elite;", new { Elite }));
        }

        // Given again: its own team, with no name asked for.
        Assert.True((await SetTier(_gm, Elite, true)).IsSuccessStatusCode);
        Assert.Equal([Elite, Veteran], TierIds(await Rpc(_gm, "tryout.get")));

        // Hidden, then out of the off season: the sheets say what the franchise has.
        Assert.True((await SetTier(_gm, Elite, false)).IsSuccessStatusCode);
        OffSeasonIs(false);
        Assert.Equal([Elite, Veteran], TierIds(await Rpc(_gm, "tryout.get")));
        OffSeason.Apply($"Data Source={Path.Combine(_dataDir, "gmhub-server.db")}", tierMakerOutdated: true, contractsJustRead: true);
        using (var db = Db()) Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_offseason_tiers;"));
    }

    [Fact]
    public async Task Off_season_tiers_are_the_GMs_to_change_only_in_the_off_season_and_a_team_with_something_written_to_it_is_hidden_not_deleted()
    {
        const long Legend = 0;
        OffSeasonIs(false);
        var refused = await SetTier(_gm, Legend, true, "Dragons");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Off season", await refused.Content.ReadAsStringAsync());

        OffSeasonIs(true);
        var agm = await Joined(Marlow, "agm");
        Assert.Equal(HttpStatusCode.Forbidden, (await SetTier(agm, Legend, true, "Dragons")).StatusCode);
        var seen = await Json(await agm.GetAsync("/api/offseason-tiers"));
        Assert.False(seen.GetProperty("mayChange").GetBoolean());
        Assert.True((await Json(await _gm.GetAsync("/api/offseason-tiers"))).GetProperty("mayChange").GetBoolean());
        var scout = await Joined(Dace);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/offseason-tiers")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetTier(_gm, 99, true, "Nowhere")).StatusCode);

        // The sync has since given the added team a cap: taking the tier away hides it.
        Assert.True((await SetTier(_gm, Legend, true, "Dragons")).IsSuccessStatusCode);
        using (var db = Db())
            db.Execute("INSERT INTO team_caps (team_id, season, cap, remaining_mmr, synced_at) SELECT team_id, 'S28', 100, 100, 'now' FROM teams WHERE franchise_id = 1 AND tier_id = 0;");
        Assert.True((await SetTier(_gm, Legend, false)).IsSuccessStatusCode);
        using (var db = Db())
        {
            Assert.Equal(1, db.ExecuteScalar<long>("SELECT COUNT(*) FROM teams WHERE franchise_id = 1 AND tier_id = 0;"));
            Assert.Equal("hidden", db.ExecuteScalar<string>("SELECT how FROM server_offseason_tiers WHERE tier_id = 0;"));
        }
        Assert.Equal([Elite, Veteran], TierIds(await Rpc(_gm, "tryout.get")));
    }

    private sealed class StubNotes : IReleaseNotes
    {
        public Task<string?> NotesForAsync(string version, CancellationToken ct = default) => Task.FromResult<string?>("### New\n- A thing.");
    }
}
