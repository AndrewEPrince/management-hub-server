using System.Text.Json;
using GMHub.App;
using GMHub.App.Bridge;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// The desktop hub's own requests, answered by the server.
///
/// The GM's and AGMs' web pages are the hub's pages, unchanged, asking for the same things by
/// the same names ("roster.get", "longlist.setRating", …) and answered by the same code the
/// desktop app runs — <see cref="HubApi"/>, from the hub's repository. That is what keeps the
/// browser version the same as the client: there is one set of screens and one set of
/// answers, not a copy of either.
///
/// This class is the short list of differences: what the server answers its own way, what
/// only the GM may ask, and what makes no sense outside a desktop app.
/// </summary>
public static class HubOnServer
{
    /// <summary>Changes to the server's own configuration. An AGM uses the hub; the GM runs it.</summary>
    public static readonly IReadOnlySet<string> GmOnly = new HashSet<string>
    {
        "settings.setFranchise", "settings.setSheet", "settings.setTierMakerOutdated", "sync.setAutomatic",
        "updates.apply",
    };

    /// <summary>Things a desktop app does to the computer it is on. In a browser these are
    /// either handled by the page itself or have no meaning.</summary>
    public static readonly IReadOnlySet<string> DesktopOnly = new HashSet<string>
    {
        "settings.pickCredential", "auth.login", "shell.openDiscordUser",
    };

    /// <summary>Whether a request changes something a scout's page shows, so that open pages
    /// should be told to look again.</summary>
    public static bool ChangesWhatScoutsSee(string method)
        => method is "longlist.add" or "longlist.remove" or "tryout.addPlayer" or "tryout.toLonglist";

    public static void Adapt(WebMessageRouter router, SyncService sync, ServerPaths paths, ServerUpdater updater)
    {
        // One sync for the whole team, run by the server. Pressing Sync in two browsers joins
        // the same run.
        router.On("sync.run", async _ =>
        {
            using (var connection = Open(paths))
            {
                if (!Setup.IsComplete(connection, paths)) throw new InvalidOperationException("Finish setting the server up first.");
            }
            return await sync.RunToEndAsync();
        });

        router.On("sync.state", _ =>
        {
            var status = sync.Status();
            return Task.FromResult<object?>(new
            {
                running = status.Running,
                automatic = AutoOn(paths),
                intervalMinutes = (int)AutoSync.Interval.TotalMinutes,
                lastSyncUtc = status.LastFinishedUtc,
            });
        });

        // Tryouts: leaving a player out for now, or always putting them in (see Tryouts). The
        // games still to come are dealt again either way.
        router.On("tryout.setLeftOut", args =>
        {
            using var connection = Open(paths);
            Tryouts.SetLeftOut(connection, args.GetProperty("sessionId").GetInt64(), args.GetProperty("seat").GetInt64(),
                args.TryGetProperty("leftOut", out var on) && on.ValueKind == JsonValueKind.True);
            return Task.FromResult<object?>(new { ok = true });
        });
        router.On("tryout.setAlwaysIn", args =>
        {
            using var connection = Open(paths);
            Tryouts.SetAlwaysIn(connection, args.GetProperty("sessionId").GetInt64(), args.GetProperty("seat").GetInt64(),
                args.TryGetProperty("alwaysIn", out var on) && on.ValueKind == JsonValueKind.True);
            return Task.FromResult<object?>(new { ok = true });
        });

        // Taking a player off a shortlist without tripping over the ranks (see Shortlists).
        router.On("shortlist.remove", args =>
        {
            using var connection = Open(paths);
            Shortlists.Remove(connection, args.GetProperty("entryId").GetInt64());
            return Task.FromResult<object?>(new { ok = true });
        });

        // A team's season on the Season screen: the season asked for, even in the off season
        // (see SeasonSchedule).
        router.On("season.schedule", args =>
        {
            using var connection = Open(paths);
            var now = args.TryGetProperty("now", out var n) && n.ValueKind == JsonValueKind.True;
            return Task.FromResult<object?>(SeasonSchedule.For(connection,
                args.GetProperty("season").GetString() ?? "",
                args.GetProperty("tier").GetString() ?? "",
                args.GetProperty("team").GetString() ?? "",
                now));
        });

        // The hub's own update notice, pointed at the SERVER's releases: what is running here
        // is the server, and updating it updates the pages everyone is looking at. Only the GM
        // is shown it (see the request handler), and a copy run from source is never offered
        // an install it could not make.
        router.On("updates.check", async _ =>
        {
            if (ServerUpdater.WhyNotHere() is not null) return NoUpdate();
            var check = await updater.CheckAsync();
            return new
            {
                available = check.Available, latest = check.Latest, current = check.Current,
                url = check.Url, notes = check.Notes, problem = check.Problem,
                downloadUrl = check.DownloadUrl, assetName = check.AssetName, repo = GitHubReleases.Repo,
            };
        });

        // One click in the GM's browser: install it, answer, then restart into it.
        router.On("updates.apply", async _ =>
        {
            var applied = await updater.ApplyAsync();
            if (applied.Ok) updater.RestartSoon(applied.Version ?? "");
            return new { ok = applied.Ok, problem = applied.Problem, version = applied.Version };
        });
    }

    /// <summary>The answer to "is there an update?" for anyone who is not to be offered one.</summary>
    public static object NoUpdate() => new
    {
        available = false, latest = (string?)null, current = ServerUpdater.CurrentVersion,
        url = (string?)null, notes = (string?)null, problem = (string?)null,
        downloadUrl = (string?)null, assetName = (string?)null, repo = "",
    };

    /// <summary>On unless the GM has turned it off.</summary>
    private static bool AutoOn(ServerPaths paths)
    {
        using var connection = Open(paths);
        return AppConfig.AutoSyncEnabled(connection);
    }

    private static SqliteConnection Open(ServerPaths paths)
    {
        var connection = new SqliteConnection(paths.ConnectionString);
        connection.Open();
        return connection;
    }
}
