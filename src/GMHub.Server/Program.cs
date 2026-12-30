using System.Net;
using Dapper;
using System.Net.Sockets;
using System.Reflection;
using GMHub.App;
using GMHub.Data.Repositories;
using GMHub.Server;
using GMHub.Sync.Mappers;
using Microsoft.Data.Sqlite;

const string SessionCookie = "gmhub_session";
const int DefaultPort = 5080;

// How finished this is, said out loud on the page and at start-up. Change it here when the
// label on the releases changes.
const string Stage = "beta";

// Asked of a packaged build before it is released: will your updater work? Answers and exits.
if (args.Contains(ServerUpdater.SelfCheckFlag))
{
    var problems = ServerUpdater.SelfCheck();
    Console.WriteLine($"GM Hub Server v{ServerUpdater.CurrentVersion}");
    Console.WriteLine($"updates from : {GitHubReleases.Repo}");
    if (LocalReleaseFeed.Folder is { } feed) Console.WriteLine($"  (this run  : from the folder {feed}, for the release checks)");
    Console.WriteLine($"signed by    : {ServerUpdater.ExpectedThumbprint}");
    foreach (var problem in problems) Console.WriteLine($"PROBLEM: {problem}");
    Console.WriteLine(problems.Count == 0 ? "updater: ok" : "updater: WILL NOT WORK");
    Environment.Exit(problems.Count == 0 ? 0 : 1);
}

// A build started by an update waits for the one it replaces to stop before doing anything.
ServerUpdater.BeforeStarting(args);

var paths = ServerPaths.FromEnvironment();
var backup = ServerDb.Upgrade(paths);

// The hub's own code reads its database and Google key from wherever this says. Here that is
// the server's data folder.
AppConfig.UseDataFolder(paths.DataDir, Path.GetFileName(paths.DatabasePath));

// A released build is started by double-clicking it, or from whatever folder a service runs
// in — not from its own folder. The page files sit beside the executable, so that is where to
// look for them whenever they are there. Run from source, they are not, and the project
// folder (the default) is right.
var beside = AppContext.BaseDirectory;
var builder = Directory.Exists(Path.Combine(beside, "wwwroot"))
    ? WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = beside })
    : WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton<IGoogleAccess, GoogleAccess>();
builder.Services.AddSingleton<PendingLogins>();
builder.Services.AddSingleton<SyncService>();
builder.Services.AddHostedService<AutoSync>();
builder.Services.AddSingleton<LiveUpdates>();
builder.Services.AddSingleton<NoteLocks>();
builder.Services.AddSingleton<HubRouter>();
// GitHub, or a folder of releases on this computer for the release checks (see LocalReleaseFeed).
if (LocalReleaseFeed.Folder is { } feedFolder) builder.Services.AddSingleton<IReleaseFeed>(new LocalReleaseFeed(feedFolder));
else builder.Services.AddSingleton<IReleaseFeed, GitHubReleases>();
builder.Services.AddSingleton<ServerUpdater>();
builder.Services.AddHostedService<AutoUpdate>();
builder.Services.AddSingleton<IReleaseNotes, GitHubReleaseNotes>();   // the "What's new" card after an update
builder.Services.AddHttpClient<IDiscord, Discord>();

// Where to listen. A hosting service says so itself (PORT, or ASPNETCORE_URLS). Otherwise
// this is someone's own machine: only that machine can reach the server, unless the GM chose
// port forwarding during setup, in which case it has to answer the rest of the network too.
var urlsSetByHost = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
                    || args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase));
string listening;
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } hostPort)
{
    listening = $"http://0.0.0.0:{hostPort}";
    builder.WebHost.UseUrls(listening);
}
else if (!urlsSetByHost)
{
    var open = ReadSetting(Setup.ReachKey) == Setup.PortForward;
    var port = FreePortFrom(DefaultPort);
    listening = $"http://{(open ? "0.0.0.0" : "localhost")}:{port}";
    builder.WebHost.UseUrls(listening);
}
else
{
    listening = Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "the address given with --urls";
}

var app = builder.Build();

// Behind a tunnel or a proxy (Cloudflare, Caddy), people reach the server over https but the
// last hop to this program is plain http. The proxy says which it really was in a header;
// without reading it the server would think its own address began with http, and a Discord
// sign-in sent back there is refused. Only a proxy on this same computer is believed — the
// default — so nobody further away can claim to be one.
app.UseForwardedHeaders(new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
                       | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor,
});

var version = ServerUpdater.CurrentVersion;

app.Lifetime.ApplicationStarted.Register(() =>
{
    using var connection = Open();
    Console.WriteLine();
    Console.WriteLine($"GM Hub Server v{version} ({Stage})");
    Console.WriteLine($"Data folder: {paths.DataDir}");
    if (backup is not null) Console.WriteLine($"Database upgraded. Backup taken first: {backup}");
    Console.WriteLine($"Listening on {listening}");
    Console.WriteLine(Setup.IsComplete(connection, paths)
        ? "Set up and running."
        : $"This server has not been set up yet. Open it in a browser to begin: {listening.Replace("0.0.0.0", "localhost")}");
    Console.WriteLine();
});

// A request that changes something must carry this header. A form on another website cannot
// add it, so another site cannot make a logged-in GM's browser act on the server.
app.Use(async (context, next) =>
{
    var changes = !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method);
    if (changes && context.Request.Path.StartsWithSegments("/api")
        && context.Request.Headers["X-GMHub-Request"] != "1")
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = "This request did not come from the GM Hub page." });
        return;
    }
    await next();
});

var startedStamp = DateTime.UtcNow.Ticks.ToString();   // changes each time the server starts
var prefKeys = new HashSet<string> { "players-columns", "player-profile", "scheduler", "tryout-cards", Appearance.PrefKey };   // the preferences a page may keep
// Pages, scripts and styles are always checked with the server before a browser reuses its
// saved copy. Without this a browser can go on running an old script for hours after the
// server has a newer one — a fix is made here and the person looking at the page still sees
// the bug. "no-cache" does not mean "never keep it": an unchanged file costs one short
// "still the same" reply, not a second download.
app.Use((context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.OnStarting(() =>
        {
            if (!context.Response.Headers.ContainsKey("Cache-Control"))
                context.Response.Headers.CacheControl = "no-cache";
            // A browser that last loaded these pages from an earlier run of the server may
            // still hold scripts saved before it was told to re-check them. The first page it
            // opens after each restart tells it to drop what it saved; a cookie remembers
            // that this has been done, so it happens once and not on every page.
            var path = context.Request.Path;
            var isPage = HttpMethods.IsGet(context.Request.Method)
                && (path == "/" || path.Equals("/hub/", StringComparison.OrdinalIgnoreCase) || path.Value!.EndsWith(".html", StringComparison.OrdinalIgnoreCase));
            if (isPage && context.Request.Cookies["gmhub_fresh"] != startedStamp)
            {
                context.Response.Headers["Clear-Site-Data"] = "\"cache\"";
                context.Response.Cookies.Append("gmhub_fresh", startedStamp, new CookieOptions
                {
                    Path = "/", SameSite = SameSiteMode.Lax, Expires = DateTimeOffset.UtcNow.AddYears(1),
                });
            }
            return Task.CompletedTask;
        });
    }
    return next();
});

// The server's own front page (sign-in, setup, the Team page, the scout's page) opens in the
// theme its reader chose, written onto the page here so it never flashes the other one first.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "";
    if (HttpMethods.IsGet(context.Request.Method) && (path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase)))
    {
        var file = Path.Combine(app.Environment.WebRootPath, "index.html");
        if (File.Exists(file))
        {
            var page = await File.ReadAllTextAsync(file);
            using (var connection = Open())
                page = page.Replace("<html lang=\"en\">", Appearance.HtmlTag(Appearance.ThemeOf(connection, Caller(context, connection)?.DiscordId)));
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            await context.Response.WriteAsync(page);
            return;
        }
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

// The hub's own pages, as built for the desktop app, served under /hub/. One file is swapped:
// the bridge. On the desktop it talks to the app's window; here it talks to this server.
var hubPages = Path.Combine(AppContext.BaseDirectory, "hub");
if (Directory.Exists(hubPages))
{
    // Every file of the hub is asked for under an address that changes each time the server
    // starts: /hub/v-<stamp>/scripts/roster.js. The stamp is not part of any real path — it is
    // taken off again here — but it means a browser's saved copy of an older script can never
    // be mistaken for the current one, because the current one has an address it has never
    // seen. The page itself says where to look, in its <base>.
    var hubVersion = $"/hub/v-{startedStamp}";
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value ?? "";
        if (path.StartsWith("/hub/v-", StringComparison.OrdinalIgnoreCase))
        {
            var rest = path.IndexOf('/', "/hub/v-".Length);
            path = rest < 0 ? "/hub/" : "/hub" + path[rest..];
            context.Request.Path = path;
        }

        // The hub's page, with the versioned address written into it. The page is the server's
        // own (wwwroot/hub-page.html): the hub's screens and Settings markup, with every id the
        // hub's scripts rely on, inside a sidebar shell of the server's. Those scripts, and
        // everything else under /hub/, are still the hub's own files.
        if (path.Equals("/hub/", StringComparison.OrdinalIgnoreCase) || path.Equals("/hub/index.html", StringComparison.OrdinalIgnoreCase))
        {
            var page = await File.ReadAllTextAsync(Path.Combine(app.Environment.WebRootPath, "hub-page.html"));
            context.Response.ContentType = "text/html; charset=utf-8";
            // The desktop app's page says nothing about screen width, because a window has no
            // need to. A phone's browser does: without this line it draws the page as though it
            // were 980 pixels wide and shrinks it, and the phone layout never switches on.
            page = page.Replace("<head>",
                $"<head>\n  <base href=\"{hubVersion}/\" />\n  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1, viewport-fit=cover\" />");
            // The server does more in the off season than the desktop app (see OffSeason), so
            // the Off season box says so.
            page = page.Replace(" Left unchecked, everything stays with the Contracts sheet",
                " Every contract also counts down a season: anyone whose contract runs out becomes a free agent."
                + " Permanent free agents become Draft Eligible, and players with no effective MMR in the Tier Maker"
                + " are left out, as they are not playing next season."
                + " While it is checked, each player's roster status comes from the Active Roster Status sheet in Source sheets."
                + " Check it after the season ends and before tier lock,"
                + " while the Contracts sheet still shows the season just played, and uncheck it once the draft is done."
                + " Left unchecked, everything stays with the Contracts sheet");
            // With a logo, the tab carries the franchise's name and the logo's icon from the
            // first moment, and the page is told what the logo block at the top needs, so it is
            // drawn without waiting to ask. With none, the page is exactly as it always was.
            using (var connection = Open())
            {
                // The reader's own theme, light or dark (Settings > Appearance), from the first paint.
                var reader = Caller(context, connection);
                page = page.Replace("<html lang=\"en\">", Appearance.HtmlTag(Appearance.ThemeOf(connection, reader?.DiscordId)));
                // An elevated scout's page is told who it is for before any of it is drawn: the
                // tabs the GM has left on, so the sidebar never shows a page they cannot open
                // and the hub does not open on one; and whether MMR is hidden from them just now
                // (Elevated.HidesMmr: "true" while the Off season box is checked, "false" in
                // season), so the page knows whether to draw its MMR columns, sorts and figures
                // without working it out. It is only what to draw; what they may be sent is
                // decided at each request (see Elevated). Nobody else's page is touched.
                if (Elevated.Is(reader))
                    page = page.Replace("<html lang=\"en\"", "<html lang=\"en\" data-role=\"elevated\"")
                        .Replace("</head>",
                            "  <link rel=\"stylesheet\" href=\"styles/web-elevated.css\" />\n"
                            + $"  <meta name=\"gmhub-access\" content=\"elevated\" data-tabs=\"{string.Join(",", Elevated.Tabs(connection))}\""
                            + $" data-hides-mmr=\"{(Elevated.HidesMmr(connection) ? "true" : "false")}\" />\n</head>");
                if (Branding.Version(connection) is { } stamp)
                {
                    var franchise = WebUtility.HtmlEncode(SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "");
                    // Given as a function, so a "$" in the name is only ever a "$".
                    var title = $"<title>{(franchise.Length > 0 ? $"{franchise} · " : "")}GM Hub</title>";
                    page = System.Text.RegularExpressions.Regex.Replace(page, "<title>[^<]*</title>", _ => title,
                        System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
                    page = page.Replace("</head>",
                        $"  <link rel=\"icon\" href=\"/branding/icon?v={stamp}\" />\n"
                        + $"  <link rel=\"apple-touch-icon\" href=\"/branding/icon?v={stamp}\" />\n"
                        + "  <meta name=\"theme-color\" content=\"#07090b\" />\n"
                        + $"  <meta name=\"gmhub-brand\" content=\"{stamp}\" data-franchise=\"{franchise}\" />\n</head>");
                }
            }
            await context.Response.WriteAsync(page);
            return;
        }

        // The server's own files, served in among the hub's: the bridge in place of the desktop
        // one, the screens and pieces the browser version adds, and the page's stylesheets.
        var ownStyle = path.Equals("/hub/styles/web-shell.css", StringComparison.OrdinalIgnoreCase) ? "hub-shell.css"
            : path.Equals("/hub/styles/web-teams.css", StringComparison.OrdinalIgnoreCase) ? "hub-teams.css"
            : path.Equals("/hub/styles/web-longlist.css", StringComparison.OrdinalIgnoreCase) ? "hub-longlist.css"
            : path.Equals("/hub/styles/web-players.css", StringComparison.OrdinalIgnoreCase) ? "hub-players.css"
            : path.Equals("/hub/styles/web-offseason.css", StringComparison.OrdinalIgnoreCase) ? "hub-offseason.css"
            : path.Equals("/hub/styles/web-season.css", StringComparison.OrdinalIgnoreCase) ? "hub-season.css"
            : path.Equals("/hub/styles/web-settings.css", StringComparison.OrdinalIgnoreCase) ? "hub-settings.css"
            // What an elevated scout's pages look like without MMR; only their page links it.
            : path.Equals("/hub/styles/web-elevated.css", StringComparison.OrdinalIgnoreCase) ? "hub-elevated.css"
            : null;
        if (ownStyle is not null)
        {
            context.Response.ContentType = "text/css; charset=utf-8";
            await context.Response.SendFileAsync(Path.Combine(app.Environment.WebRootPath, ownStyle));
            return;
        }
        var own = path.Equals("/hub/scripts/bridge.js", StringComparison.OrdinalIgnoreCase) ? "hub-bridge.js"
            : path.Equals("/hub/scripts/web-rosters.js", StringComparison.OrdinalIgnoreCase) ? "hub-rosters.js"
            : path.Equals("/hub/scripts/web-columns.js", StringComparison.OrdinalIgnoreCase) ? "hub-columns.js"
            : path.Equals("/hub/scripts/web-profiles.js", StringComparison.OrdinalIgnoreCase) ? "hub-profiles.js"
            : path.Equals("/hub/scripts/web-notelocks.js", StringComparison.OrdinalIgnoreCase) ? "hub-notelocks.js"
            : path.Equals("/hub/scripts/web-mobile.js", StringComparison.OrdinalIgnoreCase) ? "hub-mobile.js"
            : path.Equals("/hub/scripts/web-lists.js", StringComparison.OrdinalIgnoreCase) ? "hub-phone-lists.js"
            : path.Equals("/hub/scripts/web-offseason.js", StringComparison.OrdinalIgnoreCase) ? "hub-phone-offseason.js"
            : path.Equals("/hub/scripts/web-more.js", StringComparison.OrdinalIgnoreCase) ? "hub-phone-more.js"
            : path.Equals("/hub/scripts/web-tiers.js", StringComparison.OrdinalIgnoreCase) ? "hub-tiers.js"
            : path.Equals("/hub/scripts/tier-colors.js", StringComparison.OrdinalIgnoreCase) ? "tier-colors.js"
            : path.Equals("/hub/scripts/web-scheduler.js", StringComparison.OrdinalIgnoreCase) ? "hub-scheduler.js"
            : path.Equals("/hub/scripts/web-tryouts.js", StringComparison.OrdinalIgnoreCase) ? "hub-tryout-times.js"
            : path.Equals("/hub/scripts/web-dnd.js", StringComparison.OrdinalIgnoreCase) ? "hub-dnd.js"
            : path.Equals("/hub/scripts/web-ratings.js", StringComparison.OrdinalIgnoreCase) ? "hub-ratings.js"
            : path.Equals("/hub/scripts/web-assign.js", StringComparison.OrdinalIgnoreCase) ? "hub-assign.js"
            : path.Equals("/hub/scripts/web-tradekind.js", StringComparison.OrdinalIgnoreCase) ? "hub-trade-kind.js"
            : path.Equals("/hub/scripts/web-brand.js", StringComparison.OrdinalIgnoreCase) ? "hub-brand.js"
            : path.Equals("/hub/scripts/web-shell.js", StringComparison.OrdinalIgnoreCase) ? "hub-shell.js"
            : path.Equals("/hub/scripts/web-whatsnew.js", StringComparison.OrdinalIgnoreCase) ? "hub-whatsnew.js"
            // The theme and the franchise's backdrop: the same file the server's own pages load as /appearance.js.
            // Text being typed kept through the pages' own refreshes.
            : path.Equals("/hub/scripts/web-drafts.js", StringComparison.OrdinalIgnoreCase) ? "hub-drafts.js"
            // A refresh opens the page that was open, not Team Builder.
            : path.Equals("/hub/scripts/web-stay.js", StringComparison.OrdinalIgnoreCase) ? "hub-stay.js"
            // What every pop-up needs on a phone: kept clear of the keyboard, a grab bar that can be pulled, a faded edge on a wide table.
            : path.Equals("/hub/scripts/web-sheets.js", StringComparison.OrdinalIgnoreCase) ? "hub-sheets.js"
            : path.Equals("/hub/scripts/web-appearance.js", StringComparison.OrdinalIgnoreCase) ? "appearance.js"
            // The phone's rating slider, moved only by its circle: the same file the scouts' page loads as /rating-slider.js.
            : path.Equals("/hub/scripts/web-slider.js", StringComparison.OrdinalIgnoreCase) ? "rating-slider.js"
            // Settings > Scouting: the criteria scouts rate on, which the GM chooses (see ScoutCriteria).
            : path.Equals("/hub/scripts/web-criteria.js", StringComparison.OrdinalIgnoreCase) ? "hub-criteria.js"
            // Team Builder's player list, whose scouting line names the criteria in use rather than a fixed five:
            : path.Equals("/hub/scripts/teampane.js", StringComparison.OrdinalIgnoreCase) ? "hub-teampane.js"
            // Hub pages the server serves its own copy of. The Longlist, with the newest-first
            // order, the free agent and draft eligible filters and the find box:
            : path.Equals("/hub/scripts/longlist.js", StringComparison.OrdinalIgnoreCase) ? "hub-longlist.js"
            // And Tryouts: with players left out or always in, dealt by the server (see Tryouts).
            : path.Equals("/hub/scripts/tryout.js", StringComparison.OrdinalIgnoreCase) ? "hub-tryout.js"
            // Who the page is for, read before anything is drawn: an elevated scout's tabs.
            : path.Equals("/hub/scripts/web-access.js", StringComparison.OrdinalIgnoreCase) ? "hub-access.js"
            // Settings > Elevated scouts: the GM's switch for the role and for each of its tabs.
            : path.Equals("/hub/scripts/web-elevated.js", StringComparison.OrdinalIgnoreCase) ? "hub-elevated.js"
            // Team Builder's rail, which leaves out the MMR left while an elevated scout is shown none:
            : path.Equals("/hub/scripts/roster.js", StringComparison.OrdinalIgnoreCase) ? "hub-roster.js"
            // The hub's Players table, Players page, Draft board and scouting card, each wrapped
            // by a file of the server's that leaves the hub's own code as it is and only takes
            // out what an elevated scout is never sent (see hub-playertable.js and the rest).
            : path.Equals("/hub/scripts/playertable.js", StringComparison.OrdinalIgnoreCase) ? "hub-playertable.js"
            : path.Equals("/hub/scripts/players.js", StringComparison.OrdinalIgnoreCase) ? "hub-players.js"
            : path.Equals("/hub/scripts/draft.js", StringComparison.OrdinalIgnoreCase) ? "hub-draft.js"
            : path.Equals("/hub/scripts/scouting.js", StringComparison.OrdinalIgnoreCase) ? "hub-scouting.js"
            : null;
        if (own is not null)
        {
            context.Response.ContentType = "text/javascript; charset=utf-8";
            await context.Response.SendFileAsync(Path.Combine(app.Environment.WebRootPath, own));
            return;
        }
        // A wrapper reaches the hub's own file under a second name, "desk-<name>.js", since
        // the first name is the wrapper's now. Only for the four files wrapped above.
        foreach (var wrapped in new[] { "playertable", "players", "draft", "scouting" })
            if (path.Equals($"/hub/scripts/desk-{wrapped}.js", StringComparison.OrdinalIgnoreCase))
                context.Request.Path = $"/hub/scripts/{wrapped}.js";
        await next();
    });
    app.UseFileServer(new FileServerOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(hubPages),
        RequestPath = "/hub",
        RedirectToAppendTrailingSlash = true,
    });
}

