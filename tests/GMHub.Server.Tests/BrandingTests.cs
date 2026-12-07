using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GMHub.Server.Tests;

/// <summary>
/// The franchise's logo: only the GM puts it up or takes it down, only real PNG, JPEG and WebP
/// pictures are kept, and everyone (signed in or not) is sent it as exactly that kind of
/// picture. With no logo, the pages are as they always were.
/// </summary>
[Collection("server")]
public sealed class BrandingTests : IDisposable
{
    private static readonly DiscordUser Gm = new("111", "Andrew");
    private static readonly DiscordUser Marlow = new("222", "Marlow");
    private static readonly DiscordUser Dace = new("333", "Dace");

    private const string Franchise = "The Shrine";

    // Enough of each kind of picture for the server to know it by its first bytes.
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 1, 2, 3];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 4, 5, 6];
    private static readonly byte[] Webp = [.. "RIFF"u8, 30, 0, 0, 0, .. "WEBPVP8 "u8, 7, 8, 9];
    private static readonly byte[] Svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"><rect width=\"1\" height=\"1\"/></svg>"u8.ToArray();

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_brand_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly StubDiscord _discord = new();
    private readonly HttpClient _gm;

    public BrandingTests()
    {
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.AddSingleton<IDiscord>(_discord)));

        _gm = Browser();
        SignIn(_gm, Gm).GetAwaiter().GetResult();
        using var db = Db();
        db.Execute("INSERT INTO app_settings (key, value) VALUES ('own_franchise_name', @Franchise);", new { Franchise });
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

    private async Task<string> NewLink()
        => (await Json(await _gm.PostAsync("/api/team/invites", null))).GetProperty("code").GetString()!;

    private async Task<HttpClient> Joined(DiscordUser user, string? role = null)
    {
        var browser = Browser();
        await SignIn(browser, user, await NewLink());
        await _gm.PostAsync($"/api/team/members/{user.Id}/accept", null);
        if (role is not null) await _gm.PostAsJsonAsync($"/api/team/members/{user.Id}/role", new { role });
        return browser;
    }

    private static Task<HttpResponseMessage> Upload(HttpClient browser, byte[] logo, byte[] icon, object? extra = null)
        => browser.PostAsJsonAsync("/api/branding", new
        {
            logo = Convert.ToBase64String(logo),
            icon = Convert.ToBase64String(icon),
            // What a browser might say about the file. The server goes by the bytes alone.
            logoType = "image/png", logoName = "logo.png", extra,
        });

    private static async Task<byte[]> Bytes(HttpResponseMessage response) => await response.Content.ReadAsByteArrayAsync();

    // ---- putting it up and taking it down ----

    [Fact]
    public async Task TheGmPutsALogoUp_AndEveryoneIsSentItAsTheKindOfPictureItIs()
    {
        Assert.Equal(HttpStatusCode.OK, (await Upload(_gm, Jpeg, Png)).StatusCode);

        var anyone = Browser();   // not signed in: the sign-in page shows the logo too
        var brand = await Json(await anyone.GetAsync("/api/branding"));
        Assert.True(brand.GetProperty("hasLogo").GetBoolean());
        Assert.Equal(Franchise, brand.GetProperty("franchise").GetString());
        var version = brand.GetProperty("version").GetString();
        Assert.False(string.IsNullOrEmpty(version));

        var logo = await anyone.GetAsync("/branding/logo");
        Assert.Equal(HttpStatusCode.OK, logo.StatusCode);
        Assert.Equal(Jpeg, await Bytes(logo));
        Assert.Equal("image/jpeg", logo.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", logo.Headers.GetValues("X-Content-Type-Options").Single());

        var icon = await anyone.GetAsync($"/branding/icon?v={version}");
        Assert.Equal(Png, await Bytes(icon));
        Assert.Equal("image/png", icon.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", icon.Headers.GetValues("X-Content-Type-Options").Single());
        // At its versioned address it is kept for good; a new logo gets a new address.
        Assert.True(icon.Headers.CacheControl?.MaxAge > TimeSpan.FromDays(300));

        // The icon is also the site's own icon wherever a browser or a phone looks for one.
        Assert.Equal(Png, await Bytes(await anyone.GetAsync("/favicon.ico")));
        Assert.Equal(Png, await Bytes(await anyone.GetAsync("/apple-touch-icon.png")));

        // Asked for without the version, it is checked each time, and unchanged costs nothing.
        var plain = await anyone.GetAsync("/branding/logo");
        Assert.True(plain.Headers.CacheControl?.NoCache);
        var again = new HttpRequestMessage(HttpMethod.Get, "/branding/logo");
        again.Headers.IfNoneMatch.Add(plain.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, (await anyone.SendAsync(again)).StatusCode);
    }

    [Fact]
    public async Task AWebpPictureIsKeptToo()
    {
        Assert.Equal(HttpStatusCode.OK, (await Upload(_gm, Webp, Webp)).StatusCode);
        var logo = await Browser().GetAsync("/branding/logo");
        Assert.Equal("image/webp", logo.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Webp, await Bytes(logo));
    }

    [Fact]
    public async Task ANewLogoReplacesTheOld_WithANewVersion()
    {
        await Upload(_gm, Png, Png);
        var first = (await Json(await _gm.GetAsync("/api/branding"))).GetProperty("version").GetString();
        await Task.Delay(5);
        await Upload(_gm, Jpeg, Jpeg);
        var second = (await Json(await _gm.GetAsync("/api/branding"))).GetProperty("version").GetString();

        Assert.NotEqual(first, second);
        Assert.Equal(Jpeg, await Bytes(await _gm.GetAsync("/branding/logo")));
        using var db = Db();
        Assert.Equal(1, db.ExecuteScalar<int>("SELECT COUNT(*) FROM server_branding;"));
        Assert.Equal("Andrew", db.ExecuteScalar<string>("SELECT updated_by_name FROM server_branding;"));
    }

    [Fact]
    public async Task TheGmTakesTheLogoDown_AndThereIsNothingToSend()
    {
        await Upload(_gm, Png, Png);
        Assert.Equal(HttpStatusCode.OK, (await _gm.PostAsync("/api/branding/remove", null)).StatusCode);

        var anyone = Browser();
        var brand = await Json(await anyone.GetAsync("/api/branding"));
        Assert.False(brand.GetProperty("hasLogo").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await anyone.GetAsync("/branding/logo")).StatusCode);

        // DELETE does the same, and taking down a logo that is not there is no mistake.
        await Upload(_gm, Png, Png);
        Assert.Equal(HttpStatusCode.OK, (await _gm.DeleteAsync("/api/branding")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _gm.DeleteAsync("/api/branding")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anyone.GetAsync("/branding/icon")).StatusCode);
    }

    [Fact]
    public async Task WithNoLogo_NothingIsSent_AndTheFranchiseIsNotNamedToStrangers()
    {
        var anyone = Browser();
        Assert.Equal(HttpStatusCode.NotFound, (await anyone.GetAsync("/branding/logo")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anyone.GetAsync("/branding/icon")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anyone.GetAsync("/favicon.ico")).StatusCode);

        var brand = await Json(await anyone.GetAsync("/api/branding"));
        Assert.False(brand.GetProperty("hasLogo").GetBoolean());
        Assert.Equal(JsonValueKind.Null, brand.GetProperty("franchise").ValueKind);
        Assert.Equal(JsonValueKind.Null, brand.GetProperty("version").ValueKind);
    }

    [Fact]
    public async Task ANewFranchiseName_IsAnnouncedToOpenPages_LikeANewLogo()
    {
        await Upload(_gm, Png, Png);
        var live = _factory.Services.GetRequiredService<LiveUpdates>();
        var (id, lines) = live.Listen(staff: true);
        try
        {
            // Settings › My franchise, in the hub.
            var reply = await _gm.PostAsJsonAsync("/api/rpc", new { method = "settings.setFranchise", @params = new { name = "Krakens" } });
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);

            var said = new List<string>();
            while (lines.TryRead(out var line)) said.Add(line);
            Assert.Contains(said, l => l.Contains("\"event\":\"branding.saved\""));   // the hub's pages
            Assert.Contains("event: branding\ndata: changed\n\n", said);             // the scouting and Team pages
        }
        finally { live.StopListening(id); }

        Assert.Equal("Krakens", (await Json(await Browser().GetAsync("/api/branding"))).GetProperty("franchise").GetString());
    }

    // ---- who may ----

    [Fact]
    public async Task OnlyTheGmPutsUpOrTakesDownTheLogo()
    {
        var agm = await Joined(Marlow, "agm");
        var scout = await Joined(Dace);
        var nobody = Browser();

        foreach (var browser in new[] { agm, scout, nobody })
            Assert.Equal(HttpStatusCode.Forbidden, (await Upload(browser, Png, Png)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await nobody.GetAsync("/branding/logo")).StatusCode);

        await Upload(_gm, Png, Png);
        foreach (var browser in new[] { agm, scout, nobody })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync("/api/branding/remove", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.DeleteAsync("/api/branding")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await nobody.GetAsync("/branding/logo")).StatusCode);
    }

    [Fact]
    public async Task TheGmViewingAsAnAgm_CannotChangeTheLogoEither()
    {
        await _gm.PostAsJsonAsync("/api/view-as", new { role = "agm" });
        Assert.Equal(HttpStatusCode.Forbidden, (await Upload(_gm, Png, Png)).StatusCode);
    }

    [Fact]
    public async Task AnUploadFromAnotherSite_IsRefused()
    {
        // Without the page's own header, as a form on another website would send it.
        var elsewhere = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(elsewhere, Png, Png)).StatusCode);
    }

    // ---- what is kept ----

    [Fact]
    public async Task AnSvg_IsNeverKept_WhateverItClaimsToBe()
    {
        var refused = await Upload(_gm, Svg, Png);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("PNG, JPG or WebP", (await Json(refused)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(_gm, Png, Svg)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.GetAsync("/branding/logo")).StatusCode);
    }

    [Theory]
    [InlineData("<html><script>alert(1)</script></html>")]
    [InlineData("GIF89a not one of the three")]
    [InlineData("%PDF-1.4")]
    [InlineData("PNG")]
    public async Task AnythingButAPngJpegOrWebp_IsRefused(string text)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(_gm, Encoding.UTF8.GetBytes(text), Png)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(_gm, Png, Encoding.UTF8.GetBytes(text))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _gm.GetAsync("/branding/logo")).StatusCode);
    }

    [Fact]
    public async Task APictureOverTwoMegabytes_IsRefused()
    {
        var big = new byte[Branding.MaxBytes + 1];
        Png.CopyTo(big, 0);
        var refused = await Upload(_gm, big, Png);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("2 MB", (await Json(refused)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(_gm, Png, big)).StatusCode);

        // Exactly the most is fine.
        var most = new byte[Branding.MaxBytes];
        Png.CopyTo(most, 0);
        Assert.Equal(HttpStatusCode.OK, (await Upload(_gm, most, Png)).StatusCode);
    }

    [Fact]
    public async Task AnUploadFarTooLargeToBeOne_IsCutOff()
    {
        // The server counts what arrives and stops reading past the most an upload can be.
        var huge = new byte[Branding.MaxUploadBytes + 10];
        Array.Fill(huge, (byte)'A');
        var content = new StreamContent(new MemoryStream(huge));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        var refused = await _gm.PostAsync("/api/branding", content);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task SomethingThatIsNotTheTwoPictures_IsRefused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsync("/api/branding", new StringContent("not json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync("/api/branding", new { logo = Convert.ToBase64String(Png) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync("/api/branding", new { logo = "!!not base64!!", icon = "??" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _gm.PostAsJsonAsync("/api/branding", new[] { 1, 2 })).StatusCode);
    }

    [Theory]
    [InlineData(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0 }, "image/png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xDB }, "image/jpeg")]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P', 0 }, "image/webp")]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E', 0 }, null)]
    [InlineData(new byte[] { (byte)'<', (byte)'s', (byte)'v', (byte)'g' }, null)]
    [InlineData(new byte[0], null)]
    public void APictureIsKnownByItsFirstBytes(byte[] bytes, string? kind)
        => Assert.Equal(kind, Branding.KindOf(bytes));

    // ---- the pages ----

    [Fact]
    public async Task TheHubsTab_CarriesTheFranchiseAndItsIcon_OnlyWithALogo()
    {
        var before = await (await Browser().GetAsync("/hub/")).Content.ReadAsStringAsync();
        Assert.Contains("<title>GM Hub</title>", before);
        Assert.DoesNotContain("/branding/", before);
        Assert.DoesNotContain("gmhub-brand", before);

        await Upload(_gm, Png, Png);
        var version = (await Json(await _gm.GetAsync("/api/branding"))).GetProperty("version").GetString();
        var after = await (await Browser().GetAsync("/hub/")).Content.ReadAsStringAsync();
        Assert.Contains($"<title>{Franchise} · GM Hub</title>", after);
        Assert.Contains($"<link rel=\"icon\" href=\"/branding/icon?v={version}\"", after);
        Assert.Contains("rel=\"apple-touch-icon\"", after);
        Assert.Contains($"name=\"gmhub-brand\" content=\"{version}\" data-franchise=\"{Franchise}\"", after);

        // And the script that draws the block at the top is served in among the hub's own.
        var versioned = System.Text.RegularExpressions.Regex.Match(after, "<base href=\"(/hub/v-[0-9]+/)\"").Groups[1].Value;
        Assert.Contains("mountBrandSettings", await (await Browser().GetAsync(versioned + "scripts/web-brand.js")).Content.ReadAsStringAsync());
        Assert.Contains("web-brand.js", await (await Browser().GetAsync(versioned + "scripts/bridge.js")).Content.ReadAsStringAsync());

        await _gm.PostAsync("/api/branding/remove", null);
        Assert.Equal(before, await (await Browser().GetAsync("/hub/")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AFranchiseNameIsWrittenIntoTheHubsPageSafely()
    {
        using (var db = Db())
            db.Execute("UPDATE app_settings SET value = @name WHERE key = 'own_franchise_name';", new { name = "<script>x</script> & \"Co\"" });
        await Upload(_gm, Png, Png);
        var page = await (await Browser().GetAsync("/hub/")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>x</script>", page);
        Assert.Contains("&lt;script&gt;x&lt;/script&gt; &amp; &quot;Co&quot; · GM Hub", page);
    }

    [Fact]
    public async Task AScoutLinkPostedInDiscord_ShowsTheFranchise_AndItsLogoOnlyWhenDiscordCanFetchIt()
    {
        var code = await NewLink();
        var anyone = Browser();

        // No logo: named, but no picture.
        var plain = await (await anyone.GetAsync($"/join/{code}")).Content.ReadAsStringAsync();
        Assert.Contains($"<meta property=\"og:title\" content=\"Scout for {Franchise}\">", plain);
        Assert.Contains("<meta property=\"og:site_name\" content=\"GM Hub\">", plain);
        Assert.Contains("name=\"theme-color\"", plain);
        Assert.DoesNotContain("og:image", plain);
        Assert.DoesNotContain("/branding/", plain);

        // A logo, but no address anyone else can reach the server at: still no picture.
        await Upload(_gm, Png, Png);
        var version = (await Json(await _gm.GetAsync("/api/branding"))).GetProperty("version").GetString();
        var noAddress = await (await anyone.GetAsync($"/join/{code}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("og:image", noAddress);
        Assert.Contains($"/branding/logo?v={version}", noAddress);   // the page itself shows the logo

        // Both: the icon, at its full address.
        using (var db = Db())
            db.Execute("INSERT INTO app_settings (key, value) VALUES ('server_public_address', 'https://shrine.example.com');");
        var both = await (await anyone.GetAsync($"/join/{code}")).Content.ReadAsStringAsync();
        Assert.Contains($"<meta property=\"og:image\" content=\"https://shrine.example.com/branding/icon?v={version}\">", both);

        // A link that has been used says so, and nothing more.
        await SignIn(Browser(), Dace, code);
        var spent = await (await anyone.GetAsync($"/join/{code}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("og:", spent);
    }

    private sealed class StubDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
            => Task.FromResult(NextUser);
    }
}
