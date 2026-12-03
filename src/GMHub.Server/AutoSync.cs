using GMHub.App;
using GMHub.Sync;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// Keeps the server's copy of the league up to date without anyone pressing Sync: once
/// shortly after the server starts, then every ten minutes — the same rhythm the desktop hub
/// keeps for itself.
///
/// It is on unless the GM turns it off in the hub's Settings. It does nothing until setup is
/// finished, because before that there is no key and no sheets to read.
/// </summary>
public sealed class AutoSync(ServerPaths paths, SyncService sync, ILogger<AutoSync> logger) : BackgroundService
{
    /// <summary>Long enough after start-up that a server restarted twice in a row does not
    /// read every sheet twice.</summary>
    private static readonly TimeSpan FirstRunAfter = TimeSpan.FromSeconds(45);

    public static TimeSpan Interval => SyncScheduler.DefaultInterval;

    /// <summary>Whether a sync should start on its own right now.</summary>
    public static bool Wanted(SqliteConnection connection, ServerPaths paths)
        => Setup.IsComplete(connection, paths) && AppConfig.AutoSyncEnabled(connection);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            await Task.Delay(FirstRunAfter, stopping);
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    bool wanted;
                    using (var connection = new SqliteConnection(paths.ConnectionString))
                    {
                        connection.Open();
                        wanted = Wanted(connection, paths);
                    }
                    // Started, not awaited: a sync someone pressed in the meantime is simply joined.
                    if (wanted) sync.Start("automatic");
                }
                catch (Exception ex)
                {
                    // One bad tick must not end automatic syncing for good.
                    logger.LogError(ex, "Automatic sync could not start");
                }
                await Task.Delay(Interval, stopping);
            }
        }
        catch (OperationCanceledException) { /* the server is stopping */ }
    }
}