// The hub's requests, answered by the hub's own code. Its events (a sync's progress) go out
// to the GM's and AGMs' open pages.
var HubJson = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
var hub = new HubApi(app.Services.GetRequiredService<LiveUpdates>().Publish);
var updater = app.Services.GetRequiredService<ServerUpdater>();
HubOnServer.Adapt(hub.Router, app.Services.GetRequiredService<SyncService>(), paths, updater);
app.Services.GetRequiredService<HubRouter>().Router = hub.Router;

// ---- updates ----
//
// Whether the server installs new releases by itself. The GM's to see and to change.

app.MapGet("/api/updates", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsOwner: true }) return GmOnly();
    return Results.Ok(new
    {
        current = ServerUpdater.CurrentVersion,
        automatic = ServerUpdater.AutoInstallOn(connection),
        // Said when this copy cannot update itself at all, so the setting is not a false promise.
        unavailable = ServerUpdater.WhyNotHere(),
    });
});

// The GM pressing "Check for updates": asked of GitHub now, not answered from what was
// learned earlier.
app.MapPost("/api/updates/check", async (HttpContext http) =>
{
    using (var connection = Open())
    {
        if (Caller(http, connection) is not { IsOwner: true }) return GmOnly();
    }
    var check = await updater.CheckAsync(fresh: true);
    return Results.Ok(new
    {
        current = check.Current, latest = check.Latest, available = check.Available,
        canInstall = check.Available && check.DownloadUrl is not null && ServerUpdater.WhyNotHere() is null,
        unavailable = ServerUpdater.WhyNotHere(), problem = check.Problem, url = check.Url,
    });
});

app.MapPost("/api/updates/automatic", (HttpContext http, AutomaticRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsOwner: true }) return GmOnly();
    SettingsRepository.Set(connection, ServerUpdater.AutoInstallKey, body.On ? "1" : "0");
    return Results.Ok(new { automatic = body.On });
});

// ---- status, for hubs and health checks ----

app.MapGet("/api/status", (HttpContext http) =>
{
    using var connection = Open();
    // An update under way, for the update bar on a page opened in the middle of one. What went
    // wrong, if it failed, only for the GM and AGMs: it can name folders on the server.
    var p = updater.Progress;
    var staff = Members.IsStaff(Caller(http, connection));
    return Results.Ok(new
    {
        product = "GM Hub Server", version, stage = Stage, setupComplete = Setup.IsComplete(connection, paths),
        updating = p is null ? null : new { version = p.Version, step = p.Step, fraction = p.Fraction, problem = staff ? p.Problem : null },
    });
});

app.MapGet("/api/me", (HttpContext http) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    if (me is null) return Results.Unauthorized();

    // A scout is told whether they have been given anyone to scout, and nothing about how
    // that was decided: a scout is never shown a tier or an MMR, here or anywhere else.
    bool? canScout = !me.IsActive || me.Role != Members.Scout ? null : Scouting.TiersOf(connection, me).Count > 0;

    // For the GM's own pages: whether "elevated scout" is a role to offer (to give a member,
    // and to view as). Only the GM's reply has it at all (see OnlyTheGms below): everyone
    // else's, a scout's above all, is what it was before the role existed.
    var elevatedScouts = me.IsRealOwner && Elevated.IsOn(connection);
    var franchise = me.IsActive ? SettingsRepository.Get(connection, Setup.FranchiseKey) : null;
    IResult OnlyTheGms(object reply)
    {
        if (me.IsRealOwner) return Results.Ok(reply);
        var node = System.Text.Json.JsonSerializer.SerializeToNode(reply, HubJson)!.AsObject();
        node.Remove("elevatedScouts");
        return Results.Json(node);
    }

    // An elevated scout's hub is drawn from two more: the tabs the GM has left on for the
    // role, and the tiers this one holds. Nobody else is sent either, not even as an empty
    // field: a scout's reply never has the word "tier" in it.
    if (Elevated.Is(me))
        return OnlyTheGms(new
        {
            name = me.DisplayName, role = me.Role, status = me.Status,
            viewingAs = me.IsViewingAs ? me.Role : null,
            canViewAs = me.IsRealOwner, elevatedScouts, franchise, canScout,
            tabs = Elevated.Tabs(connection),
            tiers = Elevated.TiersOf(connection, me).Select(t => new { id = t.Id, name = t.Name }),
            // Where their tiers' players come from: the Rolling Tier List while Off season is
            // checked, and whether there is one to go by yet. Without one they are shown
            // nobody, and the page says why.
            rollingTiers = Elevated.UsesRollingTiers(connection),
            rollingTiersRead = !Elevated.UsesRollingTiers(connection) || RollingTiers.HasBeenRead(connection),
            // Whether MMR, and everything worked out from it, is kept from them just now: true
            // while Off season is checked, false in season, when they are sent it as an AGM is.
            // Said outright, so their page does not have to infer it from anything else.
            hidesMmr = Elevated.HidesMmr(connection),
        });

    return OnlyTheGms(new
    {
        name = me.DisplayName, role = me.Role, status = me.Status,
        viewingAs = me.IsViewingAs ? me.Role : null,
        canViewAs = me.IsRealOwner, elevatedScouts, franchise, canScout,
    });
});

// ---- elevated scouts ----
//
// The GM's alone, in Settings: whether the role exists at all, and which of the hub's tabs an
// elevated scout may open. Which tiers each one holds is set on the Team page. See Elevated.

app.MapGet("/api/elevated-scouts", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return Results.Ok(Elevated.State(connection));
});

// Says what is wanted, whole: the switch and every tab. A tab left out of the request stays as
// it is, so a page that knows fewer tabs than the server cannot switch the others off.
app.MapPost("/api/elevated-scouts", (HttpContext http, ElevatedRequest? body, LiveUpdates live, SyncService sync) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    if (body is null) return Results.BadRequest(new { error = "Say whether elevated scouts are on, and which tabs they have." });
    if (body.Tabs?.Keys.FirstOrDefault(t => !Elevated.AllTabs.Contains(t)) is { } unknown)
        return Results.BadRequest(new { error = $"'{unknown}' is not a tab an elevated scout can be given." });

    var on = Elevated.Tabs(connection);
    var wasOn = Elevated.IsOn(connection);
    Elevated.Save(connection, body.Enabled ?? wasOn,
        Elevated.AllTabs.Where(t => body.Tabs is not null && body.Tabs.TryGetValue(t, out var wanted) ? wanted : on.Contains(t)));
    // The Rolling Tier List is read on a sync only while the role is on (see RollingTiers), so
    // switching it on in the off season starts one, the way changing the list's sheet does:
    // otherwise elevated scouts would be shown nobody, or a list from before the role was
    // switched off, until the next sync came round by itself.
    if (!wasOn && Elevated.IsOn(connection) && OffSeason.IsOn(connection)
        && RollingTiers.SheetId(connection) is not null && Setup.IsComplete(connection, paths))
        sync.StartAfresh("elevated scouts switched on");
    // Who is what has changed for every elevated scout at once: open pages read again.
    live.Changed();
    return ScoutsChanged(live, Results.Ok(Elevated.State(connection)));
});

// ---- the franchise's tiers for the season to come (Team Builder, Off season tiers) ----
//
// The GM's to set; AGMs can see how it stands. See OffSeasonTiers.

app.MapGet("/api/offseason-tiers", (HttpContext http) =>
{
    using var connection = Open();
    if (!Members.IsStaff(Caller(http, connection))) return Results.Json(new { error = "The hub is for the GM and AGMs." }, statusCode: 403);
    return Results.Ok(OffSeasonTiers.State(connection, Caller(http, connection)?.IsOwner == true));
});

app.MapPost("/api/offseason-tiers", (HttpContext http, OffSeasonTierRequest? body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    if (body?.TierId is not { } tierId || body.On is not { } on) return Results.BadRequest(new { error = "Say which tier, and whether the franchise has it." });
    if (OffSeasonTiers.Set(connection, tierId, on, body.TeamName) is { } problem) return Results.BadRequest(new { error = problem });
    // Which tiers a scout can hold, and what every open page lists, has changed.
    live.Changed();
    live.Publish("offseason.tiers", new { });
    return Results.Ok(OffSeasonTiers.State(connection, true));
});

// "View as": the GM looks at the server as an AGM or a scout would. Checked against who the
// caller really is — it is the one request that has to see past the role being looked at,
// or the GM could never switch back.
app.MapPost("/api/view-as", (HttpContext http, ViewAsRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsRealOwner != true)
        return Results.Json(new { error = "Only the GM can do this." }, statusCode: 403);
    if (!string.IsNullOrEmpty(body.Role) && !Members.MayViewAs(connection, body.Role))
        return Results.BadRequest(new { error = Elevated.IsOn(connection) ? "Choose AGM, elevated scout or scout." : "Choose AGM or scout." });

    Members.SetViewAs(connection, http.Request.Cookies[SessionCookie], body.Role);
    return Results.Ok(new { viewingAs = string.IsNullOrEmpty(body.Role) ? null : body.Role });
});

// ---- the franchise's logo ----
//
// Put up and taken down by the GM in Settings. Shown to everyone, signed in or not: the
// sign-in page carries it too, and a logo is not a secret. See Branding.

app.MapGet("/api/branding", () =>
{
    using var connection = Open();
    var stamp = Branding.Version(connection);
    // With no logo the pages look as they always have, and the franchise's name is not given
    // to anyone who has not signed in.
    return Results.Ok(new
    {
        franchise = stamp is null ? null : SettingsRepository.Get(connection, Setup.FranchiseKey),
        hasLogo = stamp is not null,
        version = stamp,
    });
});

// The two pictures the Settings page made from the GM's file: the logo, and the square icon
// the GM chose from it. Sent together, as base64 in JSON, so one is never kept without the other.
app.MapPost("/api/branding", async (HttpContext http, LiveUpdates live) =>
{
    Member? me;
    using (var connection = Open()) me = Caller(http, connection);
    if (me?.IsOwner != true) return GmOnly();

    // Read with a hard cap, never trusting the declared length.
    using var buffer = new MemoryStream();
    var chunk = new byte[16384];
    int read;
    while ((read = await http.Request.Body.ReadAsync(chunk)) > 0)
    {
        buffer.Write(chunk, 0, read);
        if (buffer.Length > Branding.MaxUploadBytes) return Results.BadRequest(new { error = "That picture is larger than 2 MB. Choose a smaller picture." });
    }

    string? Text(System.Text.Json.JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
    string? logoText, iconText;
    try
    {
        using var sent = System.Text.Json.JsonDocument.Parse(buffer.ToArray());
        if (sent.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) throw new System.Text.Json.JsonException();
        (logoText, iconText) = (Text(sent.RootElement, "logo"), Text(sent.RootElement, "icon"));
    }
    catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "The pictures did not arrive whole. Choose the picture again." }); }

    var (logo, logoType, logoProblem) = Branding.Check(logoText, "logo");
    if (logoProblem is not null) return Results.BadRequest(new { error = logoProblem });
    var (icon, iconType, iconProblem) = Branding.Check(iconText, "icon");
    if (iconProblem is not null) return Results.BadRequest(new { error = iconProblem });

    using var db = Open();
    var stamp = Branding.Set(db, logo!, logoType!, icon!, iconType!, me);
    live.Publish("branding.saved", new { });
    live.BrandingChanged();
    return Results.Ok(new { hasLogo = true, version = stamp, franchise = SettingsRepository.Get(db, Setup.FranchiseKey) });
});

// Taking the logo down puts every page back to how it looks without one.
IResult RemoveBranding(HttpContext http, LiveUpdates live)
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    if (Branding.Remove(connection))
    {
        live.Publish("branding.saved", new { });
        live.BrandingChanged();
    }
    return Results.Ok(new { hasLogo = false });
}
app.MapPost("/api/branding/remove", RemoveBranding);
app.MapDelete("/api/branding", RemoveBranding);

// ---- the franchise's backdrop ----
//
// What is behind the panels on every page (Settings > Appearance). Chosen by the GM, seen by
// everyone, signed in or not, like the logo: it is not a secret. Each person can turn it off
// for themselves in their own appearance preference. See Backdrop.

app.MapGet("/api/backdrop", () =>
{
    using var connection = Open();
    return Results.Ok(new
    {
        settings = Backdrop.Get(connection),
        picture = Backdrop.PictureVersion(connection),
        logo = Branding.Version(connection),
        minImageDim = Backdrop.MinImageDim,
    });
});

app.MapPost("/api/backdrop", async (HttpContext http, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    BackdropSettings? sent;
    try { sent = await http.Request.ReadFromJsonAsync<BackdropSettings>(); }
    catch (System.Text.Json.JsonException) { sent = null; }
    if (sent is null) return Results.BadRequest(new { error = "The backdrop did not arrive whole. Try again." });
    var (settings, problem) = Backdrop.Check(sent);
    if (problem is not null) return Results.BadRequest(new { error = problem });
    if (settings!.Kind == "image" && Backdrop.PictureVersion(connection) is null)
        return Results.BadRequest(new { error = "Upload a picture first." });
    if (settings.Kind == "watermark" && Branding.Version(connection) is null)
        return Results.BadRequest(new { error = "Put up a franchise logo first (Settings > Franchise logo)." });
    Backdrop.Set(connection, settings);
    live.Publish("backdrop.saved", new { });
    return Results.Ok(new { settings, picture = Backdrop.PictureVersion(connection) });
});

// The picture, shrunk by the page and sent as base64 in JSON, like the logo.
app.MapPost("/api/backdrop/picture", async (HttpContext http, LiveUpdates live) =>
{
    Member? me;
    using (var connection = Open()) me = Caller(http, connection);
    if (me?.IsOwner != true) return GmOnly();

    using var buffer = new MemoryStream();
    var chunk = new byte[16384];
    int read;
    while ((read = await http.Request.Body.ReadAsync(chunk)) > 0)
    {
        buffer.Write(chunk, 0, read);
        if (buffer.Length > Backdrop.MaxUploadBytes) return Results.BadRequest(new { error = "That picture is larger than 4 MB. Choose a smaller picture." });
    }
    string? text;
    try
    {
        using var sent = System.Text.Json.JsonDocument.Parse(buffer.ToArray());
        text = sent.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
            && sent.RootElement.TryGetProperty("image", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
    }
    catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "The picture did not arrive whole. Choose it again." }); }

    var (image, type, problem) = Backdrop.CheckPicture(text);
    if (problem is not null) return Results.BadRequest(new { error = problem });
    using var db = Open();
    var stamp = Backdrop.SetPicture(db, image!, type!, me);
    live.Publish("backdrop.saved", new { });
    return Results.Ok(new { picture = stamp });
});

// Taking the picture down; a backdrop that was the picture goes back to the default glow.
IResult RemoveBackdropPicture(HttpContext http, LiveUpdates live)
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    Backdrop.RemovePicture(connection);
    if (Backdrop.Get(connection).Kind == "image") Backdrop.Set(connection, Backdrop.Default);
    live.Publish("backdrop.saved", new { });
    return Results.Ok(new { settings = Backdrop.Get(connection), picture = (string?)null });
}
app.MapPost("/api/backdrop/picture/remove", RemoveBackdropPicture);
app.MapDelete("/api/backdrop/picture", RemoveBackdropPicture);

