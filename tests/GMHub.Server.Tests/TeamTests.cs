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
/// The Team page's rules, through the real server: scout links, accepting people, roles,
/// tiers, and the GM's "View as". Most of these are about what someone must NOT be able to
/// do, because that is the part a page cannot be trusted with.
/// </summary>
[Collection("server")]
public sealed class TeamTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const long Elite = 3, Veteran = 4, Amateur = 9;   // the hub's own tier ids

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_team_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public TeamTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.AddSingleton<IDiscord>(_discord)));

        // The first person to sign in owns the server. Their franchise plays in two tiers.
        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();
        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', 'The Shrine');");
        db.Execute("INSERT INTO franchises (franchise_id, franchise_name) VALUES (1, 'The Shrine'), (2, 'Krakens');");
        db.Execute("INSERT INTO teams (franchise_id, tier_id, name) VALUES (1, @Elite, 'Kirin'), (1, @Veteran, 'Kitsune'), (2, @Amateur, 'Squid');",
            new { Elite, Veteran, Amateur });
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

    /// <summary>Logs in with Discord, optionally having arrived by a scout link.</summary>
    private async Task<HttpResponseMessage> SignIn(HttpClient browser, DiscordUser user, string? invite = null)
    {
        var toDiscord = await browser.GetAsync("/auth/discord/start" + (invite is null ? "" : $"?invite={invite}"));
        var state = System.Web.HttpUtility.ParseQueryString(toDiscord.Headers.Location!.Query)["state"];
        _discord.NextUser = user;
        return await browser.GetAsync($"/auth/discord/callback?code=a-code&state={Uri.EscapeDataString(state!)}");
    }

    private async Task<string> NewLink()
        => (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString()!;

    /// <summary>A new person who has used a scout link and been accepted.</summary>
    private async Task<HttpClient> Joined(DiscordUser user, string? role = null)
    {
        var browser = Browser();
        await SignIn(browser, user, await NewLink());
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync($"/api/team/members/{user.Id}/accept", null)).StatusCode);
        if (role is not null) await _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/role", new { role });
        return browser;
    }

    private static async Task<JsonElement> Me(HttpClient browser) => await Json(await browser.GetAsync("/api/me"));

    // ---- joining ----

    [Fact]
    public async Task SomeoneUsingAScoutLink_WaitsAndSeesNothing_UntilTheGmAcceptsThem()
    {
        var link = await NewLink();
        var scout = Browser();

        // Opening the link does not spend it.
        Assert.Equal(HttpStatusCode.OK, (await scout.GetAsync($"/join/{link}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn(scout, Dace, link)).StatusCode);

        var waiting = await Me(scout);
        Assert.Equal("pending", waiting.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, waiting.GetProperty("franchise").ValueKind);
        Assert.Equal(JsonValueKind.Null, waiting.GetProperty("canScout").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/team")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await scout.GetAsync("/api/sync/status")).StatusCode);

        // The GM sees them waiting, and the link is gone from the list.
        var team = await Json(await _gm.GetAsync("/api/team"));
        Assert.Equal("Dace", team.GetProperty("pending")[0].GetProperty("name").GetString());
        Assert.Equal(0, team.GetProperty("invites").GetArrayLength());
        Assert.Equal(1, team.GetProperty("members").GetArrayLength());

        await _gm.PostAsync("/api/team/members/333/accept", null);

        // Accepted: a scout, with nobody to scout until someone gives them a tier.
        var accepted = await Me(scout);
        Assert.Equal("active", accepted.GetProperty("status").GetString());
        Assert.Equal("scout", accepted.GetProperty("role").GetString());
        Assert.False(accepted.GetProperty("canScout").GetBoolean());
    }

    [Fact]
    public async Task AScoutLinkWorksOnce()
    {
        var link = await NewLink();
        await SignIn(Browser(), Dace, link);

        var second = Browser();
        var refused = await SignIn(second, Marlow, link);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);   // a page saying no, not a login
        Assert.Contains("already been used", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/me")).StatusCode);
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_members WHERE discord_id = '222';"));
    }

    [Fact]
    public async Task AScoutLinkThatHasRunOut_LetsNobodyIn()
    {
        var link = await NewLink();
        using (var db = Db())
            db.Execute("UPDATE server_invites SET expires_at = @past;", new { past = DateTime.UtcNow.AddMinutes(-1).ToString("O") });

        var late = Browser();
        Assert.Contains("run out", await (await late.GetAsync($"/join/{link}")).Content.ReadAsStringAsync());
        await SignIn(late, Dace, link);

        Assert.Equal(HttpStatusCode.Unauthorized, (await late.GetAsync("/api/me")).StatusCode);
        // And the server has forgotten it.
        Assert.Equal(0, (await Json(await _gm.GetAsync("/api/team"))).GetProperty("invites").GetArrayLength());
    }

    [Fact]
    public async Task ADeletedLinkNoLongerWorks()
    {
        var link = await NewLink();
        await _gm.PostAsJsonAsync("/api/team/invites/delete", new { code = link });

        var browser = Browser();
        await SignIn(browser, Dace, link);

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task SomeoneAlreadyOnTheTeam_DoesNotSpendALinkByOpeningIt()
    {
        await Joined(Dace);
        var link = await NewLink();

        await SignIn(Browser(), Dace, link);

        Assert.Equal(1, (await Json(await _gm.GetAsync("/api/team"))).GetProperty("invites").GetArrayLength());
    }

    [Fact]
    public async Task DecliningSomeone_EndsTheirLogin()
    {
        var scout = Browser();
        await SignIn(scout, Dace, await NewLink());

        await _gm.PostAsync("/api/team/members/333/remove", null);

        Assert.Equal(HttpStatusCode.Unauthorized, (await scout.GetAsync("/api/me")).StatusCode);
    }

    // ---- who may do what ----

    [Fact]
    public async Task OnlyTheGmManagesTheTeam()
    {
        var agm = await Joined(Marlow, "agm");
        var scout = await Joined(Dace);
        var waiting = Browser();
        await SignIn(waiting, new DiscordUser("444", "Wren"), await NewLink());

        foreach (var other in new[] { agm, scout })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync("/api/team/invites", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync("/api/team/members/444/accept", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync("/api/team/members/333/remove", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync("/api/team/members/333/role", new { role = "agm" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync("/api/view-as", new { role = "scout" })).StatusCode);
        }

        // A scout cannot see the team at all. An AGM can, without the GM's lists.
        Assert.Equal(HttpStatusCode.Forbidden, (await scout.GetAsync("/api/team")).StatusCode);
        var asAgm = await Json(await agm.GetAsync("/api/team"));
        Assert.False(asAgm.GetProperty("canManage").GetBoolean());
        Assert.Equal(JsonValueKind.Null, asAgm.GetProperty("pending").ValueKind);
        Assert.Equal(JsonValueKind.Null, asAgm.GetProperty("invites").ValueKind);

        // Nothing above went through.
        using var db = Db();
        Assert.Equal("pending", db.ExecuteScalar<string>("SELECT status FROM server_members WHERE discord_id = '444';"));
        Assert.Equal("scout", db.ExecuteScalar<string>("SELECT role FROM server_members WHERE discord_id = '333';"));
    }

    [Fact]
    public async Task TheGmCannotBeRemovedOrDemoted()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.PostAsync("/api/team/members/111/remove", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync("/api/team/members/111/role", new { role = "scout" })).StatusCode);
        Assert.Equal("gm", (await Me(_gm)).GetProperty("role").GetString());
    }

    [Fact]
    public async Task NobodyCanBeMadeASecondGm()
    {
        await Joined(Dace);

        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync("/api/team/members/333/role", new { role = "gm" })).StatusCode);
    }

    [Fact]
    public async Task MembersAreListedGmThenAgmsThenScouts()
    {
        await Joined(Dace);
        await Joined(Marlow);
        await _gm.PostAsJsonAsync("/api/team/members/222/role", new { role = "agm" });

        var names = (await Json(await _gm.GetAsync("/api/team"))).GetProperty("members")
            .EnumerateArray().Select(m => m.GetProperty("name").GetString()).ToArray();

        Assert.Equal(["Andrew", "Marlow", "Dace"], names);
    }

    [Fact]
    public async Task RemovingAMember_EndsTheirLogin()
    {
        var scout = await Joined(Dace);
        Assert.Equal(HttpStatusCode.OK, (await scout.GetAsync("/api/me")).StatusCode);

        await _gm.PostAsync("/api/team/members/333/remove", null);

        Assert.Equal(HttpStatusCode.Unauthorized, (await scout.GetAsync("/api/me")).StatusCode);
    }

    // ---- tiers ----

    [Fact]
    public async Task AScoutIsGivenTiers_AndIsToldOnlyThatTheyHaveSomeoneToScout()
    {
        var scout = await Joined(Dace);

        var team = await Json(await _gm.GetAsync("/api/team"));
        Assert.Equal(["Elite", "Veteran"], team.GetProperty("tiers").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray());

        await _gm.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Veteran, on = true });
        Assert.Equal([Veteran], await TiersGiven("333"));
        var told = await Me(scout);
        Assert.True(told.GetProperty("canScout").GetBoolean());
        // A scout is never told which tier, or shown the word at all.
        Assert.DoesNotContain("tier", told.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Veteran", told.GetRawText());

        await _gm.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Veteran, on = false });
        Assert.Empty(await TiersGiven("333"));
        Assert.False((await Me(scout)).GetProperty("canScout").GetBoolean());
    }

    /// <summary>The tiers a member has been given, as the GM's Team page is told them.</summary>
    private async Task<long[]> TiersGiven(string memberId) => (await Json(await _gm.GetAsync("/api/team")))
        .GetProperty("members").EnumerateArray().Single(m => m.GetProperty("id").GetString() == memberId)
        .GetProperty("tiers").EnumerateArray().Select(t => t.GetInt64()).ToArray();

    [Fact]
    public async Task OnlyTheFranchisesOwnTiersCanBeAssigned()
    {
        await Joined(Dace);

        var refused = await _gm.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Amateur, on = true });

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var db = Db();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_scout_tiers;"));
    }

    [Fact]
    public async Task AnAgmCanAssignTiers_AScoutCannot()
    {
        var agm = await Joined(Marlow, "agm");
        var scout = await Joined(Dace);

        Assert.Equal(HttpStatusCode.Forbidden, (await scout.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Elite, on = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agm.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Elite, on = true })).StatusCode);

        Assert.Equal([Elite], await TiersGiven("333"));
    }

    // ---- the web address ----

    [Fact]
    public async Task ScoutLinksAreBuiltFromTheAddressTheGmGives()
    {
        var saved = await _gm.PostAsJsonAsync("/api/team/address", new { address = "shrine.example.com" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var made = await Json(await _gm.PostAsync("/api/team/invites", null));
        Assert.StartsWith("https://shrine.example.com/join/", made.GetProperty("link").GetString());

        var server = (await Json(await _gm.GetAsync("/api/team"))).GetProperty("server");
        Assert.Equal("https://shrine.example.com", server.GetProperty("addressGiven").GetString());
        Assert.False(server.GetProperty("addressIsThisComputer").GetBoolean());
    }

    [Fact]
    public async Task WithNoAddressGiven_TheGmIsToldLinksOnlyWorkOnThisComputer()
    {
        var server = (await Json(await _gm.GetAsync("/api/team"))).GetProperty("server");
        Assert.True(server.GetProperty("addressIsThisComputer").GetBoolean());
    }

    [Fact]
    public async Task TheWebAddressIsTheGmsToSet_AndABadOneIsRefused()
    {
        var agm = await Joined(Marlow, "agm");
        Assert.Equal(HttpStatusCode.Forbidden, (await agm.PostAsJsonAsync("/api/team/address", new { address = "evil.example.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync("/api/team/address", new { address = "http://shrine.example.com" })).StatusCode);
    }

    // Behind a tunnel the server is reached over plain http on its last hop. It must still
    // describe itself as https, or the relay has nowhere it may send the sign-in back to.
    [Fact]
    public async Task BehindATunnel_WithNoAddressGiven_TheServerStillSaysItsAddressIsSecure()
    {
        var browser = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, BaseAddress = new Uri("http://shrine.example.com"),
        });

        var toDiscord = await browser.GetAsync("/auth/discord/start");
        var query = System.Web.HttpUtility.ParseQueryString(toDiscord.Headers.Location!.Query);

        Assert.Equal("https://shrine.example.com", AddressAndRelayTests.Unpack(query["state"]!));
    }

    [Fact]
    public async Task ASignInOnAnyOtherAddress_GoesByTheRelay_AndSaysWhereToComeBack()
    {
        await _gm.PostAsJsonAsync("/api/team/address", new { address = "shrine.example.com" });
        var browser = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, BaseAddress = new Uri("http://shrine.example.com"),
        });

        var toDiscord = await browser.GetAsync("/auth/discord/start");
        var query = System.Web.HttpUtility.ParseQueryString(toDiscord.Headers.Location!.Query);

        // Out by the relay, which sends the browser on to Discord itself. It is given the two
        // values of this login and nothing else: no address it could be told to send people to.
        Assert.StartsWith(Discord.Relay + "?", toDiscord.Headers.Location!.AbsoluteUri);
        Assert.Equal(new[] { "start", "state", "code_challenge" }, query.AllKeys);
        Assert.Equal("1", query["start"]);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", query["code_challenge"]!);
        // The GM's own spelling of the address, https and all, though the test server saw http.
        Assert.Equal("https://shrine.example.com", AddressAndRelayTests.Unpack(query["state"]!));
    }

    // The one address Discord lists directly needs nothing in between, on the way out either.
    [Fact]
    public async Task ASignInOnTheServersOwnComputer_GoesStraightToDiscord_AndAsksEveryTime()
    {
        var browser = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, BaseAddress = new Uri("http://localhost:5080"),
        });

        var toDiscord = await browser.GetAsync("/auth/discord/start");
        var query = System.Web.HttpUtility.ParseQueryString(toDiscord.Headers.Location!.Query);

        Assert.StartsWith("https://discord.com/oauth2/authorize?", toDiscord.Headers.Location!.AbsoluteUri);
        Assert.Equal("http://localhost:5080/auth/discord/callback", query["redirect_uri"]);
        Assert.Equal("consent", query["prompt"]);
        // Nothing to tell a relay, so the state is the random part alone.
        Assert.DoesNotContain(".", query["state"]!);
    }

    // The reply comes back exactly as it always has: the relay passes on the code and the
    // state it was given, and the state is the very one this server sent out by the relay.
    [Fact]
    public async Task ASignInThatWentOutByTheRelay_IsFinishedByTheSameStateComingBack()
    {
        var browser = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, BaseAddress = new Uri("http://shrine.example.com"),
        });
        browser.DefaultRequestHeaders.Add("X-GMHub-Request", "1");

        var toRelay = await browser.GetAsync("/auth/discord/start");
        var state = System.Web.HttpUtility.ParseQueryString(toRelay.Headers.Location!.Query)["state"]!;
        _discord.NextUser = Gm;
        var back = await browser.GetAsync($"/auth/discord/callback?code=a-code&state={Uri.EscapeDataString(state)}");

        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.Equal("/", back.Headers.Location!.OriginalString);
        // And only once.
        var again = await browser.GetAsync($"/auth/discord/callback?code=a-code&state={Uri.EscapeDataString(state)}");
        Assert.NotEqual(HttpStatusCode.Redirect, again.StatusCode);
    }

    [Fact]
    public async Task AScoutMadeAnAgmAndBack_KeepsTheirTiers()
    {
        var scout = await Joined(Dace);
        await _gm.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Elite, on = true });

        await _gm.PostAsJsonAsync("/api/team/members/333/role", new { role = "agm" });
        await _gm.PostAsJsonAsync("/api/team/members/333/role", new { role = "scout" });

        Assert.Equal([Elite], await TiersGiven("333"));
        Assert.True((await Me(scout)).GetProperty("canScout").GetBoolean());
    }

    // ---- View as ----

    [Fact]
    public async Task TheGmViewingAsAScout_IsHeldToAScoutsLimits_AndCanSwitchBack()
    {
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "scout" });

        var me = await Me(_gm);
        Assert.Equal("scout", me.GetProperty("role").GetString());
        Assert.Equal("scout", me.GetProperty("viewingAs").GetString());
        // Not a real scout with tiers of their own: they stand in for one given every tier,
        // and are told what a scout is told — that there is someone to scout, not which tiers.
        Assert.True(me.GetProperty("canScout").GetBoolean());
        Assert.DoesNotContain("tier", me.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // The same refusals a real scout gets, from the same checks.
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.GetAsync("/api/team")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.PostAsync("/api/team/invites", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.PostAsync("/api/sync/run", null)).StatusCode);
        var setup = await Json(await _gm.GetAsync("/api/setup"));
        Assert.Equal(JsonValueKind.Null, setup.GetProperty("sheets").ValueKind);

        await _gm.PostAsJsonAsync("/api/view-as", new { role = (string?)null });

        Assert.Equal("gm", (await Me(_gm)).GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.OK, (await _gm.GetAsync("/api/team")).StatusCode);
    }

    [Fact]
    public async Task TheGmViewingAsAnAgm_SeesTheTeamButCannotManageIt()
    {
        await Joined(Dace);
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "agm" });

        var team = await Json(await _gm.GetAsync("/api/team"));

        Assert.False(team.GetProperty("canManage").GetBoolean());
        Assert.Equal(JsonValueKind.Null, team.GetProperty("invites").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await _gm.PostAsync("/api/team/members/333/remove", null)).StatusCode);
    }

    // ---- being told of changes ----

    [Fact]
    public async Task AScoutsOpenPageIsToldAtOnce_WhenTheirTiersChange()
    {
        var scout = await Joined(Dace);
        using var stream = await scout.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
        Assert.Equal(": connected", await reader.ReadLineAsync());

        await _gm.PostAsJsonAsync("/api/team/members/333/tiers", new { tierId = Elite, on = true });

        // Well inside the 25 seconds a quiet connection waits before saying anything.
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string? line;
        do { line = await reader.ReadLineAsync(soon.Token); } while (line is not null && !line.StartsWith("data:"));
        Assert.Equal("data: changed", line);
    }

    [Fact]
    public async Task SomeoneNotSignedIn_IsNotToldAnything()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().GetAsync("/api/events")).StatusCode);
    }

    [Fact]
    public async Task ViewAsOnlyEverLowers_AndOnlyForTheGm()
    {
        var agm = await Joined(Marlow, "agm");

        // Whatever ends up in the column, an AGM's login stays an AGM's.
        using (var db = Db()) db.Execute("UPDATE server_sessions SET view_as = 'gm';");

        Assert.Equal("agm", (await Me(agm)).GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await agm.PostAsync("/api/team/invites", null)).StatusCode);
        Assert.Equal("gm", (await Me(_gm)).GetProperty("role").GetString());
    }

    [Fact]
    public async Task ViewAsBelongsToOneLogin()
    {
        var otherBrowser = Browser();
        await SignIn(otherBrowser, Gm);

        await _gm.PostAsJsonAsync("/api/view-as", new { role = "scout" });

        Assert.Equal("gm", (await Me(otherBrowser)).GetProperty("role").GetString());
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
