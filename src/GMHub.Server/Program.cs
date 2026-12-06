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
const string Stage = "pre-alpha";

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
// GitHub, or a folder of releases on this computer for the release checks (see LocalReleaseFeed).
if (LocalReleaseFeed.Folder is { } feedFolder) builder.Services.AddSingleton<IReleaseFeed>(new LocalReleaseFeed(feedFolder));
else builder.Services.AddSingleton<IReleaseFeed, GitHubReleases>();
builder.Services.AddSingleton<ServerUpdater>();
builder.Services.AddHostedService<AutoUpdate>();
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
var prefKeys = new HashSet<string> { "players-columns", "player-profile" };   // the preferences a page may keep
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

        // The hub's page, with the versioned address written into it.
        if (path.Equals("/hub/", StringComparison.OrdinalIgnoreCase) || path.Equals("/hub/index.html", StringComparison.OrdinalIgnoreCase))
        {
            var page = await File.ReadAllTextAsync(Path.Combine(hubPages, "index.html"));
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
                + " are left out, as they are not playing next season. Check it after the season ends and before tier lock,"
                + " while the Contracts sheet still shows the season just played, and uncheck it once the draft is done."
                + " Left unchecked, everything stays with the Contracts sheet");
            await context.Response.WriteAsync(page);
            return;
        }

        // The two scripts that are the server's own, served in among the hub's: the bridge in
        // place of the desktop one, and the Current Rosters screen the browser version adds.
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
            : null;
        if (own is not null)
        {
            context.Response.ContentType = "text/javascript; charset=utf-8";
            await context.Response.SendFileAsync(Path.Combine(app.Environment.WebRootPath, own));
            return;
        }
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
    var staff = Caller(http, connection) is { IsActive: true, Role: Members.Gm or Members.Agm };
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

    return Results.Ok(new
    {
        name = me.DisplayName, role = me.Role, status = me.Status,
        viewingAs = me.IsViewingAs ? me.Role : null,
        canViewAs = me.IsRealOwner,
        franchise = me.IsActive ? SettingsRepository.Get(connection, Setup.FranchiseKey) : null,
        canScout,
    });
});

// "View as": the GM looks at the server as an AGM or a scout would. Checked against who the
// caller really is — it is the one request that has to see past the role being looked at,
// or the GM could never switch back.
app.MapPost("/api/view-as", (HttpContext http, ViewAsRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsRealOwner != true)
        return Results.Json(new { error = "Only the GM can do this." }, statusCode: 403);
    if (body.Role is not (null or "" or Members.Agm or Members.Scout))
        return Results.BadRequest(new { error = "Choose AGM or scout." });

    Members.SetViewAs(connection, http.Request.Cookies[SessionCookie], body.Role);
    return Results.Ok(new { viewingAs = string.IsNullOrEmpty(body.Role) ? null : body.Role });
});

// Any change to the team is announced to every open page as soon as it has been made.
app.Use(async (context, next) =>
{
    await next();
    var path = context.Request.Path;
    if (HttpMethods.IsPost(context.Request.Method) && (path.StartsWithSegments("/api/team") || path.StartsWithSegments("/api/scout/add"))
        && context.Response.StatusCode == StatusCodes.Status200OK)
        context.RequestServices.GetRequiredService<LiveUpdates>().Changed();
});