app.MapGet("/branding/backdrop", (HttpContext http) =>
{
    using var connection = Open();
    var headers = http.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    if (Backdrop.GetPicture(connection) is not { } kept) return Results.NotFound();
    var stamp = kept.Version;
    var tag = $"\"{stamp}-backdrop\"";
    headers.ETag = tag;
    headers.CacheControl = http.Request.Query["v"] == stamp ? "public, max-age=31536000, immutable" : "no-cache";
    headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
    if (http.Request.Headers.IfNoneMatch.ToString().Contains(tag, StringComparison.Ordinal))
        return Results.StatusCode(StatusCodes.Status304NotModified);
    return Results.Bytes(kept.Image, kept.ImageType);
});

// The pictures themselves. The icon is also the site's own icon wherever a browser or a phone
// looks for one by its usual name.
app.MapGet("/branding/logo", (HttpContext http) => BrandingPicture(http, icon: false));
app.MapGet("/branding/icon", (HttpContext http) => BrandingPicture(http, icon: true));
app.MapGet("/favicon.ico", (HttpContext http) => BrandingPicture(http, icon: true));
app.MapGet("/apple-touch-icon.png", (HttpContext http) => BrandingPicture(http, icon: true));
app.MapGet("/apple-touch-icon-precomposed.png", (HttpContext http) => BrandingPicture(http, icon: true));

// Any change to the team is announced to every open page as soon as it has been made.
app.Use(async (context, next) =>
{
    await next();
    var path = context.Request.Path;
    if (HttpMethods.IsPost(context.Request.Method)
        && (path.StartsWithSegments("/api/team") || path.StartsWithSegments("/api/scout/add") || path.StartsWithSegments("/api/scout/remove"))
        && context.Response.StatusCode == StatusCodes.Status200OK)
        context.RequestServices.GetRequiredService<LiveUpdates>().Changed();
});

// The connection a page keeps open to be told of changes. It says only that something
// changed, never what; the page then asks for its own view as usual.
app.MapGet("/api/events", async (HttpContext http, LiveUpdates live, CancellationToken ct) =>
{
    var token = http.Request.Cookies[SessionCookie];
    using (var connection = Open())
    {
        if (Caller(http, connection) is null) { http.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
    }

    http.Response.Headers.ContentType = "text/event-stream";
    http.Response.Headers.CacheControl = "no-cache";
    http.Response.Headers["X-Accel-Buffering"] = "no";   // a proxy in front must not hold these back

    // Whether this page hears the hub's own events is decided as each one is sent, from the
    // login as it stands then: an AGM made a scout or removed, or the GM looking as a scout,
    // stops hearing them on a page that was opened before the change. An elevated scout's page
    // hears a few, emptied of what they said (see LiveUpdates.ForElevated).
    var (id, lines) = live.Listen(() =>
    {
        using var connection = Open();
        return Members.AudienceOfSession(connection, token);
    });
    try
    {
        await http.Response.WriteAsync(": connected\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            // With nothing to say for a while, a comment line still goes out, to keep the
            // connection from being closed as idle.
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quiet.CancelAfter(TimeSpan.FromSeconds(25));
            string line;
            try { line = await lines.ReadAsync(quiet.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { line = ": still here\n\n"; }

            await http.Response.WriteAsync(line, ct);
            await http.Response.Body.FlushAsync(ct);
        }
    }
    catch (OperationCanceledException) { /* the page went away */ }
    finally { live.StopListening(id); }
});

// ---- the team ----

// What a scout link opens. Nothing is used up by looking: the link is only spent when
// whoever opened it finishes logging in.
app.MapGet("/join/{code}", (HttpContext http, string code) =>
{
    using var connection = Open();
    if (!Team.InviteIsGood(connection, code))
        return Page(http, "This scout link has already been used or has run out. Ask the GM for a new one.");

    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "this franchise";
    // Posted in Discord, the link shows who it is from: the franchise's name, and its logo
    // when there is one and an address Discord can fetch the logo from.
    var stamp = Branding.Version(connection);
    var head = Branding.PreviewTags($"Scout for {franchise}", "Log in with Discord to ask to join. The GM then accepts you.",
        ServerAddress.Read(SettingsRepository.Get(connection, Setup.AddressKey)).Address, stamp);
    return Page(http,
        $"You have been invited to scout for {franchise}. Log in with Discord to ask to join. The GM then accepts you.",
        ($"/auth/discord/start?invite={Uri.EscapeDataString(code)}", "Log in with Discord"), head);
});

app.MapGet("/api/team", (HttpContext http, SyncService sync) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    if (!Members.IsStaff(me))
        return Results.Json(new { error = "Only the GM and AGMs can see the team." }, statusCode: 403);

    var everyone = Team.Everyone(connection);
    var assigned = Team.AssignedTiers(connection);
    var onlineSince = DateTime.UtcNow.AddMinutes(-2).ToString("O");
    var manage = me.IsOwner;

    return Results.Ok(new
    {
        franchise = SettingsRepository.Get(connection, Setup.FranchiseKey),
        canManage = manage,
        canManageServer = me.IsOwner,
        // Whether "elevated scout" is a role a member can be given (see Elevated).
        elevatedScouts = Elevated.IsOn(connection),
        tiers = Team.FranchiseTiers(connection).Select(t => new { id = t.Id, name = t.Name }),
        members = everyone.Where(m => m.Status == Members.Active).Select(m => new
        {
            id = m.DiscordId, name = m.DisplayName, role = m.Role,
            you = m.DiscordId == me.DiscordId,
            online = m.LastSeen is not null && string.CompareOrdinal(m.LastSeen, onlineSince) > 0,
            lastSeenUtc = m.LastSeen,
            tiers = assigned[m.DiscordId],
        }),
        // Who is waiting and which links are out are the GM's to see and act on.
        pending = manage
            ? everyone.Where(m => m.Status == Members.Pending).Select(m => new { id = m.DiscordId, name = m.DisplayName, askedUtc = m.CreatedAt })
            : null,
        invites = manage
            ? Team.Invites(connection).Select(i => new { code = i.Code, link = JoinLink(http, connection, i.Code), createdUtc = i.CreatedAt, expiresUtc = i.ExpiresAt })
            : null,
        inviteHours = (int)Team.InviteLifetime.TotalHours,
        server = new
        {
            address = PublicBase(http, connection),
            // What the GM gave, if anything; and whether links made now would only work on
            // the computer the server is on.
            addressGiven = ServerAddress.Read(SettingsRepository.Get(connection, Setup.AddressKey)).Address,
            addressIsThisComputer = ServerAddress.IsThisComputer(PublicBase(http, connection)),
            version, stage = Stage,
            sync = sync.Status(),
        },
    });
});

// The web address the team reaches the server at. Scout links are built from it.
app.MapPost("/api/team/address", (HttpContext http, AddressRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    var (address, problem) = ServerAddress.Read(body.Address);
    if (problem is not null) return Results.BadRequest(new { error = problem });
    SettingsRepository.Set(connection, Setup.AddressKey, address ?? "");
    return Results.Ok(new { address = PublicBase(http, connection) });
});

app.MapPost("/api/team/invites", (HttpContext http) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    if (me?.IsOwner != true) return GmOnly();
    var invite = Team.CreateInvite(connection, me.DiscordId);
    return Results.Ok(new { code = invite.Code, link = JoinLink(http, connection, invite.Code) });
});

app.MapPost("/api/team/invites/delete", (HttpContext http, InviteRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return Results.Ok(new { deleted = Team.DeleteInvite(connection, body.Code ?? "") });
});

app.MapPost("/api/team/members/{id}/accept", (HttpContext http, string id) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return Team.Accept(connection, id) ? Results.Ok(new { ok = true }) : NotFound("That person is no longer waiting.");
});

// Declining someone who is waiting and removing a member are the same act: they are no
// longer on the server and their logins stop working.
app.MapPost("/api/team/members/{id}/remove", (HttpContext http, string id, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return Team.Remove(connection, id) ? ScoutsChanged(live, Results.Ok(new { ok = true })) : NotFound("That person is not on the team.");
});

app.MapPost("/api/team/members/{id}/role", (HttpContext http, string id, RoleRequest body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return Team.SetRole(connection, id, body.Role ?? "")
        ? ScoutsChanged(live, Results.Ok(new { ok = true }))
        : Results.BadRequest(new
        {
            error = Elevated.IsOn(connection) ? "A member can be made an AGM, an elevated scout or a scout."
                : body.Role == Members.Elevated ? "Elevated scouts are switched off. Switch them on in Settings first."
                : "A member can be made an AGM or a scout.",
        });
});

// The GM and AGMs both decide which tiers a scout or an elevated scout covers. Nobody else:
// an elevated scout uses the hub, and must not be able to give themselves a tier from it.
app.MapPost("/api/team/members/{id}/tiers", (HttpContext http, string id, TierRequest body, LiveUpdates live) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    if (!Members.IsStaff(me))
        return Results.Json(new { error = "Only the GM and AGMs can assign tiers." }, statusCode: 403);

    var target = Members.Find(connection, id);
    if (target is not { IsActive: true } || target.Role == Members.Gm) return NotFound("That person is not a scout on this team.");

    return Team.SetTier(connection, id, body.TierId, body.On)
        ? ScoutsChanged(live, Results.Ok(new { tiers = Team.TiersFor(connection, id).Select(t => t.Id) }))
        : Results.BadRequest(new { error = "Your franchise has no team in that tier." });
});

// ---- signing in ----

app.MapGet("/auth/discord/start", (HttpContext http, PendingLogins pending) =>
{
    var redirect = RedirectUri(http);
    // A scout link rides along with the login it started, held here on the server. It is
    // not put in what goes to Discord and back, so it cannot be swapped on the way.
    // By the relay, the reply has to be told which server to come back to: this one, at the
    // address this person is using it by.
    string? returnTo = null;
    if (redirect == Discord.Relay)
    {
        using var connection = Open();
        returnTo = Origin(http, connection);
    }
    var (state, challenge) = pending.Begin(redirect, http.Request.Query["invite"], returnTo);
    // A login that comes back by the relay goes out by it as well. The relay sends the browser
    // straight on to Discord, having seen that it came from this server's page; that is what
    // lets it pass the reply back without asking the person anything.
    return Results.Redirect(returnTo is not null
        ? Discord.RelayStartUrl(state, challenge)
        : Discord.AuthorizeUrl(redirect, state, challenge));
});

app.MapGet("/auth/discord/callback", async (HttpContext http, PendingLogins pending, IDiscord discord, LiveUpdates live, CancellationToken ct) =>
{
    var query = http.Request.Query;
    // Looked up before anything else: a reply whose state this server did not issue is not
    // part of any login it started, whatever else it carries.
    var started = pending.Complete(query["state"]);
    if (started is null) return Page(http, "That login link has expired or was already used. Go back and try again.");
    if (query.ContainsKey("error")) return Page(http, "Login was cancelled.");
    if (string.IsNullOrEmpty(query["code"])) return Page(http, "Discord did not send a login back. Go back and try again.");

    var user = await discord.RedeemAsync(query["code"]!, started.Value.RedirectUri, started.Value.Verifier, ct);
    if (user is null) return Page(http, "Discord refused the login. Go back and try again.");

    using var connection = Open();
    // No setup code: on a server with no owner, the first person to finish signing in is it.
    Members.TryClaimOwnership(connection, user.Id, user.Name);

    var member = Members.Find(connection, user.Id);
    if (member is null && started.Value.Invite is { Length: > 0 } invite)
    {
        // Someone new, arriving by a scout link. The link is spent here and they wait for
        // the GM. Someone already on the team who opens a link leaves it unused.
        if (!Team.Join(connection, invite, user.Id, user.Name))
            return Page(http, "This scout link has already been used or has run out. Ask the GM for a new one.");
        member = Members.Find(connection, user.Id);
        live.Changed();   // the GM sees them appear under Invite confirmations at once
    }
    if (member is null)
        return Page(http, "This server already has an owner, and this Discord account isn't on its team. Ask the GM for a scout link.");

    Members.Rename(connection, user.Id, user.Name);
    LonglistRepository.NameScout(connection, user.Id, user.Name);   // the name shown beside their ratings
    var token = Members.StartSession(connection, user.Id, "web");
    http.Response.Cookies.Append(SessionCookie, token, new CookieOptions
    {
        HttpOnly = true,                      // page script can never read it
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        Expires = DateTimeOffset.UtcNow + Members.SessionLifetime,
        Path = "/",
    });
    return Results.Redirect("/");
});

app.MapPost("/api/logout", (HttpContext http) =>
{
    using var connection = Open();
    Members.EndSession(connection, http.Request.Cookies[SessionCookie]);
    http.Response.Cookies.Delete(SessionCookie);
    return Results.Ok(new { ok = true });
});

// ---- first-time setup ----

app.MapGet("/api/setup", (HttpContext http, SyncService sync) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    var owner = me?.IsOwner == true;
    var step = Setup.Step(connection, paths);

    return Results.Ok(new
    {
        step,
        location = SettingsRepository.Get(connection, Setup.LocationKey),
        reach = SettingsRepository.Get(connection, Setup.ReachKey),
        address = SettingsRepository.Get(connection, Setup.AddressKey),
        port = http.Connection.LocalPort,
        hasOwner = Members.Owner(connection) is not null,
        me = me is null ? null : new { name = me.DisplayName, role = me.Role, status = me.Status },
        // Everything below describes the server's configuration, so only its owner sees it.
        googleAccount = owner ? GoogleAccount() : null,
        sheets = owner
            ? SheetLinks.All.Select(s => new
            {
                key = s.Key, label = s.Label, hint = s.Hint, isFolder = s.IsFolder, required = s.Required,
                set = !string.IsNullOrWhiteSpace(s.Value(connection)),   // a default counts: leaving it blank keeps it
            })
            : null,
        franchise = owner ? SettingsRepository.Get(connection, Setup.FranchiseKey) : null,
        sync = owner ? sync.Status() : null,
    });
});

app.MapPost("/api/setup/location", (HttpContext http, LocationRequest body) =>
{
    using var connection = Open();
    if (!MayConfigure(http, connection)) return Results.Json(new { error = "Only the owner can change this." }, statusCode: 403);
    if (body.Location is not (Setup.Home or Setup.Hosted)) return Results.BadRequest(new { error = "Choose home or hosted." });

    // A hosted server already has its web address, so it is asked for here. Scout links and
    // Discord sign-ins are sent to it.
    var (address, problem) = ServerAddress.Read(body.Address);
    if (problem is not null) return Results.BadRequest(new { error = problem });

    SettingsRepository.Set(connection, Setup.LocationKey, body.Location);
    if (body.Location == Setup.Hosted) SettingsRepository.Set(connection, Setup.AddressKey, address ?? "");
    return Results.Ok(new { step = Setup.Step(connection, paths) });
});

app.MapPost("/api/setup/reach", (HttpContext http, ReachRequest body) =>
{
    using var connection = Open();
    if (!MayConfigure(http, connection)) return Results.Json(new { error = "Only the owner can change this." }, statusCode: 403);
    if (body.Reach is not (Setup.Tunnel or Setup.PortForward)) return Results.BadRequest(new { error = "Choose a tunnel or port forwarding." });

    var (address, problem) = ServerAddress.Read(body.Address);
    if (problem is not null) return Results.BadRequest(new { error = problem });

    SettingsRepository.Set(connection, Setup.ReachKey, body.Reach);
    SettingsRepository.Set(connection, Setup.AddressKey, address ?? "");
    return Results.Ok(new { step = Setup.Step(connection, paths) });
});

app.MapPost("/api/setup/google-key", async (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return Results.Json(new { error = "Only the owner can do this." }, statusCode: 403);

    // Read with a hard cap, never trusting the declared length.
    using var buffer = new MemoryStream();
    var chunk = new byte[8192];
    int read;
    while ((read = await http.Request.Body.ReadAsync(chunk)) > 0)
    {
        buffer.Write(chunk, 0, read);
        if (buffer.Length > GoogleKey.MaxBytes) return Results.BadRequest(new { error = "That file is too large to be a Google key." });
    }

    var (email, problem) = GoogleKey.Inspect(buffer.ToArray());
    if (problem is not null) return Results.BadRequest(new { error = problem });

    await File.WriteAllBytesAsync(paths.GoogleKeyPath, buffer.ToArray());
    return Results.Ok(new { googleAccount = email, step = Setup.Step(connection, paths) });
});

app.MapPost("/api/setup/sheets", async (HttpContext http, SheetsRequest body, IGoogleAccess google, CancellationToken ct) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return Results.Json(new { error = "Only the owner can do this." }, statusCode: 403);
    if (!File.Exists(paths.GoogleKeyPath)) return Results.BadRequest(new { error = "Add the Google key first." });

    var (sheets, folders) = google.Open(paths.GoogleKeyPath);
    var results = new List<object>();

    foreach (var (key, pasted) in body.Links ?? [])
    {
        var sheet = SheetLinks.Find(key);
        if (sheet is null) continue;

        if (string.IsNullOrWhiteSpace(pasted))
        {
            // Clearing an optional sheet is allowed; a required one is just left as it was.
            if (!sheet.Required) SettingsRepository.Set(connection, key, "");
            // Nothing the Rolling Tier List said is used once it is turned off (see RollingTiers).
            if (key == RollingTiers.SheetKey) RollingTiers.Forget(connection);
            results.Add(new { key, ok = !sheet.Required, message = sheet.Required ? "This one is needed." : "Skipped." });
            continue;
        }

        var id = SheetLinks.ParseId(pasted);
        if (id is null)
        {
            results.Add(new { key, ok = false, message = "That doesn't look like a Google Sheets or Drive link." });
            continue;
        }

        try
        {
            // Opened for real, with the server's own key, before it is accepted: a link that
            // saves but cannot be read would only fail later, in the middle of a sync.
            string found;
            if (sheet.IsFolder)
            {
                var inFolder = await folders.ListSiblingSpreadsheetsAsync(id, ct);
                if (inFolder.Count == 0) throw new InvalidOperationException("no sheets found");
                found = $"{inFolder.Count} sheet{(inFolder.Count == 1 ? "" : "s")} in the folder";
            }
            else
            {
                found = await sheets.GetTitleAsync(id, ct) ?? "opened";
            }
            SettingsRepository.Set(connection, key, id);
            results.Add(new { key, ok = true, message = found });
        }
        catch (Exception)
        {
            results.Add(new
            {
                key, ok = false,
                message = $"The server can't open this. Share it with {GoogleAccount() ?? "the Google account from your key"} as a viewer, then try again.",
            });
        }
    }

    return Results.Ok(new { results, step = Setup.Step(connection, paths) });
});

