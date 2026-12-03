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
    private string? _label;
    private double _fraction;
    private IReadOnlyList<string> _warnings = [];
    private IReadOnlyList<string> _errors = [];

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
            var orchestrator = new SyncOrchestrator(sheets, paths.ConnectionString, BuildOptions(), folders);

            // Not Progress<T>: with no UI thread to marshal to it would report on the thread
            // pool, out of order.
            var progress = new ProgressTo(p =>
            {
                lock (_gate) { _label = p.Label; _fraction = p.Fraction; }
                live.Publish("sync.progress", new { step = p.Step, totalSteps = p.TotalSteps, label = p.Label, fraction = p.Fraction });
            });
            var result = await orchestrator.RunAsync(progress, CancellationToken.None);

            SettingsRepository.SetNow(paths.ConnectionString, "last_sync_utc");
            lock (_gate) { _warnings = result.Warnings; _errors = result.Errors; _label = null; _fraction = 1; }
            finished = new
            {
                trigger, ran = true, skippedBecause = (string?)null,
                tabsSynced = result.TabsSynced, warnings = result.Warnings, errors = result.Errors,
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