// The connection a page keeps open to be told of changes. It says only that something
// changed, never what; the page then asks for its own view as usual.
app.MapGet("/api/events", async (HttpContext http, LiveUpdates live, CancellationToken ct) =>
{
    bool staff;
    using (var connection = Open())
    {
        if (Caller(http, connection) is not { } me) { http.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
        staff = me.IsActive && me.Role != Members.Scout;
    }

    http.Response.Headers.ContentType = "text/event-stream";
    http.Response.Headers.CacheControl = "no-cache";
    http.Response.Headers["X-Accel-Buffering"] = "no";   // a proxy in front must not hold these back

    var (id, lines) = live.Listen(staff);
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
app.MapGet("/join/{code}", (string code) =>
{
    using var connection = Open();
    if (!Team.InviteIsGood(connection, code))
        return Page("This scout link has already been used or has run out. Ask the GM for a new one.");

    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "this franchise";
    return Page(
        $"You have been invited to scout for {franchise}. Log in with Discord to ask to join. The GM then accepts you.",
        ($"/auth/discord/start?invite={Uri.EscapeDataString(code)}", "Log in with Discord"));
});

app.MapGet("/api/team", (HttpContext http, SyncService sync) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    if (me is not { IsActive: true } || me.Role == Members.Scout)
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
app.MapPost("/api/team/members/{id}/remove", (HttpContext http, string id) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return Team.Remove(connection, id) ? Results.Ok(new { ok = true }) : NotFound("That person is not on the team.");
});

app.MapPost("/api/team/members/{id}/role", (HttpContext http, string id, RoleRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return GmOnly();
    return Team.SetRole(connection, id, body.Role ?? "")
        ? Results.Ok(new { ok = true })
        : Results.BadRequest(new { error = "A member can be made an AGM or a scout." });
});

// The GM and AGMs both decide which tiers a scout covers.
app.MapPost("/api/team/members/{id}/tiers", (HttpContext http, string id, TierRequest body) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    if (me is not { IsActive: true } || me.Role == Members.Scout)
        return Results.Json(new { error = "Only the GM and AGMs can assign tiers." }, statusCode: 403);

    var target = Members.Find(connection, id);
    if (target is not { IsActive: true } || target.Role == Members.Gm) return NotFound("That person is not a scout on this team.");

    return Team.SetTier(connection, id, body.TierId, body.On)
        ? Results.Ok(new { tiers = Team.TiersFor(connection, id).Select(t => t.Id) })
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
    return Results.Redirect(Discord.AuthorizeUrl(redirect, state, challenge));
});

app.MapGet("/auth/discord/callback", async (HttpContext http, PendingLogins pending, IDiscord discord, LiveUpdates live, CancellationToken ct) =>
{
    var query = http.Request.Query;
    // Looked up before anything else: a reply whose state this server did not issue is not
    // part of any login it started, whatever else it carries.
    var started = pending.Complete(query["state"]);
    if (started is null) return Page("That login link has expired or was already used. Go back and try again.");
    if (query.ContainsKey("error")) return Page("Login was cancelled.");
    if (string.IsNullOrEmpty(query["code"])) return Page("Discord did not send a login back. Go back and try again.");

    var user = await discord.RedeemAsync(query["code"]!, started.Value.RedirectUri, started.Value.Verifier, ct);
    if (user is null) return Page("Discord refused the login. Go back and try again.");

    using var connection = Open();
    // No setup code: on a server with no owner, the first person to finish signing in is it.
    Members.TryClaimOwnership(connection, user.Id, user.Name);

    var member = Members.Find(connection, user.Id);
    if (member is null && started.Value.Invite is { Length: > 0 } invite)
    {
        // Someone new, arriving by a scout link. The link is spent here and they wait for
        // the GM. Someone already on the team who opens a link leaves it unused.
        if (!Team.Join(connection, invite, user.Id, user.Name))
            return Page("This scout link has already been used or has run out. Ask the GM for a new one.");
        member = Members.Find(connection, user.Id);
        live.Changed();   // the GM sees them appear under Invite confirmations at once
    }
    if (member is null)
        return Page("This server already has an owner, and this Discord account isn't on its team. Ask the GM for a scout link.");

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
                set = !string.IsNullOrWhiteSpace(SettingsRepository.Get(connection, s.Key)),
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

app.MapPost("/api/setup/franchise", (HttpContext http, FranchiseRequest body, SyncService sync) =>
{
    using var connection = Open();
    if (Caller(http, connection)?.IsOwner != true) return Results.Json(new { error = "Only the owner can do this." }, statusCode: 403);
    var name = (body.Name ?? "").Trim();
    if (name.Length == 0) return Results.BadRequest(new { error = "Pick a franchise." });

    SettingsRepository.Set(connection, Setup.FranchiseKey, name);
    // The first sync starts as soon as the last answer is in, so the GM is not left on a
    // finished wizard with an empty server.
    sync.Start();
    return Results.Ok(new { step = Setup.Step(connection, paths) });
});

// ---- syncing ----

app.MapGet("/api/sync/status", (HttpContext http, SyncService sync) =>
{
    using var connection = Open();
    return Caller(http, connection) is { IsActive: true } ? Results.Ok(sync.Status()) : Results.Unauthorized();
});

app.MapPost("/api/sync/run", (HttpContext http, SyncService sync) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    if (me is not { IsActive: true } || me.Role == Members.Scout)
        return Results.Json(new { error = "Only the GM and AGMs can sync." }, statusCode: 403);
    if (!Setup.IsComplete(connection, paths)) return Results.BadRequest(new { error = "Finish setting up first." });

    return Results.Ok(new { started = sync.Start(), status = sync.Status() });
});

// ---- scouting ----
//
// Open to every member who has been accepted. What each of them reaches is decided inside
// Scouting, by tier: nothing here hands a scout a player outside the tiers they were given.

app.MapGet("/api/scout", (HttpContext http) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();

    return Results.Ok(new
    {
        franchise = SettingsRepository.Get(connection, Setup.FranchiseKey),
        canScout = Scouting.TiersOf(connection, me).Count > 0,
        players = Scouting.Players(connection, me).Select(ScoutView),
    });
});

app.MapPost("/api/scout/rating", (HttpContext http, RatingRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (LonglistRepository.Categories.All(c => c.Key != body.Category))
        return Results.BadRequest(new { error = "That is not a rating category." });
    if (body.Value is < LonglistRepository.MinRating or > LonglistRepository.MaxRating)
        return Results.BadRequest(new { error = "A rating is 1 to 10." });

    return Scouting.Rate(connection, me, body.EntryId, body.Category!, body.Value)
        ? Results.Ok(ScoutView(Scouting.Player(connection, me, body.EntryId)!))
        : NotFound("That player is not on your list.");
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

app.MapPost("/api/scout/add", (HttpContext http, AddPlayerRequest body) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();

    return Scouting.Add(connection, me, body.RscId ?? "") switch
    {
        Scouting.AddResult.Added => Results.Ok(new { added = true }),
        Scouting.AddResult.AlreadyListed => Results.Ok(new { added = false }),
        _ => Results.Json(new { error = "That player is not one you can add." }, statusCode: 403),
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

app.MapPost("/api/rpc", async (HttpContext http, RpcRequest body, LiveUpdates live, NoteLocks locks, SyncService sync) =>
{
    Member? me;
    using (var connection = Open()) me = Caller(http, connection);

    if (me is not { IsActive: true }) return Results.Unauthorized();
    // A scout has the scouting page and nothing else. The hub holds everything the GM has
    // decided, so none of it is open to them — whatever they ask for by name.
    if (me.Role == Members.Scout)
        return Results.Json(new { error = "The hub is for the GM and AGMs.", home = true }, statusCode: 403);

    var method = body.Method ?? "";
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

    // A sheet is given as its Google link, the way it is during setup. The hub's own code
    // stores the id inside the link, so that is what is handed on to it.
    var args = body.Params;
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

    HubApi.Caller.Value = (me.DiscordId, me.DisplayName);
    try
    {
        var result = await hub.Router.InvokeAsync(method, args);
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
        // Everyone else with that team open sees the new note without reloading.
        if (sharedNote is not null)
            live.Publish("note.saved", new { key = sharedNote, note = args.TryGetProperty("notes", out var written) ? written.GetString() ?? "" : "", by = me.DiscordId });
        return HubReply(result);
    }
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
    if (me.Role == Members.Scout) return Results.Json(new { error = "Roster notes are for the GM and AGMs." }, statusCode: 403);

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
    if (me.Role == Members.Scout) return Results.Json(new { error = "Contracts are for the GM and AGMs." }, statusCode: 403);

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
    if (me.Role == Members.Scout) return Results.Json(new { error = "Contracts are for the GM and AGMs." }, statusCode: 403);

    var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
    return Results.Ok(new { countedDown = OffSeason.CountedDown(connection), contracts = RosterContracts.Of(connection, franchise) });
});

app.MapPost("/api/roster/note", (HttpContext http, RosterNoteRequest body, LiveUpdates live, NoteLocks locks) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (me.Role == Members.Scout) return Results.Json(new { error = "Roster notes are for the GM and AGMs." }, statusCode: 403);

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
    if (me.Role == Members.Scout) return Results.Json(new { error = "Tracker links are for the GM and AGMs." }, statusCode: 403);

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
    if (me.Role == Members.Scout) return Results.Json(new { error = "Tracker links are for the GM and AGMs." }, statusCode: 403);

    var rscId = (body.RscId ?? "").Trim();
    if (rscId.Length == 0) return Results.BadRequest(new { error = "Which player is the link for?" });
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
    if (me.Role == Members.Scout) return Results.Json(new { error = "Shared notes are for the GM and AGMs." }, statusCode: 403);
    return Results.Ok(new { me = me.DiscordId, locks = locks.All().ToDictionary(h => h.Key, h => new { id = h.Value.Id, name = h.Value.Name }) });
});

app.MapPost("/api/note-locks/hold", (HttpContext http, NoteLockRequest body, NoteLocks locks) =>
{
    using var connection = Open();
    if (Caller(http, connection) is not { IsActive: true } me) return Results.Unauthorized();
    if (me.Role == Members.Scout) return Results.Json(new { error = "Shared notes are for the GM and AGMs." }, statusCode: 403);
    if (!NoteLocks.IsKey(body.Key)) return Results.BadRequest(new { error = "That is not a note." });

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
// the server's front page.
IResult Page(string message, (string Href, string Label)? action = null) => Results.Content(
    "<!doctype html><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
    + "<title>GM Hub Server</title><body style=\"font-family:Arial,sans-serif;background:#0d1013;color:#e7ebee;padding:40px;line-height:1.5;max-width:520px\">"
    + $"<p>{WebUtility.HtmlEncode(message)}</p>"
    + (action is { } go
        ? $"<p><a style=\"display:inline-block;color:#fff;background:#5865f2;padding:9px 18px;border-radius:4px;text-decoration:none\" href=\"{WebUtility.HtmlEncode(go.Href)}\">{WebUtility.HtmlEncode(go.Label)}</a></p>"
        : "<p><a style=\"color:#bcd0f5\" href=\"/\">Back to GM Hub Server</a></p>")
    + "</body>",
    "text/html; charset=utf-8");

// A reply to one of the hub's requests, written the way the desktop app writes them so the// pages read the same field names in both.IResult HubReply(object? result) => Results.Text(    System.Text.Json.JsonSerializer.Serialize(new { result }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }),    "application/json");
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

IResult GmOnly() =>Results.Json(new { error = "Only the GM can do this." }, statusCode: 403);

// What a scout is sent about a player: who they are and this scout's own entries. Built by
// hand, field by field, so adding something to the player record can never leak it here.
// A tier or an MMR is never among them: the page shows a scout neither.
object ScoutView(ScoutPlayer p) => new
{
    id = p.EntryId, name = p.PlayerName,
    ratings = p.Ratings, note = p.Note ?? "",
};

object SeasonView(PastSeason s) => new
{
    season = s.Season, gp = s.GamesPlayed, wins = s.Wins, losses = s.Losses,
    winPct = s.WinPct, sbv = s.Sbv, goals = s.GoalsPg, assists = s.AssistsPg, saves = s.SavesPg,
};
IResult NotFound(string message) => Results.Json(new { error = message }, statusCode: 404);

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
internal sealed record TierRequest(long TierId, bool On);
internal sealed record RatingRequest(long EntryId, string? Category, long? Value);
internal sealed record NoteRequest(long EntryId, string? Note);
internal sealed record AddPlayerRequest(string? RscId);
internal sealed record RpcRequest(string? Method, System.Text.Json.JsonElement Params);
internal sealed record RosterNoteRequest(string? RscId, string? Note);
internal sealed record TrackerLinkRequest(string? RscId, string? Url);
internal sealed record NoteLockRequest(string? Key);

public partial class Program;