app.MapGet("/api/setup/franchises", async (HttpContext http, IGoogleAccess google, CancellationToken ct) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return Results.Json(new { error = "Only the owner can do this." }, statusCode: 403);

    var contracts = SettingsRepository.Get(connection, "sheet_contracts");
    if (string.IsNullOrWhiteSpace(contracts) || !File.Exists(paths.GoogleKeyPath))
        return Results.BadRequest(new { error = "Add the Google key and the Contracts sheet first." });

    try
    {
        var (sheets, _) = google.Open(paths.GoogleKeyPath);
        var grid = await sheets.GetValuesAsync(contracts, "Franchises!A1:C60", ct);
        var (franchises, _) = FranchisesMapper.Parse(grid);
        return Results.Ok(new { franchises = franchises.Select(f => new { name = f.FranchiseName, gm = f.GmDisplayName }) });
    }
    catch (Exception)
    {
        return Results.Json(new { error = "Could not read the franchise list from the Contracts sheet." }, statusCode: 502);
    }
});

app.MapPost("/api/setup/franchise", (HttpContext http, FranchiseRequest body, SyncService sync, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return Results.Json(new { error = "Only the owner can do this." }, statusCode: 403);
    var name = (body.Name ?? "").Trim();
    if (name.Length == 0) return Results.BadRequest(new { error = "Pick a franchise." });

    SettingsRepository.Set(connection, Setup.FranchiseKey, name);
    // Its name is shown beside the logo on every page.
    live.BrandingChanged();
    // The first sync starts as soon as the last answer is in, so the GM is not left on a
    // finished wizard with an empty server.
    sync.Start();
    return Results.Ok(new { step = Setup.Step(connection, paths) });
});

// ---- syncing ----

app.MapGet("/api/sync/status", (HttpContext http, SyncService sync) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    // An elevated scout is told that a sync is running and when the last one ended, and not
    // what it said: its warnings and errors name sheets and players of every tier.
    var status = sync.Status();
    return Results.Ok(Elevated.Is(me) ? status with { Label = null, Warnings = [], Errors = [] } : status);
});

app.MapPost("/api/sync/run", (HttpContext http, SyncService sync) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    if (!Members.IsStaff(me))
        return Results.Json(new { error = "Only the GM and AGMs can sync." }, statusCode: 403);
    if (!Setup.IsComplete(connection, paths)) return Results.BadRequest(new { error = "Finish setting up first." });

    return Results.Ok(new { started = sync.Start(), status = sync.Status() });
});

// ---- scouting ----
//
// Open to every member who has been accepted. What each of them reaches is decided inside
// Scouting, by tier: nothing here hands a scout a player outside the tiers they were given.
// Inside their tiers a scout is shown only their own list: the players they added by search,
// the ones the GM or an AGM assigned to them, and the ones they have already rated or noted.

app.MapGet("/api/scout", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();

    // What there is to rate, and each player's row of this person's own numbers in that order.
    var criteria = ScoutCriteria.Active(connection);
    return Results.Ok(new
    {
        franchise = SettingsRepository.Get(connection, Setup.FranchiseKey),
        canScout = Scouting.TiersOf(connection, me).Count > 0,
        criteria = ScoutCriteria.View(criteria),
        criteriaRev = ScoutCriteria.Rev(criteria),
        players = Scouting.Players(connection, me).Select(ScoutView),
    });
});

app.MapPost("/api/scout/rating", (HttpContext http, RatingRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    // A criterion the GM has removed since this page was drawn: the page is out of date, and
    // reads the list again on being told so. One that never existed is simply a bad request.
    switch (ScoutCriteria.WhyNot(connection, body.Category))
    {
        case "gone": return CriteriaChanged();
        case "unknown": return Results.BadRequest(new { error = "That is not a rating category." });
    }
    if (body.Value is < LonglistRepository.MinRating or > LonglistRepository.MaxRating)
        return Results.BadRequest(new { error = "A rating is 1 to 10." });

    try
    {
        return Scouting.Rate(connection, me, body.EntryId, body.Category!, body.Value)
            ? Results.Ok(ScoutView(Scouting.Player(connection, me, body.EntryId)!))
            : NotFound("That player is not on your list.");
    }
    // Removed between the check above and the write.
    catch (CriteriaChangedException) { return CriteriaChanged(); }
});

app.MapPost("/api/scout/note", (HttpContext http, NoteRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if ((body.Note?.Length ?? 0) > 4000) return Results.BadRequest(new { error = "That note is too long." });

    return Scouting.Note(connection, me, body.EntryId, body.Note)
        ? Results.Ok(new { ok = true })
        : NotFound("That player is not on your list.");
});

app.MapGet("/api/scout/search", (HttpContext http, string? q) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();

    return Results.Ok(new
    {
        results = Scouting.Search(connection, me, q ?? "").Select(r => new
        {
            rscId = r.Hit.RscId, name = r.Hit.PlayerName, state = r.State,
        }),
    });
});

// Puts a player on the asker's own list, and on the longlist if the franchise does not have
// them there. The reply has the same shape whether the card was already there or not. It does
// carry the card's id, and ids go up in order, so a scout comparing ids could work out that a
// card is older than their add: a known limit (see Scouting.Add).
app.MapPost("/api/scout/add", (HttpContext http, AddPlayerRequest body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();

    var (result, entryId, newCard) = Scouting.Add(connection, me, body.RscId ?? "");
    // A new card: the GM's and AGMs' open longlists show it. (Every page is told "changed" too,
    // by the rule above for any add.)
    if (newCard) live.Publish("longlist.changed", new { entryId });
    return result switch
    {
        Scouting.AddResult.Added => Results.Ok(new { added = true, id = entryId }),
        Scouting.AddResult.AlreadyMine => Results.Ok(new { added = false, id = entryId }),
        _ => Results.Json(new { error = "That player is not one you can add." }, statusCode: 403),
    };
});

// Takes a player the asker added themselves off their own list. The longlist card stays.
app.MapPost("/api/scout/remove", (HttpContext http, ScoutRemoveRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();

    return Scouting.Drop(connection, me, body.EntryId) switch
    {
        ScoutDash.DropResult.Removed => Results.Ok(new { removed = true }),
        ScoutDash.DropResult.Assigned => Results.Json(new { error = "They were assigned to you, so they stay on your list." }, statusCode: 409),
        ScoutDash.DropResult.HasWork => Results.Json(new { error = "You have rated or written about them, so they stay on your list." }, statusCode: 409),
        _ => NotFound("That player is not on your list."),
    };
});

app.MapGet("/api/scout/history/{entryId:long}", (HttpContext http, long entryId) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (Scouting.History(connection, me, entryId) is not { } history) return NotFound("That player is not on your list.");

    return Results.Ok(new { all = history.All is null ? null : SeasonView(history.All), seasons = history.Seasons.Select(SeasonView) });
});

// ---- the hub, in a browser ----
//
// The GM's and AGMs' pages are the desktop hub's own pages (served under /hub/), and this is
// where their requests arrive. See HubOnServer for what differs from the desktop app.

app.MapPost("/api/rpc", async (HttpContext http, RpcRequest body, LiveUpdates live, NoteLocks locks, SyncService sync, IGoogleAccess google) =>
{
    Member? me;
    using (var connection = Open()) me = Caller(http, connection);

    if (me is not { IsActive: true }) return Results.Unauthorized();
    // A scout has the scouting page and nothing else. The hub holds everything the GM has
    // decided, so none of it is open to them — whatever they ask for by name.
    if (me.Role == Members.Scout)
        return Results.Json(new { error = "The hub is for the GM and AGMs.", home = true }, statusCode: 403);

    var method = body.Method ?? "";
    // An elevated scout is let into the hub, and is answered only what is allowed them by
    // name (see Elevated): asked for anything else, known to the hub or not, they are told
    // the same thing. It is a plain refusal, without "home": that sends a page back to the
    // front door, which sends an elevated scout straight back here.
    var elevated = Elevated.Is(me);
    if (elevated)
    {
        using var asking = Open();
        if (!Elevated.MayCall(asking, method)) return ElevatedRefused();
    }
    // Nobody else but the GM and AGMs: a role this list does not know is let into nothing.
    if (!elevated && !Members.IsStaff(me))
        return Results.Json(new { error = "The hub is for the GM and AGMs." }, statusCode: 403);

    if (HubOnServer.DesktopOnly.Contains(method))
        return Results.BadRequest(new { error = "That only works in the desktop app." });
    if (!hub.Router.Has(method)) return NotFound($"The server does not know '{method}'.");
    if (HubOnServer.GmOnly.Contains(method) && !me.IsOwner) return GmOnly();
    // Updating the server is the GM's to do, so nobody else is told there is anything to install.
    if (method == "updates.check" && !me.IsOwner) return HubReply(HubOnServer.NoUpdate());

    // Who you are is the login this browser already holds.
    if (method == "auth.get") return HubReply(new { loggedIn = true, name = me.DisplayName });
    if (method == "auth.logout")
    {
        using var connection = Open();
        Members.EndSession(connection, http.Request.Cookies[SessionCookie]);
        http.Response.Cookies.Delete(SessionCookie);
        return HubReply(new { loggedIn = false, name = (string?)null });
    }

    // What the page asks for as it opens is answered for an elevated scout apart from the GM's
    // and AGMs' path below, each reply built from named fields.
    if (elevated && Elevated.ShellMethods.Contains(method)) return await ElevatedShell(me, method, body.Params);

    var args = body.Params;
    // A tab's request from an elevated scout goes the GM's and AGMs' way, between two things
    // done only for them (see ElevatedHub): what it names is checked against the tiers they
    // hold before anything below looks at it, and the reply is filtered at the very end. Both
    // go by the request's name and refuse one they do not know, so nothing reaches them from
    // here unchecked or unfiltered.
    Func<GMHub.App.Bridge.WebMessageRouter, Task<object?>>? theirOwnAnswer = null;
    if (elevated)
    {
        using var checking = Open();
        var ask = ElevatedHub.Check(checking, me, method, args);
        // One name given twice: a request that cannot be read one way is a bad request.
        if (ask.Refused == ElevatedHub.Malformed) return Results.BadRequest(new { error = ask.Refused });
        if (ask.Refused is not null) return ElevatedRefused(ask.Refused);
        (args, theirOwnAnswer) = (ask.Args, ask.Answer);
    }
    // The Active Roster Status sheet and the Rolling Tier List are the server's own (see
    // RosterStatus and RollingTiers). The hub knows nothing of them and would refuse them, so
    // they are saved here and added to the hub's list.
    if (method == "settings.setSheet" && args.ValueKind == System.Text.Json.JsonValueKind.Object
        && args.TryGetProperty("key", out var ownKey) && ownKey.ValueKind == System.Text.Json.JsonValueKind.String
        && ownKey.GetString() is RosterStatus.SheetKey or RollingTiers.SheetKey)
    {
        var ownValue = args.TryGetProperty("value", out var given) && given.ValueKind == System.Text.Json.JsonValueKind.String ? given.GetString() : null;
        return ownKey.GetString() == RosterStatus.SheetKey
            ? await SetRosterStatusSheet(ownValue, google, sync)
            : await SetRollingTiersSheet(ownValue, google, sync);
    }
    if (method == "settings.getSheets")
    {
        try { return HubReply(WithServerSheets(await hub.Router.InvokeAsync(method, args))); }
        catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
    }

    // A sheet is given as its Google link, the way it is during setup. The hub's own code
    // stores the id inside the link, so that is what is handed on to it.
    if (method == "settings.setSheet" && args.ValueKind == System.Text.Json.JsonValueKind.Object
        && args.TryGetProperty("value", out var pasted) && args.TryGetProperty("key", out var sheetKey))
    {
        var text = (pasted.GetString() ?? "").Trim();
        var id = text.Length == 0 ? "" : SheetLinks.ParseId(text);
        if (id is null) return Results.BadRequest(new { error = "That doesn't look like a Google Sheets or Drive link." });
        args = System.Text.Json.JsonSerializer.SerializeToElement(new { key = sheetKey.GetString(), value = id });
    }

    // A shortlisted player's note is shared, so it is held by whoever is writing it. Saving
    // over them is refused here, whatever the page allowed.
    string? sharedNote = null;
    if (method == "shortlist.setNotes" && args.ValueKind == System.Text.Json.JsonValueKind.Object
        && args.TryGetProperty("entryId", out var entry) && entry.TryGetInt64(out var entryId))
    {
        sharedNote = $"shortlist:{entryId}";
        if (locks.HeldByAnother(sharedNote, me.DiscordId) is { } writer)
            return Results.Json(new { error = $"{writer.Name} is writing this note right now." }, statusCode: 409);
    }

    // Ratings and notes made through the hub are filed under the person who made them.
    // Their name is put on record with them, so it is their name and not their Discord id
    // that shows beside what they wrote — and opening the longlist mends any left unnamed.
    if (method.StartsWith("longlist.", StringComparison.Ordinal))
    {
        using var naming = Open();
        LonglistRepository.NameScout(naming, me.DiscordId, me.DisplayName);
    }
    // The draft board opens on the franchise's first tier when none is asked for. One the GM
    // has taken from the franchise (see OffSeasonTiers) is not that, and is not opened by name.
    if (method == "draft.board" && !elevated)
    {
        using var tiersOf = Open();
        var hiddenTiers = OffSeasonTiers.Hidden(tiersOf);
        if (hiddenTiers.Count > 0
            && !(args.ValueKind == System.Text.Json.JsonValueKind.Object && args.TryGetProperty("tierId", out var boardTier)
                 && boardTier.TryGetInt64(out var boardTierId) && !hiddenTiers.Contains(boardTierId))
            && Team.FranchiseTiers(tiersOf).FirstOrDefault() is { } firstTier)
            args = System.Text.Json.JsonSerializer.SerializeToElement(new { tierId = firstTier.Id });
    }
    // The draft page's quick read of the Contracts tab undoes the off season (see OffSeason), so
    // what it was following beforehand is noted, to put things right once it has read.
    string? draftFranchise = null;
    HashSet<string>? followedBefore = null;
    if (method == "invites.poll")
    {
        using var before = Open();
        if (OffSeason.IsOn(before) && SettingsRepository.Get(before, Setup.FranchiseKey) is { Length: > 0 } own)
            (draftFranchise, followedBefore) = (own, OffSeason.TrackedInvites(before, own));
    }

    // A tryout session made in Tryouts is given its day and times there, and goes on the
    // Scheduler (see Schedule). They are checked before the session is made, so a bad time
    // never leaves a session behind.
    (string? Date, string? Start, string? End)? tryoutTime = null;
    if (method == "tryout.createSession" && args.ValueKind == System.Text.Json.JsonValueKind.Object
        && args.TryGetProperty("date", out var tryDate) && tryDate.ValueKind == System.Text.Json.JsonValueKind.String)
    {
        string? Text(string name) => args.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        tryoutTime = (tryDate.GetString(), Text("start"), Text("end"));
        using var checking = Open();
        var franchise = SettingsRepository.Get(checking, Setup.FranchiseKey) ?? "";
        var (_, problem) = Schedule.Check(checking, franchise,
            new ScheduleInput(null, "tryout", null, null, null, "all", null, tryoutTime.Value.Date, null, null, tryoutTime.Value.Start, tryoutTime.Value.End, null, null),
            linkedTryout: true);
        if (problem is not null) return Results.BadRequest(new { error = problem });
    }
    // The session a Tryouts request is about: one deleted leaves the Scheduler, one renamed
    // changes its entry there.
    long? namedSession = method.StartsWith("tryout.", StringComparison.Ordinal) && args.ValueKind == System.Text.Json.JsonValueKind.Object
        && args.TryGetProperty("sessionId", out var sessionArg) && sessionArg.ValueKind == System.Text.Json.JsonValueKind.Number
        && sessionArg.TryGetInt64(out var sessionNum) ? sessionNum : null;

    // Tryouts changes take turns (see Tryouts.TurnFor), from this check to the dealing after
    // the hub's part, so two lobbies scored at once can't write over each other.
    using var tryoutTurn = await Tryouts.TurnFor(method);

    // A player in a game with a score is kept by that game (see Tryouts): they can be left out,
    // not removed.
    if (method == "tryout.removePlayer" && namedSession is { } leaving && args.TryGetProperty("seat", out var leavingSeat)
        && leavingSeat.TryGetInt64(out var leavingSeatNum))
    {
        using var checking = Open();
        if (Tryouts.HasPlayed(checking, leaving, leavingSeatNum))
            return Results.BadRequest(new { error = "They have played a game with a score, so they stay on this tryout. Leave them out instead." });
    }

    // Nobody is seated twice in one tryout: a page left open still lists someone another
    // device has added since. Checked inside the turn, so two presses at once cannot both pass.
    if (method == "tryout.addPlayer" && namedSession is { } joining)
    {
        using var checking = Open();
        if (Tryouts.AlreadyIn(checking, joining, args) is { } already)
            return Results.BadRequest(new { error = $"{already} is already in this tryout." });
    }

    // The DND list (see Dnd): marking someone DND needs a reason and puts them on it, and a
    // DND player is not put back on the longlist from anywhere but the list itself.
    var (dndRefused, dndAfter) = DndAround(method, args, me);
    if (dndRefused is not null) return dndRefused;

    // Someone taken off the longlist is no longer invited to the next tryout (see TryoutInvites):
    // who the card is of is read now, before the hub deletes it.
    DndWho? offLonglist = null;
    if (method == "longlist.remove" && args.ValueKind == System.Text.Json.JsonValueKind.Object
        && args.TryGetProperty("entryId", out var leavingCard) && leavingCard.ValueKind == System.Text.Json.JsonValueKind.Number
        && leavingCard.TryGetInt64(out var leavingCardId))
    {
        using var reading = Open();
        offLonglist = Dnd.Card(reading, SettingsRepository.Get(reading, Setup.FranchiseKey) ?? "", leavingCardId);
    }

    HubApi.Caller.Value = (me.DiscordId, me.DisplayName);
    try
    {
        var result = theirOwnAnswer is not null ? await theirOwnAnswer(hub.Router) : await hub.Router.InvokeAsync(method, args);
        if (offLonglist is not null)
        {
            using var uninviting = Open();
            TryoutInvites.Clear(uninviting, SettingsRepository.Get(uninviting, Setup.FranchiseKey) ?? "", offLonglist.RscId, offLonglist.PlayerName);
        }
        if (dndAfter is not null)
        {
            using var marking = Open();
            dndAfter(marking);
            live.Publish("dnd.saved", new { });
            live.Changed();   // scouts' pages: the player leaves them, or comes back
        }
        // A DND player's longlist card is kept, out of sight, until they are taken off the list.
        if (method.StartsWith("longlist.", StringComparison.Ordinal))
            result = WithoutDnd(result);
        // Every combined scout score a page is sent (the longlist's cards and the Roster
        // Planner's scouting) is worked out by the server: over the criteria the GM has chosen,
        // and without the ratings left out (see ScoutCriteria and LeftOutRatings).
        if (method.StartsWith("longlist.", StringComparison.Ordinal) || method == "shortlist.get")
            result = Rescored(method, result, me);
        // Each longlist card says which scouts it is assigned to (see ScoutDash).
        if (method.StartsWith("longlist.", StringComparison.Ordinal))
        {
            using var assigning = Open();
            result = ScoutDash.OnLonglistReply(assigning, SettingsRepository.Get(assigning, Setup.FranchiseKey) ?? "", result, HubJson);
            // ...and how many of the franchise's tryouts the player has been to (see TryoutInvites).
            result = TryoutInvites.OnLonglistReply(assigning, SettingsRepository.Get(assigning, Setup.FranchiseKey) ?? "", result, HubJson);
        }
        if (method.StartsWith("tryout.", StringComparison.Ordinal))
        {
            result = TryoutsAndSchedule(method, result, tryoutTime, namedSession, me, live);
            result = TryoutsDealt(method, args, result, namedSession);
        }
        if (draftFranchise is not null && followedBefore is not null)
            result = await AfterDraftPoll(result, args, draftFranchise, followedBefore);
        // Asked for in the moment a sync has the pool showing the sheet's own contracts, the
        // draft page files the franchise's expiring players as picks. Taken out, and asked again.
        if (method == "invites.get")
        {
            using var check = Open();
            if (OffSeason.IsOn(check) && SettingsRepository.Get(check, Setup.FranchiseKey) is { Length: > 0 } own
                && OffSeason.DropFromPicks(check, own) > 0)
                result = await hub.Router.InvokeAsync(method, args);
        }
        // The off season changes the pool itself, so checking or unchecking the box means a sync.
        if (method == "settings.setTierMakerOutdated")
        {
            using var ready = Open();
            // Even mid-sync: the one running read the box before it was changed.
            if (Setup.IsComplete(ready, paths)) sync.StartAfresh("off season changed");
        }
        if (HubOnServer.ChangesWhatScoutsSee(method)) live.Changed();
        // The franchise's name is shown beside the logo on every page, so the pages are told
        // of a new one the way they are told of a new logo.
        if (method == "settings.setFranchise")
        {
            live.Publish("branding.saved", new { });
            live.BrandingChanged();
        }
        // Everyone else with that team open sees the new note without reloading.
        if (sharedNote is not null)
            live.Publish("note.saved", new { key = sharedNote, note = args.TryGetProperty("notes", out var written) ? written.GetString() ?? "" : "", by = me.DiscordId });
        // An elevated scout's reply, last of all: only their tiers, and no MMR while the Off
        // season box is checked (see ElevatedHub and Elevated.HidesMmr).
        if (elevated)
        {
            using var filtering = Open();
            return ElevatedHub.Filter(filtering, me, method, args, result, HubJson) is { } theirs ? HubReply(theirs) : ElevatedRefused();
        }
        // A tier the GM has taken from the franchise for the season to come is in no list of
        // its tiers (see OffSeasonTiers). Nearly always there is none, and nothing is done.
        using (var hiding = Open()) result = OffSeasonTiers.Hide(hiding, result, HubJson);
        return HubReply(result);
    }
    // A rating for a criterion the GM has just removed: the page is told it is out of date.
    catch (CriteriaChangedException) { return CriteriaChanged(); }
    catch (Exception ex)
    {
        // The hub's pages show a failed request's message to the person who made it, exactly
        // as the desktop app does.
        return Results.BadRequest(new { error = ex.Message });
    }
    finally { HubApi.Caller.Value = null; }
});

