using System.Net;
using System.Net.Sockets;
using System.Reflection;
using GMHub.Data.Repositories;
using GMHub.Server;
using GMHub.Sync.Mappers;
using Microsoft.Data.Sqlite;

const string SessionCookie = "gmhub_session";
const int DefaultPort = 5080;

// How finished this is, said out loud on the page and at start-up. Change it here when the
// label on the releases changes.
const string Stage = "pre-alpha";

var paths = ServerPaths.FromEnvironment();
var backup = ServerDb.Upgrade(paths);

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
var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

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

app.UseDefaultFiles();
app.UseStaticFiles();

// ---- status, for hubs and health checks ----

app.MapGet("/api/status", () =>
{
    using var connection = Open();
    return Results.Ok(new { product = "GM Hub Server", version, stage = Stage, setupComplete = Setup.IsComplete(connection, paths) });
});

app.MapGet("/api/me", (HttpContext http) =>
{
    using var connection = Open();
    var me = Caller(http, connection);
    return me is null ? Results.Unauthorized() : Results.Ok(new { name = me.DisplayName, role = me.Role, status = me.Status });
});

// ---- signing in ----

app.MapGet("/auth/discord/start", (HttpContext http, PendingLogins pending) =>
{
    var redirect = RedirectUri(http);
    var (state, challenge) = pending.Begin(redirect);
    return Results.Redirect(Discord.AuthorizeUrl(redirect, state, challenge));
});

app.MapGet("/auth/discord/callback", async (HttpContext http, PendingLogins pending, IDiscord discord, CancellationToken ct) =>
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
    if (member is null)
        return Page("This server already has an owner, and this Discord account isn't on its team. Ask the GM for a scout link.");

    Members.Rename(connection, user.Id, user.Name);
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
        me = me is null ? null : new { name = me.DisplayName, role = me.Role },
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

    SettingsRepository.Set(connection, Setup.LocationKey, body.Location);
    return Results.Ok(new { step = Setup.Step(connection, paths) });
});

app.MapPost("/api/setup/reach", (HttpContext http, ReachRequest body) =>
{
    using var connection = Open();
    if (!MayConfigure(http, connection)) return Results.Json(new { error = "Only the owner can change this." }, statusCode: 403);
    if (body.Reach is not (Setup.Tunnel or Setup.PortForward)) return Results.BadRequest(new { error = "Choose a tunnel or port forwarding." });

    SettingsRepository.Set(connection, Setup.ReachKey, body.Reach);
    SettingsRepository.Set(connection, Setup.AddressKey, (body.Address ?? "").Trim());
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
        : $"{http.Request.Scheme}://{http.Request.Host}/auth/discord/callback";

string? GoogleAccount()
{
    if (!File.Exists(paths.GoogleKeyPath)) return null;
    return GoogleKey.Inspect(File.ReadAllBytes(paths.GoogleKeyPath)).ClientEmail;
}

IResult Page(string message) => Results.Content(
    "<!doctype html><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
    + "<title>GM Hub Server</title><body style=\"font-family:Arial,sans-serif;background:#0d1013;color:#e7ebee;padding:40px;line-height:1.5\">"
    + $"<p>{WebUtility.HtmlEncode(message)}</p><p><a style=\"color:#bcd0f5\" href=\"/\">Back to GM Hub Server</a></p></body>",
    "text/html; charset=utf-8");

// The default port, or the next free one. Another program already on 5080 should cost the GM
// nothing more than a different number in the address.
static int FreePortFrom(int preferred)
{
    for (var port = preferred; port < preferred + 50; port++)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            return port;
        }
        catch (SocketException) { /* taken; try the next */ }
    }
    return preferred;
}

internal sealed record LocationRequest(string? Location);
internal sealed record ReachRequest(string? Reach, string? Address);
internal sealed record SheetsRequest(Dictionary<string, string?>? Links);
internal sealed record FranchiseRequest(string? Name);

public partial class Program;
