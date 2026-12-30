using Dapper;
using GMHub.Data.Repositories;
using GMHub.Sync;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>What the sync is doing right now, or how the last one ended.</summary>
public sealed record SyncStatus(
    bool Running, string? Label, double Fraction, string? LastFinishedUtc,
    IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors);

/// <summary>
/// Reads the league's sheets into the server's database. The one place this happens: hubs and
/// browsers never read a sheet themselves, they ask the server.
///
/// It runs the hub's own <see cref="SyncOrchestrator"/> unchanged, so the server and a
/// standalone hub cannot disagree about what a sheet says.
///
/// Only one sync runs at a time. A second request while one is under way joins it rather than
/// starting another — two people pressing Sync at once should see one sync, not two fighting
/// over the same tables.
/// </summary>
public sealed class SyncService(ServerPaths paths, IGoogleAccess google, LiveUpdates live, ILogger<SyncService> logger)
{
    private readonly object _gate = new();
    private Task<object>? _running;
    private bool _queued;   // another sync is to follow the one running (see StartAfresh)
    private string? _label;
    private double _fraction;
    private IReadOnlyList<string> _warnings = [];
    private IReadOnlyList<string> _errors = [];
    private DateTime _trackerFailedAt = DateTime.MinValue;

    public SyncStatus Status()
    {
        using var connection = new SqliteConnection(paths.ConnectionString);
        connection.Open();
        lock (_gate)
        {
            return new SyncStatus(
                _running is { IsCompleted: false }, _label, _fraction,
                SettingsRepository.Get(connection, "last_sync_utc"), _warnings, _errors);
        }
    }

    /// <returns>False when a sync was already running and this request simply joined it.</returns>
    public bool Start(string trigger = "manual")
    {
        lock (_gate)
        {
            if (_running is { IsCompleted: false }) return false;
            _label = "Starting…";
            _fraction = 0;
            _errors = [];
            _warnings = [];
            _running = Task.Run(() => RunAsync(trigger));
            return true;
        }
    }