// ---- notes on the franchise's own players (Current Rosters) ----
//
// For the GM and AGMs. These are the franchise's private thoughts on its players, so a
// scout can neither read nor write them.

app.MapGet("/api/roster/notes", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (!Members.IsStaff(me)) return Results.Json(new { error = "Roster notes are for the GM and AGMs." }, statusCode: 403);

    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    return Results.Ok(new { notes = RosterNotes.All(connection, franchise) });
});

// ---- expiring contracts (the off season) ----
//
// For the GM and AGMs, like the roster notes. While the Off season box is checked, the players
// who were on the franchise's roster and whose contract runs out with the season just ended:
// the off season has made them free agents (see OffSeason), and this is how the Current
// Rosters screen and a profile still say so. Empty during the season.
app.MapGet("/api/expiring-contracts", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    // An elevated scout's Players page asks for these as it opens. A refusal would stop the page,
    // and the list itself (the franchise's own contracts, with MMR) is not theirs: an empty one.
    if (Elevated.Is(me)) return Results.Ok(new { offSeason = false, season = (string?)null, players = Array.Empty<object>() });
    if (!Members.IsStaff(me)) return Results.Json(new { error = "Contracts are for the GM and AGMs." }, statusCode: 403);

    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    var ending = OffSeason.Expiring(connection, franchise);
    return Results.Ok(new { offSeason = ending.OffSeason, season = ending.Season, players = ending.Players });
});

// How many seasons each of the franchise's players has left on their contract, and whether
// they are on Inactive Reserve: the Current Rosters screen's Seasons left column.
app.MapGet("/api/roster/contracts", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (!Members.IsStaff(me)) return Results.Json(new { error = "Contracts are for the GM and AGMs." }, statusCode: 403);

    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    return Results.Ok(new { countedDown = OffSeason.CountedDown(connection), contracts = RosterContracts.Of(connection, franchise) });
});

app.MapPost("/api/roster/note", (HttpContext http, RosterNoteRequest body, LiveUpdates live, NoteLocks locks) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (!Members.IsStaff(me)) return Results.Json(new { error = "Roster notes are for the GM and AGMs." }, statusCode: 403);

    var rscId = (body.RscId ?? "").Trim();
    if (rscId.Length == 0) return Results.BadRequest(new { error = "Which player is the note for?" });
    if ((body.Note?.Length ?? 0) > RosterNotes.MaxLength) return Results.BadRequest(new { error = "That note is too long." });
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey);
    if (string.IsNullOrWhiteSpace(franchise)) return Results.BadRequest(new { error = "Pick your franchise in Settings first." });

    // Someone else is in the middle of writing this note. Saving over them is the thing the
    // hold exists to prevent, so it is refused here whatever the page allowed.
    if (locks.HeldByAnother($"roster:{rscId}", me.DiscordId) is { } writer)
        return Results.Json(new { error = $"{writer.Name} is writing this note right now." }, statusCode: 409);

    RosterNotes.Set(connection, franchise, rscId, body.Note, me.DiscordId);
    // Everyone else with the roster open sees the new text without reloading.
    live.Publish("note.saved", new { key = $"roster:{rscId}", note = (body.Note ?? "").Trim(), by = me.DiscordId });
    return Results.Ok(new { ok = true });
});

// ---- the Scheduler ----
//
// Scrims, tryouts, combines and anything else, beside the franchise's match days. For the GM
// and AGMs, who may each add, change and delete anything on it; a scout neither sees nor
// changes it. Every time is Eastern. See Schedule.

app.MapGet("/api/schedule", (HttpContext http, string? from, string? to) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    // An elevated scout sees the whole Scheduler, every tier's, while the GM has that tab on for them.
    if (!Members.IsStaff(me) && !(Elevated.Is(me) && Elevated.MayOpen(connection, "scheduler")))
        return Results.Json(new { error = "The Scheduler is for the GM and AGMs." }, statusCode: 403);
    if (!Schedule.IsDay(from) || !Schedule.IsDay(to)) return Results.BadRequest(new { error = "Give the days to show." });
    var days = DateOnly.Parse(to!).DayNumber - DateOnly.Parse(from!).DayNumber;
    if (days < 0 || days > Schedule.MaxRange) return Results.BadRequest(new { error = "That is too many days to show at once." });

    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey);
    var today = Schedule.TodayEastern();
    if (string.IsNullOrWhiteSpace(franchise))
        return Results.Ok(new { franchise = (string?)null, today, tiers = Array.Empty<object>(), teams = Array.Empty<object>(), matchDays = Array.Empty<object>(), events = Array.Empty<object>() });
    return Results.Ok(new
    {
        franchise, today,
        tiers = Team.FranchiseTiers(connection),
        teams = Schedule.Teams(connection, franchise),
        matchDays = Schedule.MatchDays(connection, franchise, from!, to!),
        events = Schedule.Range(connection, franchise, from!, to!),
    });
});

app.MapPost("/api/schedule", async (HttpContext http, ScheduleInput body, LiveUpdates live) =>
{
    Member? me;
    string? franchise;
    using (var connection = Open())
    {
        me = Caller(http, connection);
        franchise = SettingsRepository.Get(connection, Setup.FranchiseKey);
    }
    if (me is not { IsActive: true }) return Results.Unauthorized();
    using var db = Open();
    // An elevated scout adds to and changes the Scheduler as an AGM does while the GM has that
    // tab on for them, except for tryouts: see ElevatedMayChange and the new tryout below.
    var elevated = Elevated.Is(me);
    if (elevated ? !Elevated.MayOpen(db, "scheduler") : !Members.IsStaff(me))
        return elevated ? ElevatedRefused() : Results.Json(new { error = "The Scheduler is for the GM and AGMs." }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(franchise)) return Results.BadRequest(new { error = "Pick your franchise in Settings first." });

    long id;
    var kind = (body.Kind ?? "").Trim().ToLowerInvariant();
    if (body.Id is { } editing)
    {
        if (elevated && !ElevatedMayChange(db, me, franchise, editing)) return ElevatedRefused(ElevatedHub.NotTheirs);
        if (Schedule.Find(db, franchise, editing) is not { } stored || stored.SessionGone != 0)
            return NotFound("That entry is no longer on the Scheduler.");
        // Someone else saved it after this page was sent it: theirs is not overwritten.
        if (body.Seen is not null && body.Seen != stored.Stamp)
            return Results.Json(new { error = Schedule.ChangedSince(stored.ChangedBy) }, statusCode: 409);
        var session = stored.TryoutSessionId;
        // A tryout is always a Tryouts session, and scrims can't be added any more, so an entry
        // can't become either, and an unlinked one can't stop being a tryout.
        if (session is null && kind != stored.Kind && Schedule.Kinds.Contains(kind)
            && (kind is "tryout" or "scrim" || stored.Kind == "tryout"))
            return Results.BadRequest(new { error = "An entry can't be changed into a different kind like that. Delete it and add a new one instead." });
        var (ok, problem) = Schedule.Check(db, franchise, session is null ? body : body with { Kind = "tryout" }, linkedTryout: session is not null);
        if (ok is null) return Results.BadRequest(new { error = problem });
        if (!Schedule.Update(db, franchise, editing, ok, me, body.Seen))
        {
            // Deleted, or changed by someone else, in the moment since it was checked.
            if (Schedule.Find(db, franchise, editing) is { } changed)
                return Results.Json(new { error = Schedule.ChangedSince(changed.ChangedBy) }, statusCode: 409);
            return NotFound("That entry is no longer on the Scheduler.");
        }
        if (session is { } sid && ok.Title is { } renamed)
        {
            // The session's name is the entry's title, so a new title renames it in Tryouts. Done
            // once the entry is saved, so an edit refused above never half-renames the session.
            // (Straight to the hub, not through /api/rpc, so this edit doesn't count as someone
            // else's change to the entry.)
            HubApi.Caller.Value = (me.DiscordId, me.DisplayName);
            try { await hub.Router.InvokeAsync("tryout.renameSession", System.Text.Json.JsonSerializer.SerializeToElement(new { sessionId = sid, name = renamed })); }
            catch (Exception ex)
            {
                live.Publish("schedule.saved", new { });
                return Results.BadRequest(new { error = $"The rest was saved, but the session could not be renamed: {ex.Message}" });
            }
            finally { HubApi.Caller.Value = null; }
        }
        id = editing;
    }
    else
    {
        if (kind == "scrim") return Results.BadRequest(new { error = "Scrims can no longer be added. Add an event instead." });
        var (ok, problem) = Schedule.Check(db, franchise, body);
        if (ok is null) return Results.BadRequest(new { error = problem });
        long? session = null;
        if (ok.Kind == "tryout")
        {
            // A tryout added here is a Tryouts session too, ready for players: one list of tryouts.
            var tierId = Team.FranchiseTiers(db).FirstOrDefault(t => string.Equals(t.Name, ok.Tiers, StringComparison.OrdinalIgnoreCase))?.Id;
            // It makes a session exactly as Tryouts does, so for an elevated scout the same
            // holds as there: the Tryouts tab must be on, and the tier one they hold.
            if (elevated && !(Elevated.MayOpen(db, "tryout") && Elevated.HoldsTier(db, me, tierId)))
                return ElevatedRefused(ElevatedHub.NotTheirs);
            // Left unnamed, it is named after its tier and its own day (the hub would use today's).
            var name = ok.Title ?? $"{ok.Tiers} {DateOnly.ParseExact(ok.FirstDay, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture)}";
            HubApi.Caller.Value = (me.DiscordId, me.DisplayName);
            try
            {
                var made = await hub.Router.InvokeAsync("tryout.createSession", System.Text.Json.JsonSerializer.SerializeToElement(new { tierId, name }));
                session = System.Text.Json.JsonSerializer.SerializeToNode(made, HubJson)?["sessionId"]?.GetValue<long>();
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
            finally { HubApi.Caller.Value = null; }
            if (session is null) return Results.BadRequest(new { error = "The tryout session could not be made." });
        }
        id = Schedule.Add(db, franchise, ok, me, session);
    }
    live.Publish("schedule.saved", new { });
    return Results.Ok(new { ok = true, @event = Schedule.Get(db, franchise, id) });
});

app.MapPost("/api/schedule/{id:long}/delete", (HttpContext http, long id, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    var elevated = Elevated.Is(me);
    if (elevated ? !Elevated.MayOpen(connection, "scheduler") : !Members.IsStaff(me))
        return elevated ? ElevatedRefused() : Results.Json(new { error = "The Scheduler is for the GM and AGMs." }, statusCode: 403);
    if (elevated && !ElevatedMayChange(connection, me, franchise, id)) return ElevatedRefused(ElevatedHub.NotTheirs);
    if (!Schedule.Exists(connection, franchise, id, deleted: false)) return NotFound("That entry is no longer on the Scheduler.");
    // A session holds its players and scores, so it is deleted in Tryouts, and leaves here with it.
    if (Schedule.LinkedSession(connection, franchise, id) is not null)
        return Results.Json(new { error = "This tryout is a session in Tryouts. Delete it there, and it leaves the Scheduler too." }, statusCode: 409);
    Schedule.Delete(connection, franchise, id);
    live.Publish("schedule.saved", new { });
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/schedule/{id:long}/restore", (HttpContext http, long id, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    var elevated = Elevated.Is(me);
    if (elevated ? !Elevated.MayOpen(connection, "scheduler") : !Members.IsStaff(me))
        return elevated ? ElevatedRefused() : Results.Json(new { error = "The Scheduler is for the GM and AGMs." }, statusCode: 403);
    if (elevated && !ElevatedMayChange(connection, me, franchise, id)) return ElevatedRefused(ElevatedHub.NotTheirs);
    if (!Schedule.Restore(connection, franchise, id)) return NotFound("There is nothing to bring back.");
    live.Publish("schedule.saved", new { });
    return Results.Ok(new { ok = true, @event = Schedule.Get(connection, franchise, id) });
});

// A Tryouts session's day and times: set from Tryouts ("Change") or from the Scheduler.
app.MapPost("/api/schedule/tryout-time", (HttpContext http, TryoutTimeRequest body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    // "Change" in Tryouts is this too, so for an elevated scout it goes by the Tryouts tab
    // (not the Scheduler's), and the session must be of a tier they hold.
    if (Elevated.Is(me))
    {
        if (!Elevated.MayOpen(connection, "tryout")) return ElevatedRefused();
        if (!Elevated.HoldsSession(connection, me, franchise, body.SessionId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    }
    else if (!Members.IsStaff(me)) return Results.Json(new { error = "The Scheduler is for the GM and AGMs." }, statusCode: 403);
    var (id, problem) = Schedule.SetTryoutTime(connection, franchise, body.SessionId, body.Date, body.Start, body.End, me);
    if (id is null) return Results.BadRequest(new { error = problem });
    live.Publish("schedule.saved", new { });
    return Results.Ok(new { ok = true, @event = Schedule.Get(connection, franchise, id.Value) });
});

// ---- the DND list (Longlist > Show > DND) ----
//
// Players the franchise will not draft, each with the reason. For the GM and AGMs; a scout
// never sees it, and to a scout a DND player is simply outside their tiers. See Dnd.

app.MapGet("/api/dnd", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (StaffOrElevated(connection, me, "The DND list is for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey);
    if (string.IsNullOrWhiteSpace(franchise)) return Results.Ok(new { franchise = (string?)null, players = Array.Empty<object>() });
    return DndReply(connection, me, new { franchise, players = Dnd.List(connection, franchise).Select(DndView) });
});

app.MapPost("/api/dnd", (HttpContext http, DndRequest body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "The DND list is for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey);
    if (string.IsNullOrWhiteSpace(franchise)) return Results.BadRequest(new { error = "Pick your franchise in Settings first." });

    var rscId = string.IsNullOrWhiteSpace(body.RscId) ? null : body.RscId.Trim();
    var name = (body.Name ?? "").Trim();
    // An elevated scout marks only a player of a tier they hold, found the way the list finds
    // them: by RSC ID, or by a typed name that is one pool player's. Checked before anything
    // is said about the name, so nothing tells them who else is in the pool.
    if (elevated && !Elevated.HoldsPlayer(connection, me, rscId ?? Dnd.PoolId(connection, name))) return ElevatedRefused(ElevatedHub.NotTheirs);
    // A pool player is named as the pool names them, whatever was sent.
    if (rscId is not null)
    {
        var pooled = connection.ExecuteScalar<string?>("SELECT player_name FROM player_pool WHERE rsc_id = @rscId;", new { rscId });
        if (pooled is null) return Results.BadRequest(new { error = "That player is not in the player pool." });
        name = pooled;
    }
    if (name.Length == 0) return Results.BadRequest(new { error = "Pick a player." });
    if (name.Length > 80) return Results.BadRequest(new { error = "That name is too long." });
    // A typed name that two pool players share would rule out both; one of them is picked instead.
    if (rscId is null && Dnd.PoolNamed(connection, name) > 1)
        return Results.Json(new { error = $"More than one player is called {name}. Pick the one you mean from the search." }, statusCode: 409);
    rscId ??= Dnd.PoolId(connection, name);
    if (Dnd.IsDnd(connection, franchise, rscId, name))
        return Results.Json(new { error = $"{name} is already on the DND list." }, statusCode: 409);
    var (reason, problem) = Dnd.CheckReason(body.Reason);
    if (reason is null) return Results.BadRequest(new { error = problem });

    var id = Dnd.Mark(connection, franchise, rscId, name, reason, "dnd", null, me);
    live.Publish("dnd.saved", new { });
    live.Changed();
    return DndReply(connection, me, new { ok = true, player = DndView(Dnd.Get(connection, franchise, id)!) });
});

app.MapPost("/api/dnd/{id:long}/reason", (HttpContext http, long id, DndReasonRequest body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "The DND list is for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !ElevatedHoldsDnd(connection, me, franchise, id)) return ElevatedRefused(ElevatedHub.NotTheirs);
    var (reason, problem) = Dnd.CheckReason(body.Reason);
    if (reason is null) return Results.BadRequest(new { error = problem });
    if (!Dnd.SetReason(connection, franchise, id, reason, me)) return NotFound("That player is no longer on the DND list.");
    live.Publish("dnd.saved", new { });
    return DndReply(connection, me, new { ok = true, player = DndView(Dnd.Get(connection, franchise, id)!) });
});

app.MapPost("/api/dnd/{id:long}/remove", (HttpContext http, long id, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "The DND list is for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !ElevatedHoldsDnd(connection, me, franchise, id)) return ElevatedRefused(ElevatedHub.NotTheirs);
    if (!Dnd.Remove(connection, franchise, id)) return NotFound("That player is no longer on the DND list.");
    live.Publish("dnd.saved", new { });
    live.Changed();
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/dnd/{id:long}/restore", (HttpContext http, long id, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "The DND list is for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !ElevatedHoldsDnd(connection, me, franchise, id)) return ElevatedRefused(ElevatedHub.NotTheirs);
    if (!Dnd.Restore(connection, franchise, id)) return NotFound("There is nothing to put back.");
    live.Publish("dnd.saved", new { });
    live.Changed();
    return DndReply(connection, me, new { ok = true, player = DndView(Dnd.Get(connection, franchise, id)!) });
});

// ---- every scout's rating of a longlist player ----
//
// Clicking a longlist card shows the GM and AGMs each scout's rating of that player, and lets
// them leave one out of the player's scores. A scout never sees any of it, and their own page
// is unchanged: what they gave is still theirs to see and edit. See LeftOutRatings.

app.MapGet("/api/longlist/left-out", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Every scout's ratings are for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    var counts = LeftOutRatings.Counts(connection, franchise);
    // An elevated scout's longlist has only the cards of their tiers, so only those are counted for them.
    return Results.Ok(counts.Where(c => !elevated || Elevated.HoldsCard(connection, me, franchise, c.Key)).ToDictionary(c => c.Key.ToString(), c => c.Value));
});

app.MapGet("/api/longlist/{entryId:long}/scouts", (HttpContext http, long entryId) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Every scout's ratings are for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !Elevated.HoldsCard(connection, me, franchise, entryId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    return LeftOutRatings.Card(connection, franchise, entryId) is { } card
        ? CardReply(connection, me, entryId, card)
        : NotFound("That player is not on the longlist.");
});

// Leaves a scout's rating out, or, for one already left out, changes the reason (an empty one
// clears it). The fresh card comes back, and the other open longlists are told to read theirs.
app.MapPost("/api/longlist/{entryId:long}/scouts/{key}/leave-out", (HttpContext http, long entryId, string key, LeaveOutRequest? body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Every scout's ratings are for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !Elevated.HoldsCard(connection, me, franchise, entryId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    var (reason, problem) = LeftOutRatings.CheckReason(body?.Reason);
    if (problem is not null) return Results.BadRequest(new { error = problem });
    if (!LeftOutRatings.OnLonglist(connection, franchise, entryId)) return NotFound("That player is not on the longlist.");
    if (LeftOutRatings.Find(connection, franchise, entryId, key) is not { } rating) return NotFound("That rating is not on this player any more.");

    LeftOutRatings.LeaveOut(connection, rating, setReason: body?.Reason is not null, reason, me);
    PublishLeftOut(http, live, entryId);
    return CardReply(connection, me, entryId, LeftOutRatings.Card(connection, franchise, entryId));
});

// Changes only the reason of a rating that is left out; never leaves one out. When it counts
// (another manager counted it again while the reason was typed), nothing changes: 409, with the
// card as it is now.
app.MapPost("/api/longlist/{entryId:long}/scouts/{key}/reason", (HttpContext http, long entryId, string key, LeaveOutRequest? body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Every scout's ratings are for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !Elevated.HoldsCard(connection, me, franchise, entryId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    var (reason, problem) = LeftOutRatings.CheckReason(body?.Reason);
    if (problem is not null) return Results.BadRequest(new { error = problem });
    if (!LeftOutRatings.OnLonglist(connection, franchise, entryId)) return NotFound("That player is not on the longlist.");
    if (LeftOutRatings.Find(connection, franchise, entryId, key) is not { } rating) return NotFound("That rating is not on this player any more.");

    if (!LeftOutRatings.SetReason(connection, entryId, rating.Scout, reason))
        return CardReply(connection, me, entryId, new
        {
            error = "That rating counts again (someone counted it again meanwhile), so the reason was not kept.",
            card = LeftOutRatings.Card(connection, franchise, entryId),
        }, 409);
    PublishLeftOut(http, live, entryId);
    return CardReply(connection, me, entryId, LeftOutRatings.Card(connection, franchise, entryId));
});

app.MapPost("/api/longlist/{entryId:long}/scouts/{key}/count-again", (HttpContext http, long entryId, string key, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Every scout's ratings are for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !Elevated.HoldsCard(connection, me, franchise, entryId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    if (!LeftOutRatings.OnLonglist(connection, franchise, entryId)) return NotFound("That player is not on the longlist.");
    if (LeftOutRatings.Find(connection, franchise, entryId, key) is not { } rating) return NotFound("That rating is not on this player any more.");

    LeftOutRatings.CountAgain(connection, entryId, rating.Scout);
    PublishLeftOut(http, live, entryId);
    return CardReply(connection, me, entryId, LeftOutRatings.Card(connection, franchise, entryId));
});

// ---- assigning a longlist player to scouts ----
//
// "Assign scout" on a longlist card: the GM and AGMs give a player to scouts who cover that
// player's tier, and the player then shows on those scouts' own lists, marked as assigned. A
// scout never sees who else was given a player, or who gave them. See ScoutDash.

// The tryouts still to come, for a player's profile on the Players page: the GM or an AGM
// picks one to invite them to, which adds them to that session (the hub's tryout.addPlayer).
app.MapGet("/api/tryouts/upcoming", (HttpContext http, string? rscId, string? name) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Only the GM and AGMs run tryouts.", "tryout") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    var who = (name ?? "").Trim();
    var sessions = TryoutInvites.Upcoming(connection, franchise, rscId, who);
    if (elevated)
    {
        // The player must be one of theirs (found as inviting them finds them: by RSC ID, or by
        // a name that is one pool player's), and the tryouts are the ones of the tiers they hold.
        if (!Elevated.HoldsPlayer(connection, me, string.IsNullOrWhiteSpace(rscId) ? Dnd.PoolId(connection, who) : rscId.Trim()))
            return ElevatedRefused(ElevatedHub.NotTheirs);
        sessions = sessions.Where(s => Elevated.HoldsSession(connection, me, franchise, s.SessionId)).ToList();
    }
    return Results.Ok(new
    {
        dnd = Dnd.IsDnd(connection, franchise, string.IsNullOrWhiteSpace(rscId) ? null : rscId.Trim(), who),
        sessions = sessions.Select(s => new { sessionId = s.SessionId, name = s.Name, tier = s.Tier, date = s.Date, start = s.Start, @in = s.In }),
    });
});

