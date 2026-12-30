using System.Text.Json;
using GMHub.App;
using GMHub.App.Bridge;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// The hub's requests as the running server answers them, once it has started: the hub's own
/// handlers with the server's put over them (see <see cref="HubOnServer.Adapt"/>). Held so the
/// full list of names can be checked against <see cref="Elevated"/>'s, which must say of every
/// one whether an elevated scout may ask for it.
/// </summary>
public sealed class HubRouter
{
    public WebMessageRouter? Router { get; set; }
}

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
        => method is "longlist.add" or "longlist.remove" or "tryout.addPlayer" or "tryout.toLonglist"
            // An invite to the next tryout puts the player on the longlist if they are not there.
            // (The invite itself is never sent to a scout.)
            or "tryout.inviteNext";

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

        // Tryouts: a game's lineup set by hand (Edit on a game), one player changed for another,
        // and "Deal again", which hands a round back to the server (see Tryouts.Swap).
        router.On("tryout.swap", args =>
        {
            long Asked(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n
                : throw new InvalidOperationException(Tryouts.LineupMoved);
            using var connection = Open(paths);
            Tryouts.Swap(connection, Asked("sessionId"), Asked("rotation"), Asked("lobby"), Asked("seat"), Asked("with"));
            return Task.FromResult<object?>(new { ok = true });
        });
        router.On("tryout.dealAgain", args =>
        {
            using var connection = Open(paths);
            Tryouts.DealAgain(connection, args.GetProperty("sessionId").GetInt64(), args.GetProperty("rotation").GetInt64());
            return Task.FromResult<object?>(new { ok = true });
        });

        // Tryouts: "Invite to next" on a player's card (see TryoutInvites). The player is marked
        // invited, which puts them at the top of the longlist every session adds people from.
        // Someone who has not played a game with a score here is taken off this session too;
        // someone who has is kept by those games, so their card stays as it is (they are not
        // left out, and nothing is dealt again).
        router.On("tryout.inviteNext", async args =>
        {
            using var connection = Open(paths);
            var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) is { Length: > 0 } own ? own
                : throw new InvalidOperationException("No franchise selected in Settings.");
            var sessionId = args.GetProperty("sessionId").GetInt64();
            var seat = args.GetProperty("seat").GetInt64();
            var who = Dnd.Seat(connection, franchise, sessionId, seat)
                ?? throw new InvalidOperationException("That player is no longer in this tryout.");
            // The card pressed says who it is of. A seat's number is given again once its
            // player has gone, so a card from before that would otherwise invite, and take
            // off, whoever sits there now.
            var cardRsc = args.TryGetProperty("rscId", out var cr) && cr.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cr.GetString())
                ? cr.GetString()!.Trim() : null;
            var cardName = args.TryGetProperty("name", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString()?.Trim() : null;
            if ((cardRsc is not null && cardRsc != who.RscId?.Trim())
                || (cardRsc is null && !string.IsNullOrEmpty(cardName)
                    && !string.Equals(cardName, who.PlayerName.Trim(), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("That player is no longer in this tryout.");

            // Taking the invite back never changes who is in the session.
            if (args.TryGetProperty("invited", out var on) && on.ValueKind == JsonValueKind.False)
            {
                TryoutInvites.Clear(connection, franchise, who.RscId, who.PlayerName);
                return (object?)new { ok = true, invited = false, removed = false, addedToLonglist = false };
            }

            if (Dnd.IsDnd(connection, franchise, who.RscId, who.PlayerName))
                return (object?)new { ok = false, reason = "on the DND list" };

            // The list people are added from is the longlist, so that is where they must be.
            var addedToLonglist = !TryoutInvites.OnLonglist(connection, franchise, who.RscId, who.PlayerName)
                && LonglistRepository.Add(connection, franchise, who.RscId, who.PlayerName);
            var by = HubApi.Caller.Value;
            TryoutInvites.Add(connection, franchise, who.RscId, who.PlayerName, sessionId, by?.Id ?? "", by?.Name);

            var removed = false;
            if (!Tryouts.HasPlayed(connection, sessionId, seat))
            {
                // The hub's own removal, then the server's part of one (as after tryout.removePlayer).
                await router.InvokeAsync("tryout.removePlayer", JsonSerializer.SerializeToElement(new { sessionId, seat }));
                Tryouts.Forget(connection, sessionId, seat);
                Tryouts.Redeal(connection, sessionId);
                removed = true;
            }
            return (object?)new { ok = true, invited = true, removed, addedToLonglist };
        });

        // Taking an invite back from the list itself: the only way for someone whose card went.
        router.On("tryout.uninvite", args =>
        {
            using var connection = Open(paths);
            var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey) ?? "";
            var name = args.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            var rscId = args.TryGetProperty("rscId", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var cleared = (name.Trim().Length > 0 || !string.IsNullOrWhiteSpace(rscId))
                && TryoutInvites.Clear(connection, franchise, rscId, name);
            return Task.FromResult<object?>(new { ok = true, cleared });
        });

        // A rating made in the hub's pages. The hub's own handler knows only its five fixed
        // categories; the criteria are the GM's to choose now (see ScoutCriteria), so the rating
        // is filed here, under the person who made it, and the hub's list is handed back as ever.
        router.On("longlist.setRating", async args =>
        {
            // Read before anything is awaited: it is set around this one call.
            var by = HubApi.Caller.Value ?? throw new InvalidOperationException("Sign in to rate a player.");
            using (var connection = Open(paths))
            {
                ScoutCriteria.SetRating(connection, args.GetProperty("entryId").GetInt64(), by.Id,
                    args.GetProperty("category").GetString() ?? "",
                    args.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null);
            }
            return (object?)new { state = await router.InvokeAsync("longlist.get", default) };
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
