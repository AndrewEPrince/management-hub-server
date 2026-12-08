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
/// The "What's new" card: shown to a GM or AGM once per release, put away per person, never
/// for a scout, and the notes read from the release once.
/// </summary>
[Collection("server")]
public sealed class WhatsNewTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_whatsnew_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly StubNotes _notes = new();
    private readonly HttpClient _gm;

    private sealed class StubNotes : IReleaseNotes
    {
        public int Asked;
        public string? Body = "**Pre-alpha.** Not for a franchise yet.\n\n### New since v0.0.0\n- **A card.** Shown once.\n\n### Fixed\n- A thing.\n\n### Updating\nBy itself.\n\nBuilt against GM Hub `abc`.";
        public Task<string?> NotesForAsync(string version, CancellationToken ct = default)
        {
            Asked++;
            return Task.FromResult(Body);
        }
    }

    public WhatsNewTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services =>
            {
                services.AddSingleton<IDiscord>(_discord);
                services.AddSingleton<IReleaseNotes>(_notes);
            }));
        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    [Fact]
    public void Trim_keeps_what_changed_and_drops_the_installing_notes()
    {
        var trimmed = WhatsNew.Trim(_notes.Body!);
        Assert.StartsWith("### New since v0.0.0", trimmed);
        Assert.Contains("- **A card.** Shown once.", trimmed);
        Assert.Contains("### Fixed", trimmed);
        Assert.DoesNotContain("Pre-alpha", trimmed);
        Assert.DoesNotContain("Updating", trimmed);
        Assert.DoesNotContain("Built against", trimmed);
        Assert.Equal("Just words.", WhatsNew.Trim("Just words.\nBuilt against GM Hub `abc`."));
    }

    [Fact]
    public async Task Shown_once_to_the_gm_then_put_away()
    {
        var first = await Json(await _gm.GetAsync("/api/whatsnew"));
        Assert.True(first.GetProperty("unseen").GetBoolean());
        Assert.Equal(ServerUpdater.CurrentVersion, first.GetProperty("version").GetString());
        Assert.Contains("A card.", first.GetProperty("notes").GetString());
        Assert.DoesNotContain("Updating", first.GetProperty("notes").GetString());
        Assert.Contains($"/releases/tag/v{ServerUpdater.CurrentVersion}", first.GetProperty("url").GetString());

        // Asked twice, read from the release once: the notes are kept.
        await _gm.GetAsync("/api/whatsnew");
        Assert.Equal(1, _notes.Asked);

        var put = await _gm.PostAsync("/api/whatsnew/seen", null);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var again = await Json(await _gm.GetAsync("/api/whatsnew"));
        Assert.False(again.GetProperty("unseen").GetBoolean());
        Assert.Equal(JsonValueKind.Null, again.GetProperty("notes").ValueKind);

        // Settings still hands the notes over on request.
        var notes = await Json(await _gm.GetAsync("/api/whatsnew/notes"));
        Assert.Contains("A card.", notes.GetProperty("notes").GetString());
    }

    [Fact]
    public async Task Each_agm_sees_it_once_and_a_scout_never()
    {
        var marlow = await Joined(Marlow, "agm");
        var dace = await Joined(Dace);   // a scout

        Assert.Equal(HttpStatusCode.Forbidden, (await dace.GetAsync("/api/whatsnew")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await dace.PostAsync("/api/whatsnew/seen", null)).StatusCode);

        Assert.True((await Json(await marlow.GetAsync("/api/whatsnew"))).GetProperty("unseen").GetBoolean());
        await marlow.PostAsync("/api/whatsnew/seen", null);
        Assert.False((await Json(await marlow.GetAsync("/api/whatsnew"))).GetProperty("unseen").GetBoolean());
        // Marlow putting it away does not put it away for the GM.
        Assert.True((await Json(await _gm.GetAsync("/api/whatsnew"))).GetProperty("unseen").GetBoolean());
    }

    [Fact]
    public async Task A_release_whose_notes_cannot_be_read_is_asked_again_next_time()
    {
        _notes.Body = null;
        var first = await Json(await _gm.GetAsync("/api/whatsnew"));
        Assert.True(first.GetProperty("unseen").GetBoolean());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("notes").ValueKind);

        _notes.Body = "### New since\n- Back online.";
        var second = await Json(await _gm.GetAsync("/api/whatsnew"));
        Assert.Contains("Back online.", second.GetProperty("notes").GetString());
        Assert.Equal(2, _notes.Asked);
    }

    [Fact]
    public async Task The_page_carries_the_card()
    {
        var page = await _gm.GetStringAsync("/hub/");
        var versioned = System.Text.RegularExpressions.Regex.Match(page, "<base href=\"(/hub/v-[0-9]+/)\"").Groups[1].Value;
        var bridge = await _gm.GetStringAsync(versioned + "scripts/bridge.js");
        Assert.Contains("web-whatsnew.js", bridge);
        var script = await _gm.GetStringAsync(versioned + "scripts/web-whatsnew.js");
        Assert.Contains("/api/whatsnew", script);
        Assert.Contains("Got it", script);
    }

    // ---- helpers ----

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

    private async Task<HttpClient> Joined(DiscordUser user, string? role = null)
    {
        var browser = Browser();
        var link = (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString();
        await SignIn(browser, user, link);
        await _gm.PostAsync($"/api/team/members/{user.Id}/accept", null);
        if (role is not null) await _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/role", new { role });
        return browser;
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