app.MapGet("/api/longlist/{entryId:long}/assign", (HttpContext http, long entryId) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Assigning scouts is for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !Elevated.HoldsCard(connection, me, franchise, entryId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    return ScoutDash.Picker(connection, franchise, entryId) is { } picker
        ? CardReply(connection, me, entryId, AssignView(picker))
        : NotFound("That player is not on the longlist.");
});

// Says what is wanted (assigned or not), not "flip it": two managers pressing the same scout
// at once both end with what they asked for. Taking an assignment back is always allowed.
app.MapPost("/api/longlist/{entryId:long}/assign/{key}", (HttpContext http, long entryId, string key, AssignRequest body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Assigning scouts is for the GM and AGMs.", "longlist") is { } refused) return refused;
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    if (elevated && !Elevated.HoldsCard(connection, me, franchise, entryId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    if (ScoutDash.Picker(connection, franchise, entryId) is not { } picker) return NotFound("That player is not on the longlist.");
    if (ScoutDash.Resolve(connection, entryId, key) is not { } scout) return NotFound("That person is not on the team any more.");

    if (body.On)
    {
        // Only to someone who scouts this player now: an active scout with the player's tier.
        if (picker.Scouts.All(s => s.Key != key))
        {
            var isScout = scout is { IsActive: true, Role: Members.Scout };
            // An elevated scout is told the player's tier their way (see Elevated.PlayerTier), here too.
            var tierSaid = elevated ? connection.ExecuteScalar<string?>("SELECT name FROM tiers WHERE tier_id = @tier;", new { tier = Elevated.PlayerTier(connection, Dnd.Card(connection, franchise, entryId)?.RscId) }) ?? "that tier" : picker.Tier;
            var error = picker.Why is "nopool" ? $"{picker.Name} is not in the player pool, so no scout can be given them."
                : picker.Why is "notier" ? $"Your franchise has no team in {tierSaid}, so no scout covers it."
                : isScout ? $"{scout.DisplayName} does not scout {tierSaid} any more."
                : $"{scout.DisplayName} is not a scout any more.";
            return CardReply(connection, me, entryId, new { error, picker = AssignView(picker) }, 409);
        }
        ScoutDash.Assign(connection, entryId, scout.DiscordId, me);
    }
    else ScoutDash.Unassign(connection, entryId, scout.DiscordId);

    live.Changed();   // the scout's own page: the player arrives, or stops being marked as assigned
    live.Publish("longlist.changed", new { entryId, change = LeftOutRatings.ChangeId(http.Request.Headers[LeftOutRatings.ChangeHeader].ToString()) });
    return CardReply(connection, me, entryId, AssignView(ScoutDash.Picker(connection, franchise, entryId)!));
});

// The live word about a change to a player's left-out ratings. It names the change the way the
// page that made it did, so that page (and only that page) knows the word is about its own change.
static void PublishLeftOut(HttpContext http, LiveUpdates live, long entryId)
    => live.Publish("ratings.leftout", new { entryId, change = LeftOutRatings.ChangeId(http.Request.Headers[LeftOutRatings.ChangeHeader].ToString()) });

// ---- the scouting criteria ----
//
// What scouts rate a player on (Settings > Scouting). The GM renames them, adds and removes
// them, and puts them in order; nobody else changes them, an AGM included. Removing one keeps
// its ratings, out of sight, so it can be brought back; only "delete for good", on one already
// removed, destroys any. See ScoutCriteria.

app.MapGet("/api/scout-criteria", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    // A scout is sent the names of the criteria in use with their own page, and nothing else:
    // not the removed ones, and not how many ratings anyone has made.
    if (!Members.IsStaff(me) && !Elevated.Is(me))
        return Results.Json(new { error = "The scouting criteria are for the GM and AGMs." }, statusCode: 403);
    // An elevated scout rates in the hub as an AGM does, so is told what there is to rate on:
    // the criteria in use, in their order, and which version of the list that is. Not the
    // rest of what Settings > Scouting shows the GM: how many ratings and scouts each has
    // (counted across every tier), the removed ones, and who removed them.
    if (Elevated.Is(me))
    {
        var inUse = ScoutCriteria.Active(connection);
        return Results.Ok(new
        {
            criteria = inUse.Select(c => new { key = c.Key, label = c.Label, @short = c.Short }),
            rev = ScoutCriteria.Rev(inUse),
        });
    }
    return Results.Ok(ScoutCriteria.State(connection));
});

// Every change answers with the whole list again, and tells the open pages: the GM's and AGMs'
// by name, and everyone's (scouts' too) that something changed, so each reads its own view.
IResult CriteriaAnswer(SqliteConnection connection, LiveUpdates live, ScoutCriteria.Change change)
{
    if (change.ArchivedMatch is not null)
        return Results.Ok(new
        {
            added = false, archivedMatch = change.ArchivedMatch, label = change.MatchLabel,
            ratings = change.Ratings, scouts = change.Scouts,
        });
    if (!change.Ok) return Results.BadRequest(new { error = change.Problem, state = ScoutCriteria.State(connection) });
    live.Publish("criteria.saved", new { rev = ScoutCriteria.Rev(ScoutCriteria.Active(connection)) });
    live.Changed();
    return Results.Ok(new { ok = true, key = change.Key, deletedRatings = change.Ratings, state = ScoutCriteria.State(connection) });
}

app.MapPost("/api/scout-criteria", (HttpContext http, CriterionRequest? body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return CriteriaAnswer(connection, live, ScoutCriteria.Add(connection, body?.Label, body?.Short, body?.Fresh == true));
});

// Before the routes that take a key, so "order" is never read as one.
app.MapPost("/api/scout-criteria/order", (HttpContext http, CriteriaOrderRequest? body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return CriteriaAnswer(connection, live, ScoutCriteria.Reorder(connection, body?.Keys));
});

app.MapPost("/api/scout-criteria/{key}", (HttpContext http, string key, CriterionRequest? body, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return CriteriaAnswer(connection, live, ScoutCriteria.Rename(connection, key, body?.Label, body?.Short));
});

app.MapPost("/api/scout-criteria/{key}/archive", (HttpContext http, string key, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsOwner: true } me) return GmOnly();
    return CriteriaAnswer(connection, live, ScoutCriteria.Archive(connection, key, me.DisplayName));
});

app.MapPost("/api/scout-criteria/{key}/restore", (HttpContext http, string key, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return CriteriaAnswer(connection, live, ScoutCriteria.Restore(connection, key));
});

// The one change that destroys ratings, and only on a criterion already removed.
app.MapPost("/api/scout-criteria/{key}/delete", (HttpContext http, string key, LiveUpdates live) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsOwner: true } me) return GmOnly();
    return CriteriaAnswer(connection, live, ScoutCriteria.Delete(connection, key, me.DisplayName));
});

// ---- the Trade Board's "trade up / down to a round" ----
//
// How many rounds each tier's draft has, so a pick is offered only rounds that exist (see
// TradeRounds and hub-trade-kind.js). For the GM and AGMs, like the board itself.

app.MapGet("/api/board/rounds", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (!Members.IsStaff(me)) return Results.Json(new { error = "The Trade Board is for the GM and AGMs." }, statusCode: 403);
    return Results.Ok(new { tiers = TradeRounds.Of(connection), futureDefault = TradeRounds.FutureDefault });
});

// ---- how each person likes their screens ----
//
// One person's own layout choices (the Players spreadsheet's columns and saved presets).
// Read and written only as the person they belong to; nobody sees or changes another's.

app.MapGet("/api/prefs/{key}", (HttpContext http, string key) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (!prefKeys.Contains(key)) return NotFound("There is no such preference.");

    var value = connection.ExecuteScalar<string?>(
        "SELECT value FROM server_member_prefs WHERE discord_id = @id AND pref_key = @key;", new { id = me.DiscordId, key });
    return Results.Text($"{{\"value\":{value ?? "null"}}}", "application/json");
});

app.MapPost("/api/prefs/{key}", async (HttpContext http, string key) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (!prefKeys.Contains(key)) return NotFound("There is no such preference.");

    // Read with a hard cap, and kept only if it is a JSON object: this is stored and handed
    // back as it is, so anything else is turned away here.
    using var buffer = new MemoryStream();
    var chunk = new byte[4096];
    int read;
    while ((read = await http.Request.Body.ReadAsync(chunk)) > 0)
    {
        buffer.Write(chunk, 0, read);
        if (buffer.Length > 16 * 1024) return Results.BadRequest(new { error = "That is too much to save." });
    }
    string value;
    try
    {
        using var parsed = System.Text.Json.JsonDocument.Parse(buffer.ToArray());
        if (parsed.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            return Results.BadRequest(new { error = "That is not a set of preferences." });
        value = parsed.RootElement.GetRawText();
    }
    catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "That is not a set of preferences." }); }

    connection.Execute(
        """
        INSERT INTO server_member_prefs (discord_id, pref_key, value, updated_at) VALUES (@id, @key, @value, @now)
        ON CONFLICT (discord_id, pref_key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
        """, new { id = me.DiscordId, key, value, now = DateTime.UtcNow.ToString("O") });
    return Results.Ok(new { ok = true });
});

// ---- what's new ----
//
// The release notes for the version this server is on, and whether this GM or AGM has seen
// them yet: the page shows them once, the first time each person opens it after an update.

app.MapGet("/api/whatsnew", async (HttpContext http, IReleaseNotes notes, CancellationToken ct) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { } me || !Members.IsStaff(me))
        return Results.Json(new { error = "What's new is for the GM and AGMs." }, statusCode: 403);
    var current = ServerUpdater.CurrentVersion;
    var unseen = WhatsNew.SeenVersion(connection, me.DiscordId) != current;
    // Not asked of GitHub for someone who has already put this version away.
    var text = unseen ? await WhatsNew.NotesAsync(connection, notes, current, ct) : null;
    return Results.Ok(new { version = current, notes = text, unseen, url = $"https://github.com/{GitHubReleases.Repo}/releases/tag/v{current}" });
});