    /// <summary>
    /// Starts a sync that reads the settings as they are now. Joining one already under way
    /// would not do — it read them when it started — so another is run as soon as it ends.
    /// </summary>
    public void StartAfresh(string trigger)
    {
        lock (_gate)
        {
            if (_running is not { IsCompleted: false } running) { Start(trigger); return; }
            if (_queued) return;
            _queued = true;
            running.ContinueWith(_ =>
            {
                lock (_gate) _queued = false;
                Start(trigger);
            }, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Starts a sync, or joins the one already running, and answers when it has finished with
    /// what the hub's own pages expect to be told about a sync.
    /// </summary>
    public Task<object> RunToEndAsync()
    {
        Start();
        lock (_gate) return _running!;
    }

    private async Task<object> RunAsync(string trigger)
    {
        // Said to every open hub page as it happens, in the same words the desktop app uses,
        // so the hub's own sync bar works unchanged in a browser.
        live.Publish("sync.started", new { trigger });
        object finished;
        try
        {
            var (sheets, folders) = google.Open(paths.GoogleKeyPath);
            var options = BuildOptions();
            var orchestrator = new SyncOrchestrator(sheets, paths.ConnectionString, options, folders);

            // Not Progress<T>: with no UI thread to marshal to it would report on the thread
            // pool, out of order.
            var progress = new ProgressTo(p =>
            {
                // The off season, put back as soon as the pool has been rebuilt from Contracts
                // (the next step starting means it has been), and again once the Tier Maker has
                // said who is playing — rather than leaving the sheet's raw contracts on screen
                // for the rest of the sync. Only once a baseline exists: taking one has to wait
                // until the sync says Contracts was read.
                if (p.Label is "Discord IDs" or "Draft picks" && p.SubTotal == 0 && !options.TierMakerOutdated)
                {
                    // "Draft picks" starting means the Tier Maker's turn is over. If it could not be read,
                    // its last good read is put back here rather than at the end of the sync.
                    bool? tierMaker = p.Label == "Draft picks" ? TierMakerWasRead() : null;
                    try { OffSeason.Apply(paths.ConnectionString, tierMakerOutdated: false, contractsJustRead: false, tierMakerRead: tierMaker); }
                    catch (Exception ex) { logger.LogWarning(ex, "Off season could not be applied mid-sync"); }
                }
                lock (_gate) { _label = p.Label; _fraction = p.Fraction; }
                live.Publish("sync.progress", new { step = p.Step, totalSteps = p.TotalSteps, label = p.Label, fraction = p.Fraction });
            });
            // The league's roster statuses, read only in the off season. Before the hub's sync, so
            // the off season put back mid-sync and the one at the end use the same read: a read
            // taken in between would meet a pool the earlier one had already changed, and could
            // not put back a player that earlier read had taken off their team.
            string? statusProblem = null, capsProblem = null, rollingProblem = null;
            if (!options.TierMakerOutdated)
            {
                // Reported as not yet begun (a fraction of 0): the page never lets its bar go
                // back, so a full bar here would hold at 100% through the whole sync after it.
                progress.Report(new SyncProgress(1, 1, "Reading roster statuses…"));
                statusProblem = await RosterStatus.ReadAsync(sheets, paths.ConnectionString);
                if (statusProblem is not null) logger.LogWarning("{Problem}", statusProblem);
                // Next season's roster caps, put over the Contracts sheet's with the rest of the off season.
                capsProblem = await TierCaps.ReadAsync(sheets, paths.ConnectionString);
                if (capsProblem is not null) logger.LogWarning("{Problem}", capsProblem);
                // The Rolling Tier List: which tier each player is in, for elevated scouts (see
                // RollingTiers). None of it goes into the pool, so the hub's sync is not affected.
                // Read only while the elevated scout role is switched on: it does nothing, and
                // says nothing, for a GM who does not use the role.
                rollingProblem = await RollingTiers.ReadAsync(sheets, paths.ConnectionString);
                if (rollingProblem is not null) logger.LogWarning("{Problem}", rollingProblem);
            }
            var result = await orchestrator.RunAsync(progress, CancellationToken.None);
            var warnings = result.Warnings.ToList();
            if (statusProblem is not null) warnings.Add(statusProblem);
            if (capsProblem is not null) warnings.Add(capsProblem);
            if (rollingProblem is not null) warnings.Add(rollingProblem);
            var tierMakerRead = result.TabsSynced.Contains("Tier Maker");
            if (!options.TierMakerOutdated && !tierMakerRead && TierMakerKeptFrom() is { } keptFrom)
                warnings.Add("Off season: the Tier Maker could not be read this time, so tiers, MMR and keeper rounds are "
                    + $"from its last good read ({keptFrom:yyyy-MM-dd HH:mm} UTC).");
            if (OffSeason.Apply(paths.ConnectionString, options.TierMakerOutdated, result.TabsSynced.Contains("Contracts"), tierMakerRead) is { } offSeasonProblem)
                warnings.Add(offSeasonProblem);
            // Anyone the draft page filed as a pick while the pool briefly showed them signed.
            using (var connection = new SqliteConnection(paths.ConnectionString))
            {
                connection.Open();
                if (SettingsRepository.Get(connection, Setup.FranchiseKey) is { Length: > 0 } own)
                    OffSeason.DropFromPicks(connection, own);
            }
            if (await ReadTrackerSheetAsync(sheets, progress) is { } trackerProblem) warnings.Add(trackerProblem);

            SettingsRepository.SetNow(paths.ConnectionString, "last_sync_utc");
            lock (_gate) { _warnings = warnings; _errors = result.Errors; _label = null; _fraction = 1; }
            finished = new
            {
                trigger, ran = true, skippedBecause = (string?)null,
                tabsSynced = result.TabsSynced, warnings, errors = result.Errors,
                sbvSeason = result.SbvSeason, sbvNote = result.SbvNote, futuresNote = result.FuturesNote,
            };
        }
        catch (Exception ex)
        {
            // A sync failing must never take the server down with it; it is reported to
            // whoever asked and can be run again.
            logger.LogError(ex, "Sync failed");
            lock (_gate) { _errors = [ex.Message]; _label = null; }
            finished = new { trigger, ran = false, error = ex.Message };
        }

        live.Publish("sync.finished", finished);
        live.Changed();
        return finished;
    }

    /// <summary>
    /// Reads RSC's tracker links sheet when it is due — once a day, not every sync. It is not
    /// one of the GM's sheets, so failing to read it never fails the sync.
    /// </summary>
    /// <returns>What went wrong, to show with the sync's other warnings, or null.</returns>
    private async Task<string?> ReadTrackerSheetAsync(ISheetsClient sheets, IProgress<SyncProgress> progress)
    {
        using (var connection = new SqliteConnection(paths.ConnectionString))
        {
            connection.Open();
            if (!TrackerLinks.SheetDue(connection, DateTime.UtcNow)) return null;
        }
        // After a failure, try again in an hour rather than at every sync, and say so once.
        if (DateTime.UtcNow - _trackerFailedAt < TimeSpan.FromHours(1)) return null;

        progress.Report(new SyncProgress(1, 1, "Reading tracker links…", 1, 1));
        try
        {
            var held = await TrackerLinks.ReadSheetAsync(sheets, paths.ConnectionString);
            logger.LogInformation("Read {Count} tracker profiles from RSC's tracker links sheet", held);
            return null;
        }
        catch (Exception ex)
        {
            _trackerFailedAt = DateTime.UtcNow;
            logger.LogWarning(ex, "Could not read RSC's tracker links sheet");
            return $"Tracker links could not be read from RSC's tracker links sheet: {ex.Message}";
        }
    }

    /// <summary>Whether the pool has the Tier Maker on it: the Contracts sheet gives nobody an
    /// effective MMR, so after the pool is rebuilt any there is the Tier Maker's.</summary>
    private bool TierMakerWasRead()
    {
        using var connection = new SqliteConnection(paths.ConnectionString);
        connection.Open();
        return connection.ExecuteScalar<long>("SELECT COUNT(*) FROM player_pool WHERE effective_mmr IS NOT NULL;") > 0;
    }

    private DateTime? TierMakerKeptFrom()
    {
        using var connection = new SqliteConnection(paths.ConnectionString);
        connection.Open();
        return TierMakerKept.ReadAt(connection);
    }

    private sealed class ProgressTo(Action<SyncProgress> report) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value) => report(value);
    }

    /// <summary>
    /// The sheet ids, read from the same settings keys the desktop hub uses. A sheet the GM
    /// left out is passed as empty, which the sync treats as "skip this dataset".
    /// </summary>
    private SyncOptions BuildOptions()
    {
        using var connection = new SqliteConnection(paths.ConnectionString);
        connection.Open();
        string Get(string key) => SettingsRepository.Get(connection, key) ?? "";

        return new SyncOptions(
            ContractsSpreadsheetId: Get("sheet_contracts"),
            TierMakerSpreadsheetId: Get("sheet_tiermaker"),
            // The single-season stats sheet is only a fallback for when no folder is set, and
            // setup always asks for the folder.
            RpvSpreadsheetId: Get("sheet_rpv"),
            DraftBoardSpreadsheetId: Get("sheet_draftboard"),
            // Only the starting point: the sync reads the real season from the sheet titles.
            Season: SettingsRepository.Get(connection, SyncOrchestrator.CurrentSeasonKey) ?? "S27")
        {
            SbvFolderId = Get("sheet_sbv_folder"),
            RpvFolderId = Get("sheet_rpv_folder"),
            ScheduleSpreadsheetId = Get("sheet_schedule"),
            FuturesSpreadsheetId = Get("sheet_futures"),
            MembersSpreadsheetId = Get("sheet_members"),
            // Same default as the hub: the Tier Maker is taken as current only once the GM
            // says the off-season numbers are out.
            TierMakerOutdated = SettingsRepository.Get(connection, "tiermaker_outdated") != "false",
        };
    }
}
