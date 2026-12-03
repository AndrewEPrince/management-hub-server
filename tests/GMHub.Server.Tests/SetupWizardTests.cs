using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GMHub.Sync;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GMHub.Server.Tests;

/// <summary>
/// The setup wizard driven end to end through the real server, with Discord and Google
/// replaced by stand-ins. This is the agreed walkthrough as a test: home or hosted, tunnel or
/// port forwarding, sign in, the Google key, the sheet links, the franchise.
/// </summary>
[Collection("server")]
public sealed class SetupWizardTests : IDisposable
{
    private const string ContractsId = "contracts-sheet-id-0000000000";
    private const string TierMakerId = "tiermaker-sheet-id-0000000000";
    private const string StatsFolderId = "stats-folder-id-00000000000000";
    private const string DraftBoardId = "draftboard-sheet-id-000000000";
    private const string UnsharedId = "unshared-sheet-id-00000000000";

    private const string ValidKey =
        """{"type":"service_account","client_email":"hub@proj.iam.gserviceaccount.com","private_key":"-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----\n"}""";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"gmhub_wiz_{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly FakeDiscord _discord = new();

    public SetupWizardTests()
    {
        // The server reads its data folder from the environment as it starts.
        Environment.SetEnvironmentVariable(ServerPaths.DataDirVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureTestServices(services =>
            {
                services.AddSingleton<IDiscord>(_discord);
                services.AddSingleton<IGoogleAccess>(new FakeGoogle());
            }));
    }

    public void Dispose()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    /// <summary>A browser: keeps cookies, does not follow redirects by itself, and sends the
    /// header the page's own script sends.</summary>
    private HttpClient Browser()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-GMHub-Request", "1");
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<string> Step(HttpClient browser)
        => (await Json(await browser.GetAsync("/api/setup"))).GetProperty("step").GetString()!;

    /// <summary>Clicks "Log in with Discord" and comes back as <paramref name="user"/>.</summary>
    private async Task<HttpResponseMessage> SignIn(HttpClient browser, DiscordUser user)
    {
        var toDiscord = await browser.GetAsync("/auth/discord/start");
        Assert.Equal(HttpStatusCode.Redirect, toDiscord.StatusCode);
        var state = System.Web.HttpUtility.ParseQueryString(toDiscord.Headers.Location!.Query)["state"];

        _discord.NextUser = user;
        return await browser.GetAsync($"/auth/discord/callback?code=a-code&state={Uri.EscapeDataString(state!)}");
    }