// The notes whether or not they have been seen: Settings > This release > What's new.
app.MapGet("/api/whatsnew/notes", async (HttpContext http, IReleaseNotes notes, CancellationToken ct) =>
{
    using var connection = Open();
    if (!Members.IsStaff(Caller(http, connection)))
        return Results.Json(new { error = "What's new is for the GM and AGMs." }, statusCode: 403);
    var current = ServerUpdater.CurrentVersion;
    var text = await WhatsNew.NotesAsync(connection, notes, current, ct);
    return Results.Ok(new { version = current, notes = text, url = $"https://github.com/{GitHubReleases.Repo}/releases/tag/v{current}" });
});

app.MapPost("/api/whatsnew/seen", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { } me || !Members.IsStaff(me))
        return Results.Json(new { error = "What's new is for the GM and AGMs." }, statusCode: 403);
    WhatsNew.MarkSeen(connection, me.DiscordId, ServerUpdater.CurrentVersion);
    return Results.Ok(new { ok = true });
});

// ---- Tracker Network links (player profiles) ----
//
// For the GM and AGMs, like the roster notes.
//
// One player's at a time: every profile RSC's tracker links sheet has for them, and the link
// the GM or an AGM saved, if any. Asked for as a profile opens — the sheet holds thousands of
// players and a profile needs only its own.
app.MapGet("/api/tracker-links/{rscId}", (HttpContext http, string rscId) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Tracker links are for the GM and AGMs.", "players") is { } refused) return refused;

    // For an elevated scout, a player of a tier they hold: the links open from that player's profile.
    if (elevated && !Elevated.HoldsPlayer(connection, me, rscId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    var saved = TrackerLinks.Saved(connection, franchise, rscId);
    var savedProfile = TrackerLinks.Profile(saved);
    return Results.Ok(new
    {
        saved = saved is null ? null : new { url = saved, platform = savedProfile?.Platform, handle = savedProfile?.Handle },
        profiles = TrackerLinks.FromSheet(connection, rscId),
    });
});

app.MapPost("/api/tracker-link", (HttpContext http, TrackerLinkRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Tracker links are for the GM and AGMs.", "players") is { } refused) return refused;

    var rscId = (body.RscId ?? "").Trim();
    if (rscId.Length == 0) return Results.BadRequest(new { error = "Which player is the link for?" });
    if (elevated && !Elevated.HoldsPlayer(connection, me, rscId)) return ElevatedRefused(ElevatedHub.NotTheirs);
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey);
    if (string.IsNullOrWhiteSpace(franchise)) return Results.BadRequest(new { error = "Pick your franchise in Settings first." });

    // An empty box removes the link. Anything else has to be a Tracker Network link.
    string? url = null;
    if (!string.IsNullOrWhiteSpace(body.Url))
    {
        url = TrackerLinks.Clean(body.Url);
        if (url is null) return Results.BadRequest(new { error = "That is not a Tracker Network link. Copy the address of the player's profile on rocketleague.tracker.network." });
    }

    TrackerLinks.Set(connection, franchise, rscId, url, me.DiscordId);
    return Results.Ok(new { url });
});

// ---- who is writing in a shared note ----
//
// See NoteLocks. For the GM and AGMs: the shared notes are theirs, and scouts' own scouting
// notes are per person and need none of this.

app.MapGet("/api/note-locks", (HttpContext http, NoteLocks locks) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Shared notes are for the GM and AGMs.", "roster") is { } refused) return refused;
    var held = locks.All();
    if (elevated)
    {
        // Only the notes they could write in themselves, and never anyone else's Discord id:
        // the page needs the id only to tell its own hold from another's.
        var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
        return Results.Ok(new
        {
            me = me.DiscordId,
            locks = held.Where(h => Elevated.HoldsNote(connection, me, franchise, h.Key))
                .ToDictionary(h => h.Key, h => new { id = h.Value.Id == me.DiscordId ? me.DiscordId : "", name = h.Value.Name }),
        });
    }
    return Results.Ok(new { me = me.DiscordId, locks = held.ToDictionary(h => h.Key, h => new { id = h.Value.Id, name = h.Value.Name }) });
});

app.MapPost("/api/note-locks/hold", (HttpContext http, NoteLockRequest body, NoteLocks locks) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    var elevated = Elevated.Is(me);
    if (StaffOrElevated(connection, me, "Shared notes are for the GM and AGMs.", "roster") is { } refused) return refused;
    if (!NoteLocks.IsKey(body.Key)) return Results.BadRequest(new { error = "That is not a note." });
    // An elevated scout writes only in the notes of a tier they hold: a shortlisted player's, never one of Current Rosters'.
    if (elevated && !Elevated.HoldsNote(connection, me, SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "", body.Key)) return ElevatedRefused(ElevatedHub.NotTheirs);

    var other = locks.Hold(body.Key!, me.DiscordId, me.DisplayName);
    return Results.Ok(new { held = other is null, by = other?.Name });
});

app.MapPost("/api/note-locks/release", (HttpContext http, NoteLockRequest body, NoteLocks locks) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (NoteLocks.IsKey(body.Key)) locks.Release(body.Key!, me.DiscordId);
    return Results.Ok(new { ok = true });
});

app.Run();

// ---- helpers ----

SqliteConnection Open()
{
    var connection = new SqliteConnection(paths.ConnectionString);
    connection.Open();
    return connection;
}

string? ReadSetting(string key)
{
    using var connection = Open();
    return SettingsRepository.Get(connection, key);
}

Member? Caller(HttpContext http, SqliteConnection connection)
    => Members.FromSession(connection, http.Request.Cookies[SessionCookie]);

// The two questions asked before anyone has signed in (home or hosted; tunnel or port
// forwarding) can be answered by whoever is running the wizard. Once the server has an
// owner, only the owner can change them.
bool MayConfigure(HttpContext http, SqliteConnection connection)
    => Members.Owner(connection) is null || Caller(http, connection)?.IsOwner == true;

// Where Discord sends the browser back. It has to match an address registered on the Discord
// application exactly, so a server on a public address sets it explicitly.
string RedirectUri(HttpContext http)
    => Environment.GetEnvironmentVariable("GMHUB_DISCORD_REDIRECT") is { Length: > 0 } set
        ? set
        : Discord.RedirectFor(http.Request.Scheme, http.Request.Host.Value ?? "");

// The address a request came in on. Anywhere but this computer it is given as https, whatever
// the last hop looked like: a browser will not keep a sign-in to a plain-http address that
// is not its own computer, so a plain one could never be the truth worth passing on.
string Reached(HttpContext http)
{
    var host = http.Request.Host.Value ?? "";
    var scheme = ServerAddress.IsThisComputer(host) ? http.Request.Scheme : Uri.UriSchemeHttps;
    return $"{scheme}://{host}";
}

