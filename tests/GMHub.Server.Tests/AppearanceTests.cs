using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GMHub.Server.Tests;

/// <summary>
/// Appearance: each person's light or dark theme, written onto the pages they are sent, and the
/// franchise's backdrop, which only the GM sets and everyone sees.
/// </summary>
[Collection("server")]
public sealed class AppearanceTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");

    // The smallest PNG there is: one transparent pixel.
    private static readonly string Png = Convert.ToBase64String(Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C4890000000D4944415478DA63F8FFFF3F0005FE02FEA7D6A4F60000000049454E44AE426082"));

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_look_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public AppearanceTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.AddSingleton<IDiscord>(_discord)));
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
    public async Task Each_person_gets_their_own_theme_on_every_page()
    {
        var marlow = await Joined(Marlow, "agm");
        Assert.Contains("data-theme=\"dark\"", await _gm.GetStringAsync("/hub/"));

        var saved = await _gm.PostAsJsonAsync("/api/prefs/appearance", new { theme = "light", backdrop = true });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Contains("data-theme=\"light\"", await _gm.GetStringAsync("/hub/"));
        Assert.Contains("data-theme=\"light\"", await _gm.GetStringAsync("/"));

        // The GM's choice is the GM's alone.
        Assert.Contains("data-theme=\"dark\"", await marlow.GetStringAsync("/hub/"));
        Assert.Contains("data-theme=\"dark\"", await marlow.GetStringAsync("/"));
        // Signed out: dark.
        Assert.Contains("data-theme=\"dark\"", await Browser().GetStringAsync("/"));
    }

    [Fact]
    public async Task The_plain_pages_open_in_their_readers_theme_too()
    {
        // A used-up scout link: dark for someone signed out, the GM's own choice for the GM.
        var signedOut = await Browser().GetStringAsync("/join/not-a-real-code");
        Assert.Contains("data-theme=\"dark\"", signedOut);
        Assert.Contains("/appearance.js", signedOut);

        await _gm.PostAsJsonAsync("/api/prefs/appearance", new { theme = "light", backdrop = true });
        Assert.Contains("data-theme=\"light\"", await _gm.GetStringAsync("/join/not-a-real-code"));
    }

    [Fact]
    public async Task Only_the_gm_sets_the_backdrop_and_everyone_reads_it()
    {
        var marlow = await Joined(Marlow, "agm");
        var fresh = await Json(await Browser().GetAsync("/api/backdrop"));
        Assert.Equal("default", fresh.GetProperty("settings").GetProperty("kind").GetString());

        Assert.Equal(HttpStatusCode.Forbidden,
            (await marlow.PostAsJsonAsync("/api/backdrop", new { kind = "preset", preset = "aurora", dim = 0, blur = 0, glass = false })).StatusCode);

        var ok = await _gm.PostAsJsonAsync("/api/backdrop", new { kind = "preset", preset = "ember", dim = 10, blur = 9, glass = true });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var read = (await Json(await Browser().GetAsync("/api/backdrop"))).GetProperty("settings");
        Assert.Equal("ember", read.GetProperty("preset").GetString());
        Assert.Equal(10, read.GetProperty("dim").GetInt32());
        Assert.Equal(0, read.GetProperty("blur").GetInt32());   // blur is for a picture only
        Assert.True(read.GetProperty("glass").GetBoolean());
    }

    [Fact]
    public async Task Bad_backdrops_are_turned_away_in_words()
    {
        async Task<string> Refused(object body)
        {
            var res = await _gm.PostAsJsonAsync("/api/backdrop", body);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            return (await Json(res)).GetProperty("error").GetString()!;
        }
        Assert.Contains("one of the backdrops", await Refused(new { kind = "lava", dim = 0, blur = 0, glass = false }));
        Assert.Contains("colour", await Refused(new { kind = "colour", colour = "red", dim = 0, blur = 0, glass = false }));
        Assert.Contains("presets", await Refused(new { kind = "preset", preset = "neon", dim = 0, blur = 0, glass = false }));
        Assert.Contains("0 to 90", await Refused(new { kind = "default", dim = 95, blur = 0, glass = false }));
        Assert.Contains("picture first", await Refused(new { kind = "image", dim = 50, blur = 4, glass = false }));
        Assert.Contains("logo first", await Refused(new { kind = "watermark", dim = 0, blur = 0, glass = false }));
    }

    [Fact]
    public async Task A_picture_is_kept_checked_dimmed_enough_and_removable()
    {
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _gm.PostAsJsonAsync("/api/backdrop/picture", new { image = Convert.ToBase64String("<svg/>"u8.ToArray()) })).StatusCode);

        var up = await Json(await _gm.PostAsJsonAsync("/api/backdrop/picture", new { image = Png }));
        var version = up.GetProperty("picture").GetString();
        var picture = await Browser().GetAsync($"/branding/backdrop?v={version}");
        Assert.Equal(HttpStatusCode.OK, picture.StatusCode);
        Assert.Equal("image/png", picture.Content.Headers.ContentType?.MediaType);

        await _gm.PostAsJsonAsync("/api/backdrop", new { kind = "image", dim = 10, blur = 6, glass = false });
        var read = (await Json(await Browser().GetAsync("/api/backdrop"))).GetProperty("settings");
        Assert.Equal(Backdrop.MinImageDim, read.GetProperty("dim").GetInt32());   // never below the floor
        Assert.Equal(6, read.GetProperty("blur").GetInt32());

        await _gm.PostAsync("/api/backdrop/picture/remove", null);
        Assert.Equal(HttpStatusCode.NotFound, (await Browser().GetAsync("/branding/backdrop")).StatusCode);
        Assert.Equal("default", (await Json(await Browser().GetAsync("/api/backdrop"))).GetProperty("settings").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task The_page_carries_the_switch_and_the_settings()
    {
        var page = await _gm.GetStringAsync("/hub/");
        var versioned = System.Text.RegularExpressions.Regex.Match(page, "<base href=\"(/hub/v-[0-9]+/)\"").Groups[1].Value;
        var bridge = await _gm.GetStringAsync(versioned + "scripts/bridge.js");
        Assert.Contains("web-appearance.js", bridge);
        Assert.Contains("\"appearance\", \"Appearance\"", bridge);
        var script = await _gm.GetStringAsync(versioned + "scripts/web-appearance.js");
        Assert.Contains("/api/backdrop", script);
        Assert.Contains("gm-theme-toggle", script);
        Assert.Contains(":root[data-theme=\"light\"]", await _gm.GetStringAsync(versioned + "styles/web-shell.css"));
    }

    // ---- helpers ----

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