    [Fact]
    public async Task AHomeServerIsSetUpFromStartToFinish()
    {
        var browser = Browser();

        // A fresh server asks where it is running, and says nothing about its configuration.
        var fresh = await Json(await browser.GetAsync("/api/setup"));
        Assert.Equal("location", fresh.GetProperty("step").GetString());
        Assert.False(fresh.GetProperty("hasOwner").GetBoolean());
        Assert.Equal(JsonValueKind.Null, fresh.GetProperty("sheets").ValueKind);

        await browser.PostAsJsonAsync("/api/setup/location", new { location = "home" });
        Assert.Equal("reach", await Step(browser));

        await browser.PostAsJsonAsync("/api/setup/reach", new { reach = "tunnel" });
        Assert.Equal("signin", await Step(browser));

        // No setup code: signing in on a server with no owner is what makes you the owner.
        var back = await SignIn(browser, new DiscordUser("111", "Andrew"));
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        var signedIn = await Json(await browser.GetAsync("/api/setup"));
        Assert.Equal("key", signedIn.GetProperty("step").GetString());
        Assert.Equal("gm", signedIn.GetProperty("me").GetProperty("role").GetString());

        // A file that is not a Google key is turned away and setup stays put.
        var bad = await browser.PostAsync("/api/setup/google-key", new StringContent("{\"type\":\"nope\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("key", await Step(browser));

        var good = await Json(await browser.PostAsync("/api/setup/google-key", new StringContent(ValidKey)));
        Assert.Equal("hub@proj.iam.gserviceaccount.com", good.GetProperty("googleAccount").GetString());
        Assert.Equal("sheets", await Step(browser));

        // One required sheet the server cannot open: it is reported, not saved, and setup waits.
        var partial = await Json(await browser.PostAsJsonAsync("/api/setup/sheets", new
        {
            links = new Dictionary<string, string>
            {
                ["sheet_contracts"] = $"https://docs.google.com/spreadsheets/d/{ContractsId}/edit",
                ["sheet_tiermaker"] = $"https://docs.google.com/spreadsheets/d/{UnsharedId}/edit",
                ["sheet_sbv_folder"] = $"https://drive.google.com/drive/folders/{StatsFolderId}",
                ["sheet_draftboard"] = "not a link",
            },
        }));
        var byKey = partial.GetProperty("results").EnumerateArray().ToDictionary(r => r.GetProperty("key").GetString()!);
        Assert.True(byKey["sheet_contracts"].GetProperty("ok").GetBoolean());
        Assert.Equal("S27 Contracts", byKey["sheet_contracts"].GetProperty("message").GetString());
        Assert.True(byKey["sheet_sbv_folder"].GetProperty("ok").GetBoolean());
        Assert.False(byKey["sheet_tiermaker"].GetProperty("ok").GetBoolean());
        // The fix is named: share it with the account from the key.
        Assert.Contains("hub@proj.iam.gserviceaccount.com", byKey["sheet_tiermaker"].GetProperty("message").GetString());
        Assert.False(byKey["sheet_draftboard"].GetProperty("ok").GetBoolean());
        Assert.Equal("sheets", partial.GetProperty("step").GetString());

        var rest = await Json(await browser.PostAsJsonAsync("/api/setup/sheets", new
        {
            links = new Dictionary<string, string> { ["sheet_tiermaker"] = TierMakerId, ["sheet_draftboard"] = DraftBoardId },
        }));
        Assert.Equal("franchise", rest.GetProperty("step").GetString());

        var franchises = await Json(await browser.GetAsync("/api/setup/franchises"));
        Assert.Contains(franchises.GetProperty("franchises").EnumerateArray(),
            f => f.GetProperty("name").GetString() == "The Shrine");

        await browser.PostAsJsonAsync("/api/setup/franchise", new { name = "The Shrine" });
        var done = await Json(await browser.GetAsync("/api/setup"));
        Assert.Equal("done", done.GetProperty("step").GetString());
        Assert.Equal("The Shrine", done.GetProperty("franchise").GetString());

        Assert.True((await Json(await browser.GetAsync("/api/status"))).GetProperty("setupComplete").GetBoolean());
    }

    [Fact]
    public async Task AHostedServerSkipsTheTunnelQuestion()
    {
        var browser = Browser();
        await browser.PostAsJsonAsync("/api/setup/location", new { location = "hosted" });
        Assert.Equal("signin", await Step(browser));
    }

    [Fact]
    public async Task OnceThereIsAnOwner_NobodyElseCanTakeOrChangeTheServer()
    {
        var owner = Browser();
        await owner.PostAsJsonAsync("/api/setup/location", new { location = "hosted" });
        await SignIn(owner, new DiscordUser("111", "Andrew"));

        // Someone else signs in afterwards: they are not made owner and get no login.
        var stranger = Browser();
        var turnedAway = await SignIn(stranger, new DiscordUser("222", "Stranger"));
        Assert.Equal(HttpStatusCode.OK, turnedAway.StatusCode);   // a page saying so, not a redirect in
        Assert.Contains("already has an owner", await turnedAway.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/api/me")).StatusCode);

        // And they can change nothing, including the questions that were open before sign-in.
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsJsonAsync("/api/setup/location", new { location = "home" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsync("/api/setup/google-key", new StringContent(ValidKey))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsJsonAsync("/api/setup/sheets", new { links = new Dictionary<string, string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsJsonAsync("/api/setup/franchise", new { name = "Art Club" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync("/api/setup/franchises")).StatusCode);

        // The owner's own configuration is not shown to them either.
        var seen = await Json(await stranger.GetAsync("/api/setup"));
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("googleAccount").ValueKind);
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("sheets").ValueKind);
    }

    [Fact]
    public async Task ALoginReplyThisServerDidNotStartIsIgnored()
    {
        var browser = Browser();
        await browser.PostAsJsonAsync("/api/setup/location", new { location = "hosted" });

        _discord.NextUser = new DiscordUser("666", "Forged");
        var forged = await browser.GetAsync("/auth/discord/callback?code=a-code&state=made-up-state");

        Assert.Equal(HttpStatusCode.OK, forged.StatusCode);
        Assert.Equal(0, _discord.Redeemed);                         // Discord was never even asked
        Assert.Equal("signin", await Step(browser));                // still no owner
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task ARequestWithoutThePagesHeaderIsRefused()
    {
        // What a form on another website could send: the right address, but not the header.
        var otherSite = _factory.CreateClient();
        var response = await otherSite.PostAsJsonAsync("/api/setup/location", new { location = "home" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("location", await Step(Browser()));
    }

    [Fact]
    public async Task LoggingOutEndsTheLogin()
    {
        var browser = Browser();
        await browser.PostAsJsonAsync("/api/setup/location", new { location = "hosted" });
        await SignIn(browser, new DiscordUser("111", "Andrew"));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/me")).StatusCode);

        await browser.PostAsync("/api/logout", null);

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task TheGoogleKeyIsNeverServedBackOut()
    {
        var browser = Browser();
        await browser.PostAsJsonAsync("/api/setup/location", new { location = "hosted" });
        await SignIn(browser, new DiscordUser("111", "Andrew"));
        await browser.PostAsync("/api/setup/google-key", new StringContent(ValidKey));

        Assert.True(File.Exists(Path.Combine(_dataDir, "service-account.json")));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/service-account.json")).StatusCode);
        Assert.DoesNotContain("PRIVATE KEY", await (await browser.GetAsync("/api/setup")).Content.ReadAsStringAsync());
    }

    // ---- stand-ins ----

    private sealed class FakeDiscord : IDiscord
    {
        public DiscordUser? NextUser { get; set; }
        public int Redeemed { get; private set; }

        public Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
        {
            Redeemed++;
            return Task.FromResult(NextUser);
        }
    }

    private sealed class FakeGoogle : IGoogleAccess
    {
        public (ISheetsClient Sheets, IFolderClient Folders) Open(string keyPath) => (new Sheets(), new Folders());

        private sealed class Sheets : ISheetsClient
        {
            private static readonly Dictionary<string, string> Titles = new()
            {
                [ContractsId] = "S27 Contracts", [TierMakerId] = "S27 GM RSC Numbers", [DraftBoardId] = "S27 Draft Board",
            };

            public Task<string?> GetTitleAsync(string spreadsheetId, CancellationToken ct = default)
                => Titles.TryGetValue(spreadsheetId, out var title)
                    ? Task.FromResult<string?>(title)
                    : throw new InvalidOperationException("The caller does not have permission");

            public Task<IReadOnlyList<IReadOnlyList<string>>> GetValuesAsync(string spreadsheetId, string range, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<IReadOnlyList<string>>>(
                    spreadsheetId == ContractsId && range.StartsWith("Franchises")
                        ? [["Franchise", "GM", "Prefix"], ["The Shrine", "dyl", "SHR"], ["Art Club", "pix", "ART"]]
                        : []);

            public Task<IReadOnlyList<string>> GetTabNamesAsync(string spreadsheetId, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<string>>([]);
        }

        private sealed class Folders : IFolderClient
        {
            public Task<IReadOnlyList<FolderSheet>> ListSiblingSpreadsheetsAsync(string knownSpreadsheetId, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<FolderSheet>>(
                    knownSpreadsheetId == StatsFolderId ? [new FolderSheet("s27", "S27 RSC SBV"), new FolderSheet("s26", "S26 RSC SBV")] : []);
        }
    }
}