// The address this request reached the server by. When it is the address the GM gave, the
// GM's spelling of it is used: behind a proxy the server itself sees plain http, and the
// GM's says https.
string Origin(HttpContext http, SqliteConnection connection)
{
    var given = ServerAddress.Read(SettingsRepository.Get(connection, Setup.AddressKey)).Address;
    if (given is not null && string.Equals(new Uri(given).Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
        return given;
    return Reached(http);
}

string? GoogleAccount()
{
    if (!File.Exists(paths.GoogleKeyPath)) return null;
    return GoogleKey.Inspect(File.ReadAllBytes(paths.GoogleKeyPath)).ClientEmail;
}

// A plain page with one message and one way on. With no action given, the way on is back to
// the server's front page. `head` is HTML already made safe by the caller: tags for the page's
// head. The page has the sign-in card's look (server.css): the franchise's logo and name on
// top once the GM has put a logo up, the title, the message and the one button. Like the
// front page and the hub, it opens in its reader's own theme (dark for anyone not signed in)
// and loads appearance.js, which draws the franchise's backdrop: a scout link is the first
// page a new scout sees, and it should look like the rest of the franchise's server.
IResult Page(HttpContext http, string message, (string Href, string Label)? action = null, string head = "")
{
    string? stamp, franchise;
    string theme;
    using (var connection = Open())
    {
        stamp = Branding.Version(connection);
        franchise = stamp is null ? null : SettingsRepository.Get(connection, Setup.FranchiseKey);
        theme = Appearance.ThemeOf(connection, Caller(http, connection)?.DiscordId);
    }
    var brand = stamp is null ? ""
        : $"<img class=\"card-logo\" src=\"/branding/logo?v={stamp}\" alt=\"\">"
          + (string.IsNullOrEmpty(franchise) ? "" : $"<p class=\"eyebrow\">{WebUtility.HtmlEncode(franchise)}</p>");
    var title = stamp is null ? "GM Hub Server" : "GM Hub";
    // The tab follows the same rule as the hub page: the franchise's name once a logo is up.
    var tab = stamp is null ? "GM Hub Server" : string.IsNullOrEmpty(franchise) ? "GM Hub" : $"{franchise} · GM Hub";
    var go = action is { } a
        ? $"<a class=\"button discord\" href=\"{WebUtility.HtmlEncode(a.Href)}\">{WebUtility.HtmlEncode(a.Label)}</a>"
        : "<a class=\"button\" href=\"/\">Back to GM Hub Server</a>";
    return Results.Content(
        "<!doctype html>" + Appearance.HtmlTag(theme)
        + "<head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
        + $"<title>{WebUtility.HtmlEncode(tab)}</title>"
        + "<link rel=\"preconnect\" href=\"https://fonts.googleapis.com\"><link rel=\"preconnect\" href=\"https://fonts.gstatic.com\" crossorigin>"
        + "<link rel=\"stylesheet\" href=\"https://fonts.googleapis.com/css2?family=Inter:wght@100..900&amp;display=swap\">"
        + "<link rel=\"stylesheet\" href=\"/server.css\">"
        // A module, so it runs once the page is read; it needs no sign-in to draw the backdrop.
        + "<script type=\"module\" src=\"/appearance.js\"></script>"
        + head
        + "</head><body><main><section class=\"card page-card\">"
        + brand
        + $"<h1>{title}</h1>"
        + $"<p class=\"dim\">{WebUtility.HtmlEncode(message)}</p>"
        + $"<div class=\"row\">{go}</div>"
        + "</section></main>"
        + $"<footer class=\"build\">GM Hub Server · {Stage} · v{WebUtility.HtmlEncode(version)}</footer>"
        + "</body></html>",
        "text/html; charset=utf-8");
}

// A reply to one of the hub's requests, written the way the desktop app writes them so the// pages read the same field names in both.IResult HubReply(object? result) => Results.Text(    System.Text.Json.JsonSerializer.Serialize(new { result }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }),    "application/json");
// One of the logo's pictures, or 404 when there is no logo. Always said to be the kind of
// picture the server found inside it, and never to be read as anything else. Asked for by its
// versioned address (?v=), it is kept by the browser for good, since a new logo gets a new
// address; asked for without it (as /favicon.ico is), it is checked with the server each time.
IResult BrandingPicture(HttpContext http, bool icon)
{
    using var connection = Open();
    var headers = http.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    if (Branding.Get(connection) is not { } kept) return Results.NotFound();

    var stamp = kept.Version;
    var tag = $"\"{stamp}-{(icon ? "icon" : "logo")}\"";
    headers.ETag = tag;
    headers.CacheControl = http.Request.Query["v"] == stamp ? "public, max-age=31536000, immutable" : "no-cache";
    // Opened on its own, it is a picture and nothing more.
    headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
    if (http.Request.Headers.IfNoneMatch.ToString().Contains(tag, StringComparison.Ordinal))
        return Results.StatusCode(StatusCodes.Status304NotModified);
    return Results.Bytes(icon ? kept.Icon : kept.Logo, icon ? kept.IconType : kept.LogoType);
}

// A reply to one of the hub's requests, written the way the desktop app writes them so the
// pages read the same field names in both.
IResult HubReply(object? result) => Results.Text(
    System.Text.Json.JsonSerializer.Serialize(new { result }, HubJson),
    "application/json");

// The draft page's quick read, put right for the off season: the pool counted down again, the
// franchise's own expiring players taken back out of its picks, and the page's state read
// afresh from the corrected pool rather than the one the read left behind.
async Task<object?> AfterDraftPoll(object? polled, System.Text.Json.JsonElement args, string franchise, HashSet<string> followedBefore)
{
    var notPicks = OffSeason.AfterDraftPoll(paths.ConnectionString, franchise, followedBefore);
    if (System.Text.Json.JsonSerializer.SerializeToNode(polled, HubJson) is not System.Text.Json.Nodes.JsonObject reply
        || reply["ok"]?.GetValue<bool>() != true)
        return polled;
    if (notPicks > 0 && reply["fresh"] is { } fresh)
        reply["fresh"] = Math.Max(0, fresh.GetValue<int>() - notPicks);
    var asked = args.ValueKind == System.Text.Json.JsonValueKind.Object ? args : System.Text.Json.JsonSerializer.SerializeToElement(new { });
    reply["state"] = System.Text.Json.JsonSerializer.SerializeToNode(await hub.Router.InvokeAsync("invites.get", asked), HubJson);
    return reply;
}

// Settings > Source sheets: the hub's own list, with the server's own sheets (the Active Roster
// Status sheet and the Rolling Tier List) added at the end in the same shape, so the hub's page
// draws them and saves them like the rest.
object? WithServerSheets(object? sheets)
{
    if (System.Text.Json.JsonSerializer.SerializeToNode(sheets, HubJson) is not System.Text.Json.Nodes.JsonObject reply
        || reply["sheets"] is not System.Text.Json.Nodes.JsonArray list)
        return sheets;
    using var connection = Open();
    foreach (var key in new[] { RosterStatus.SheetKey, RollingTiers.SheetKey })
    {
        var link = SheetLinks.Find(key)!;
        list.Add(System.Text.Json.JsonSerializer.SerializeToNode(
            new { key = link.Key, label = link.Label, hint = link.Hint, value = link.Value(connection) ?? "" }, HubJson));
    }
    return reply;
}

// Saves the Rolling Tier List's sheet, the way the Active Roster Status sheet is saved below: a
// Google link or bare id, opened with the server's key before it is accepted. Blank turns it off.
//
// Nothing but an elevated scout's tiers is drawn from the list, so blanking it drops what it
// said at once: in the off season they are then shown no players, rather than tiers from a sheet
// the GM has just said not to use. A new sheet in the off season starts a sync, which reads it;
// until that has read it the last list is kept.
async Task<IResult> SetRollingTiersSheet(string? pasted, IGoogleAccess google, SyncService sync)
{
    var text = (pasted ?? "").Trim();
    if (text.Length == 0)
    {
        using var clearing = Open();
        SettingsRepository.Set(clearing, RollingTiers.SheetKey, "");
        RollingTiers.Forget(clearing);
        return HubReply(new { ok = true });
    }

    var id = SheetLinks.ParseId(text);
    if (id is null) return Results.BadRequest(new { error = "That doesn't look like a Google Sheets link." });
    try
    {
        var (sheets, _) = google.Open(paths.GoogleKeyPath);
        await sheets.GetTitleAsync(id);
    }
    catch (Exception)
    {
        return Results.BadRequest(new
        {
            error = $"The server can't open this. Share it with {GoogleAccount() ?? "the Google account from your key"} as a viewer, then try again.",
        });
    }

    using var connection = Open();
    var before = RollingTiers.SheetId(connection);
    SettingsRepository.Set(connection, RollingTiers.SheetKey, id);
    if (id != before && OffSeason.IsOn(connection) && Setup.IsComplete(connection, paths))
        sync.StartAfresh("rolling tier list changed");
    return HubReply(new { ok = true });
}

// Saves the Active Roster Status sheet: a Google link or bare id, opened with the server's key
// first as the setup wizard does, so one that cannot be read is refused now rather than failing
// a sync later. Blank turns it off.
//
// In the off season a change starts a sync: the pool still shows what the sheet last said, and
// only a sync puts it back as the Contracts sheet has it before the new choice is applied. Until
// then what it last said is kept, so the players it took off the GM's teams still show as
// leaving rather than nowhere; that sync drops it once the sheet is turned off.
async Task<IResult> SetRosterStatusSheet(string? pasted, IGoogleAccess google, SyncService sync)
{
    var text = (pasted ?? "").Trim();
    if (text.Length == 0)
    {
        using var clearing = Open();
        var was = RosterStatus.SheetId(clearing);
        SettingsRepository.Set(clearing, RosterStatus.SheetKey, "");
        if (!OffSeason.IsOn(clearing)) RosterStatus.Forget(clearing);   // not in use out of season
        else if (was is not null && Setup.IsComplete(clearing, paths)) sync.StartAfresh("roster status sheet changed");
        return HubReply(new { ok = true });
    }

    var id = SheetLinks.ParseId(text);
    if (id is null) return Results.BadRequest(new { error = "That doesn't look like a Google Sheets link." });
    try
    {
        var (sheets, _) = google.Open(paths.GoogleKeyPath);
        await sheets.GetTitleAsync(id);
    }
    catch (Exception)
    {
        return Results.BadRequest(new
        {
            error = $"The server can't open this. Share it with {GoogleAccount() ?? "the Google account from your key"} as a viewer, then try again.",
        });
    }

    using var connection = Open();
    var before = RosterStatus.SheetId(connection);
    SettingsRepository.Set(connection, RosterStatus.SheetKey, id);
    if (id != before && OffSeason.IsOn(connection) && Setup.IsComplete(connection, paths))
        sync.StartAfresh("roster status sheet changed");
    return HubReply(new { ok = true });
}

// Tryouts and the Scheduler kept in step: a new session given a day goes on the Scheduler, a
// deleted one leaves it, a renamed one counts as a change to its entry, and each session in
// Tryouts is sent with its day and times.
object? TryoutsAndSchedule(string method, object? result, (string? Date, string? Start, string? End)? time, long? sessionId, Member me, LiveUpdates live)
{
    using var connection = Open();
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    switch (method)
    {
        case "tryout.createSession" when time is { } t:
            if (System.Text.Json.JsonSerializer.SerializeToNode(result, HubJson)?["sessionId"]?.GetValue<long>() is { } made)
                Schedule.SetTryoutTime(connection, franchise, made, t.Date, t.Start, t.End, me);
            live.Publish("schedule.saved", new { });
            return result;
        case "tryout.deleteSession":
            if (sessionId is { } id) Schedule.ForgetSession(connection, id);
            live.Publish("schedule.saved", new { });
            return result;
        case "tryout.renameSession":
            if (sessionId is { } renamed) Schedule.SessionRenamed(connection, renamed, me);
            live.Publish("schedule.saved", new { });
            return result;
        case "tryout.createSession":
            live.Publish("schedule.saved", new { });
            return result;
        case "tryout.get":
            if (System.Text.Json.JsonSerializer.SerializeToNode(result, HubJson) is not System.Text.Json.Nodes.JsonObject reply
                || reply["sessions"] is not System.Text.Json.Nodes.JsonArray sessions)
                return result;
            var times = Schedule.SessionTimes(connection, franchise);
            foreach (var node in sessions)
            {
                if (node is not System.Text.Json.Nodes.JsonObject session) continue;
                var known = session["sessionId"]?.GetValue<long>() is { } sid && times.TryGetValue(sid, out var when) ? when : default((long EventId, string Date, string? Start, string? End)?);
                session["date"] = known?.Date;
                session["start"] = known?.Start;
                session["end"] = known?.End;
                session["eventId"] = known?.EventId;
            }
            return reply;
        default:
            return result;
    }
}

// Tryouts' games, dealt the server's way (see Tryouts): again once a player comes or goes or a
// score changes, and the page is told who is left out and who is always in.
object? TryoutsDealt(string method, System.Text.Json.JsonElement args, object? result, long? sessionId)
{
    using var connection = Open();
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    // Added to a session, a player is no longer waiting to be invited to the next one.
    if (method == "tryout.addPlayer") TryoutInvites.Added(connection, franchise, args);
    if (Tryouts.Redeals(method) && sessionId is { } id)
    {
        if (method == "tryout.removePlayer" && args.TryGetProperty("seat", out var seat) && seat.TryGetInt64(out var seatNum))
            Tryouts.Forget(connection, id, seatNum);
        Tryouts.Redeal(connection, id);
    }
    else if (method == "tryout.deleteSession" && sessionId is { } gone)
        Tryouts.Forget(connection, gone);
    else if (method == "tryout.get"
        && (result as System.Text.Json.Nodes.JsonObject ?? System.Text.Json.JsonSerializer.SerializeToNode(result, HubJson) as System.Text.Json.Nodes.JsonObject) is { } reply)
        return Tryouts.Annotate(connection, reply, franchise);
    return result;
}

// The DND list's part in the hub's own requests. Checked before the hub is asked: a refusal
// to send back, or what to do to the list once the hub has done its part.
(IResult? Refused, Action<SqliteConnection>? After) DndAround(string method, System.Text.Json.JsonElement args, Member me)
{
    if (method is not ("longlist.setDesignation" or "tryout.setVerdict" or "longlist.add" or "tryout.toLonglist"
            or "longlist.toShortlist" or "longlist.setRound" or "longlist.setPriority")
        || args.ValueKind != System.Text.Json.JsonValueKind.Object)
        return (null, null);
    string? Text(string name) => args.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
    long? Number(string name) => args.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    using var connection = Open();
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";

    // A DND player's card is out of sight, but a page that has not caught up yet could still
    // show it. Nothing else is decided on it, and it never goes onto a shortlist.
    if (method is "longlist.toShortlist" or "longlist.setRound" or "longlist.setPriority"
        || (method == "longlist.setDesignation" && Text("designation") != LonglistRepository.DoNotDraft))
    {
        if (Number("entryId") is not { } hiddenId || !Dnd.HiddenCards(connection, franchise).Contains(hiddenId)) return (null, null);
        var who = Dnd.Card(connection, franchise, hiddenId)?.PlayerName ?? "That player";
        return method == "longlist.toShortlist"
            ? (HubReply(new { ok = false, reason = "on the DND list" }), null)
            : (Results.Json(new { error = $"{who} is on the DND list. Take them off it to decide anything else." }, statusCode: 409), null);
    }

    switch (method)
    {
        // Marked DND on the longlist: why, then onto the list (and so off the longlist).
        case "longlist.setDesignation" when Text("designation") == LonglistRepository.DoNotDraft:
        {
            if (Number("entryId") is not { } entryId || Dnd.Card(connection, franchise, entryId) is not { } card) return (null, null);
            var (reason, problem) = Dnd.CheckReason(Text("reason"));
            if (reason is null) return (Results.BadRequest(new { error = problem }), null);
            var before = Dnd.CardState(connection, franchise, card.RscId, card.PlayerName);
            return (null, db => Dnd.Mark(db, franchise, card.RscId, card.PlayerName, reason, "longlist", null, me, before));
        }
        // A tryout's DND call does the same; taking the call back takes them off the list.
        case "tryout.setVerdict":
        {
            if (Number("sessionId") is not { } sessionId || Number("seat") is not { } seat
                || Dnd.Seat(connection, franchise, sessionId, seat) is not { } who)
                return (null, null);
            if (Text("verdict") == LonglistRepository.DoNotDraft)
            {
                var (reason, problem) = Dnd.CheckReason(Text("reason"));
                if (reason is null) return (Results.BadRequest(new { error = problem }), null);
                var before = Dnd.CardState(connection, franchise, who.RscId, who.PlayerName);
                return (null, db => Dnd.Mark(db, franchise, who.RscId, who.PlayerName, reason, "tryout", who.Session, me, before));
            }
            // Only a DND that a tryout call made is undone by changing the call; one made on the
            // longlist or the list itself stays until it is taken off there.
            if (who.Verdict == LonglistRepository.DoNotDraft)
                return (null, db =>
                {
                    if (Dnd.Find(db, franchise, who.RscId, who.PlayerName) is { } on && Dnd.AddedFrom(db, on) == "tryout")
                        Dnd.Remove(db, franchise, on);
                });
            return (null, null);
        }
        case "longlist.add":
        {
            var name = (Text("playerName") ?? "").Trim();
            if (name.Length == 0) return (null, null);
            var rscId = Text("rscId") ?? Dnd.PoolId(connection, name);
            return Dnd.IsDnd(connection, franchise, rscId, name)
                ? (Results.Json(new { error = $"{name} is on the DND list. Take them off it there to put them back on the longlist." }, statusCode: 409), null)
                : (null, null);
        }
        case "tryout.toLonglist":
        {
            if (Number("sessionId") is not { } sessionId || Number("seat") is not { } seat
                || Dnd.Seat(connection, franchise, sessionId, seat) is not { } who)
                return (null, null);
            return Dnd.IsDnd(connection, franchise, who.RscId, who.PlayerName)
                ? (HubReply(new { ok = false, reason = "on the DND list" }), null)
                : (null, null);
        }
        default:
            return (null, null);
    }
}

// The longlist as the hub hands it back, less the cards of DND players.
object? WithoutDnd(object? result)
{
    if (System.Text.Json.JsonSerializer.SerializeToNode(result, HubJson) is not System.Text.Json.Nodes.JsonObject reply) return result;
    var list = (reply["entries"] ?? reply["state"]?["entries"]) as System.Text.Json.Nodes.JsonArray;
    if (list is null || list.Count == 0) return result;

    using var connection = Open();
    var hidden = Dnd.HiddenCards(connection, SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "");
    if (hidden.Count == 0) return result;
    foreach (var card in list.Where(c => c?["entryId"]?.GetValue<long>() is { } id && hidden.Contains(id)).ToList())
        list.Remove(card);
    return reply;
}

// A hub reply with every combined scout score worked out by the server: over the criteria in
// use, without the ratings left out, and with the asker's own ratings in those criteria.
object? Rescored(string method, object? result, Member me)
{
    using var connection = Open();
    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    return LeftOutRatings.Rescore(connection, franchise, method, result, HubJson, me.DiscordId);
}

IResult GmOnly() =>Results.Json(new { error = "Only the GM can do this." }, statusCode: 403);

// What an elevated scout is told when they ask for something that is not open to them. Never
// with "home" (see /api/rpc), and never saying whether the thing exists.
IResult ElevatedRefused(string? why = null)
    => Results.Json(new { error = why ?? "That is not open to elevated scouts." }, statusCode: 403);

// Whether an elevated scout may change, delete or bring back a Scheduler entry. Anything but a
// tryout, yes: they have the Scheduler as an AGM has it. A tryout is a Tryouts session, so it
// is theirs only as that session is: the Tryouts tab on, and the session of a tier they hold.
// (An old tryout entry with no session behind it has no tier to check, so it is nobody's.)
// An entry that is not there is left for the endpoint to say so.
bool ElevatedMayChange(SqliteConnection connection, Member me, string franchise, long eventId)
{
    if (Schedule.Get(connection, franchise, eventId) is not { } entry) return true;
    if (entry.Kind != "tryout" && entry.TryoutSessionId is null) return true;
    return entry.TryoutSessionId is { } session && Elevated.MayOpen(connection, "tryout")
        && Elevated.HoldsSession(connection, me, franchise, session);
}

// One of the server's own endpoints that is for the GM and AGMs, and for an elevated scout
// while the GM has one of these tabs on for them. Null when the caller may go on; otherwise
// the refusal, which for anyone else says who it is for.
IResult? StaffOrElevated(SqliteConnection connection, Member me, string forWhom, params string[] tabs)
{
    if (Members.IsStaff(me)) return null;
    if (Elevated.Is(me)) return tabs.Any(tab => Elevated.MayOpen(connection, tab)) ? null : ElevatedRefused();
    return Results.Json(new { error = forWhom }, statusCode: 403);
}

// Whether a DND list entry (on the list now, or just taken off) is of a player in a tier this
// elevated scout holds. One that is not there is not theirs either: refused the same way.
bool ElevatedHoldsDnd(SqliteConnection connection, Member me, string franchise, long dndId)
    => Dnd.Get(connection, franchise, dndId) is { } entry && Elevated.HoldsPlayer(connection, me, entry.RscId);

// The DND list's replies: as they are for the GM and AGMs, and for an elevated scout only the
// players of their tiers, with no MMR while it is hidden from them (see ElevatedHub.DndList).
IResult DndReply(SqliteConnection connection, Member me, object reply)
    => Elevated.Is(me) ? Results.Json(ElevatedHub.DndList(connection, me, reply)) : Results.Ok(reply);

// A reply about one longlist card (its scouts' ratings, its "Assign scout" picker), likewise.
IResult CardReply(SqliteConnection connection, Member me, long entryId, object? reply, int statusCode = 200)
    => Elevated.Is(me) ? Results.Json(ElevatedHub.AboutCard(connection, me, entryId, reply), statusCode: statusCode)
        : Results.Json(reply, statusCode: statusCode);

// What the hub's page asks for as it opens (Elevated.ShellMethods), answered for an elevated
// scout. Each reply is built here from named fields, so nothing the hub adds to its own answer
// later reaches them by default.
async Task<IResult> ElevatedShell(Member me, string method, System.Text.Json.JsonElement args)
{
    System.Text.Json.Nodes.JsonNode? Field(object? result, string name)
        => (System.Text.Json.JsonSerializer.SerializeToNode(result, HubJson) as System.Text.Json.Nodes.JsonObject)?[name]?.DeepClone();
    var nothing = System.Text.Json.JsonSerializer.SerializeToElement(new { });

    switch (method)
    {
        // The page's check that the server is there.
        case "ping":
            return HubReply(new { reply = "pong", servedAtUtc = DateTime.UtcNow.ToString("O"), version });

        // Whether a sync is running and when the last ended: never what one said, and
        // nothing about how syncing is set up.
        case "sync.state":
        {
            var state = await hub.Router.InvokeAsync(method, nothing);
            return HubReply(new { running = Field(state, "running"), lastSyncUtc = Field(state, "lastSyncUtc") });
        }

        // The tier their Team Builder opens on is their own, and always one they hold: the
        // hub's is one setting for everybody, which would land them on someone else's tier
        // and let them move everyone else's.
        case "ui.getSelectedTier":
        {
            using var connection = Open();
            return HubReply(new { tierId = Elevated.SelectedTier(connection, me) });
        }
        case "ui.setSelectedTier":
        {
            if (args.ValueKind != System.Text.Json.JsonValueKind.Object || !args.TryGetProperty("tierId", out var asked)
                || asked.ValueKind != System.Text.Json.JsonValueKind.Number || !asked.TryGetInt64(out var tierId))
                return Results.BadRequest(new { error = "Which tier?" });
            using var connection = Open();
            return Elevated.SetSelectedTier(connection, me, tierId)
                ? HubReply(new { ok = true })
                : ElevatedRefused("That tier is not one you have been given.");
        }

        // The Players page asks which season it is. The standings, the franchise's teams and
        // everything else the Season page reads from the same request are not theirs.
        case "season.get":
        {
            var season = await hub.Router.InvokeAsync(method, nothing);
            return HubReply(new { currentSeason = Field(season, "currentSeason") });
        }

        default:
            return ElevatedRefused();
    }
}

// A rating sent for a scouting criterion that has since been removed.
IResult CriteriaChanged() => Results.Json(new { error = new CriteriaChangedException().Message, criteriaChanged = true }, statusCode: 409);

// Who scouts what has changed (a member removed, a role or a tier given or taken away), and
// with it the scouts a longlist card names: the GM's and AGMs' open longlists read again. No
// card is named, since any of them may have changed.
IResult ScoutsChanged(LiveUpdates live, IResult reply)
{
    live.Publish("longlist.changed", new { });
    return reply;
}

// "Assign scout" for one longlist card, for the GM's and AGMs' pages: names and per-card keys,
// never Discord ids. "assigned" is what the card itself shows.
object AssignView(ScoutDash.PickerView p) => new
{
    entryId = p.EntryId, name = p.Name, tier = p.Tier, why = p.Why,
    scouts = p.Scouts.Select(s => new { key = s.Key, name = s.Name, assigned = s.Assigned, byName = s.ByName, at = s.At }),
    stale = p.Stale.Select(s => new { key = s.Key, name = s.Name, why = s.Why }),
    assigned = p.Assigned,
};

// What a scout is sent about a player: who they are and this scout's own entries. Built by
// hand, field by field, so adding something to the player record can never leak it here.
// A tier or an MMR is never among them: the page shows a scout neither. "assigned" says only
// that the GM or an AGM gave them this player (never who, or who else has them); "canRemove"
// that they added the player themselves and have entered nothing, so may take them off.
object ScoutView(ScoutPlayer p) => new
{
    id = p.EntryId, name = p.PlayerName,
    ratings = p.Ratings, note = p.Note ?? "",
    assigned = p.Assigned != 0,
    canRemove = p.Own != 0 && p.Assigned == 0 && p.Worked == 0,
};

object SeasonView(PastSeason s) => new
{
    season = s.Season, gp = s.GamesPlayed, wins = s.Wins, losses = s.Losses,
    winPct = s.WinPct, sbv = s.Sbv, goals = s.GoalsPg, assists = s.AssistsPg, saves = s.SavesPg,
};
IResult NotFound(string message) => Results.Json(new { error = message }, statusCode: 404);

// A DND list entry for the GM's and AGMs' page: names, never Discord ids.
object DndView(DndPlayer p) => new
{
    id = p.Id, rscId = p.RscId, name = p.PlayerName, reason = p.Reason,
    from = p.AddedFrom, fromDetail = p.FromDetail,
    tier = p.Tier, tierRank = p.TierRank, mmr = p.Mmr, contractStatus = p.ContractStatus,
    addedBy = p.CreatedByName, addedAt = p.CreatedAt, editedBy = p.UpdatedByName, editedAt = p.UpdatedAt,
    onLonglist = p.EntryId is not null, scouts = p.ScoutCount,
};

// The address other people reach this server at: the one the GM gave during setup when there
// is one, otherwise whatever address this request came in on.
string PublicBase(HttpContext http, SqliteConnection connection)
{
    return ServerAddress.Read(SettingsRepository.Get(connection, Setup.AddressKey)).Address
        ?? Reached(http);
}

string JoinLink(HttpContext http, SqliteConnection connection, string code)
    => $"{PublicBase(http, connection)}/join/{code}";

// The default port, or the next free one. Another program already on 5080 should cost the GM
// nothing more than a different number in the address.
static int FreePortFrom(int preferred)
{
    for (var port = preferred; port < preferred + 50; port++)
    {
        try
        {
            // Tried on every address, and exclusively: on Windows a port another program holds
            // on all addresses can otherwise still look free on this one.
            using var probe = new TcpListener(IPAddress.Any, port);
            probe.ExclusiveAddressUse = true;
            probe.Start();
            probe.Stop();
            return port;
        }
        catch (SocketException) { /* taken; try the next */ }
    }
    return preferred;
}

internal sealed record AutomaticRequest(bool On);
internal sealed record LocationRequest(string? Location, string? Address = null);
internal sealed record AddressRequest(string? Address);
internal sealed record ReachRequest(string? Reach, string? Address);
internal sealed record SheetsRequest(Dictionary<string, string?>? Links);
internal sealed record FranchiseRequest(string? Name);
internal sealed record ViewAsRequest(string? Role);
internal sealed record InviteRequest(string? Code);
internal sealed record RoleRequest(string? Role);
internal sealed record ElevatedRequest(bool? Enabled, Dictionary<string, bool>? Tabs);
internal sealed record OffSeasonTierRequest(long? TierId, bool? On, string? TeamName);
internal sealed record TierRequest(long TierId, bool On);
internal sealed record RatingRequest(long EntryId, string? Category, long? Value);
internal sealed record NoteRequest(long EntryId, string? Note);
internal sealed record AddPlayerRequest(string? RscId);
internal sealed record ScoutRemoveRequest(long EntryId);
internal sealed record AssignRequest(bool On);
internal sealed record RpcRequest(string? Method, System.Text.Json.JsonElement Params);
internal sealed record RosterNoteRequest(string? RscId, string? Note);
internal sealed record TrackerLinkRequest(string? RscId, string? Url);
internal sealed record NoteLockRequest(string? Key);
internal sealed record TryoutTimeRequest(long SessionId, string? Date, string? Start, string? End);
internal sealed record DndRequest(string? RscId, string? Name, string? Reason);
internal sealed record DndReasonRequest(string? Reason);
internal sealed record LeaveOutRequest(string? Reason);
internal sealed record CriterionRequest(string? Label, string? Short, bool? Fresh);
internal sealed record CriteriaOrderRequest(string[]? Keys);

public partial class Program;
