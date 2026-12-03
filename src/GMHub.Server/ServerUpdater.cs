using System.Diagnostics;
using GMHub.Data.Repositories;
using GMHub.Sync;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>Where the server learns that a newer release exists. A seam, so tests never ask GitHub.</summary>
public interface IReleaseFeed
{
    Task<UpdateCheck> LatestAsync(string currentVersion, CancellationToken ct = default);
}

/// <summary>The server's own releases on GitHub.</summary>
public sealed class GitHubReleases : IReleaseFeed
{
    /// <summary>
    /// The check reads this repository's "latest release", which GitHub only answers for a
    /// PUBLIC repository and which skips anything flagged as a prerelease. So a release meant
    /// to reach running servers is published unflagged, with its stage in the title only.
    /// </summary>
    public const string Repo = "AndrewEPrince/management-hub-server";

    public Task<UpdateCheck> LatestAsync(string currentVersion, CancellationToken ct = default)
        => UpdateChecker.CheckAsync(Repo, currentVersion, ct);
}

public sealed record UpdateApplied(bool Ok, string? Problem, string? Version);

/// <summary>
/// Finds, downloads and installs a newer release of the server, then restarts into it.
///
/// The same rules as the desktop hub's updater, because it is the same code underneath
/// (<see cref="PackageInstaller"/>): the new files are laid over the folder the server runs
/// from and nothing else there is touched, and a download is refused unless its executable is
/// signed by the certificate named here. The franchise's database and Google key are not in
/// that folder at all — they live in the data folder — so an update cannot reach them.
/// </summary>
public sealed class ServerUpdater(
    IReleaseFeed releases, SyncService sync, LiveUpdates live, ServerPaths paths,
    IHostApplicationLifetime lifetime, ILogger<ServerUpdater> logger)
{
    /// <summary>
    /// The certificate every genuine release is signed with (tools\new-signing-cert.ps1). This
    /// check is what makes "download a program and run it" defensible: without it, anything
    /// able to answer the download address could hand a server its replacement.
    /// </summary>
    public const string ExpectedThumbprint = "908CF69268435A6A26CBF97B6FD4F4A7B3A06847";

    public const string ExeName = "GMHub.Server.exe";

    /// <summary>"0" when the GM has turned automatic installing off. On otherwise.</summary>
    public const string AutoInstallKey = "server_auto_update";

    /// <summary>Given to the new build on its command line, followed by this one's process
    /// number, so that it waits for this one to let go of the port before taking it.</summary>
    public const string AfterUpdateFlag = "--after-update";

    private static readonly TimeSpan CheckKeptFor = TimeSpan.FromMinutes(30);

    private static string InstallFolder => AppContext.BaseDirectory;
    private static string RunningExe => Path.Combine(InstallFolder, ExeName);

    public static string CurrentVersion
        => typeof(ServerUpdater).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly SemaphoreSlim _installing = new(1, 1);
    private readonly object _lock = new();
    private UpdateCheck? _last;
    private DateTime _lastAt;

    /// <summary>
    /// Why this copy cannot update itself, or null when it can. A copy run from source has its
    /// program files beside it as separate libraries; laying a release over a build folder
    /// would leave a mixture of the two.
    /// </summary>
    public static string? WhyNotHere()
        => !OperatingSystem.IsWindows() ? "This server can only update itself on Windows."
            : !File.Exists(RunningExe) || File.Exists(Path.Combine(InstallFolder, "GMHub.Server.dll"))
                ? "This copy is run from source, so it is updated from source."
                : null;

    public static bool AutoInstallOn(SqliteConnection connection)
        => SettingsRepository.Get(connection, AutoInstallKey) != "0";

    /// <summary>
    /// The latest release, as GitHub describes it. Kept for half an hour: every staff page
    /// asks when it opens, and GitHub allows an address only so many questions an hour.
    /// </summary>
    public async Task<UpdateCheck> CheckAsync(bool fresh = false, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!fresh && _last is not null && DateTime.UtcNow - _lastAt < CheckKeptFor) return _last;
        }
        var check = await releases.LatestAsync(CurrentVersion, ct);
        lock (_lock) { _last = check; _lastAt = DateTime.UtcNow; }
        return check;
    }

    /// <summary>Downloads the latest release and installs it over this one. The server keeps
    /// running the old build until <see cref="RestartSoon"/>.</summary>
    public async Task<UpdateApplied> ApplyAsync(CancellationToken ct = default)
    {
        if (WhyNotHere() is { } why) return new UpdateApplied(false, why, null);
        if (!await _installing.WaitAsync(0, ct)) return new UpdateApplied(false, "An update is already being installed.", null);

        var work = Path.Combine(Path.GetTempPath(), $"gmhub-server-update-{Guid.NewGuid():N}");
        try
        {
            var check = await CheckAsync(fresh: true, ct);
            if (!check.Available || check.DownloadUrl is null)
                return new UpdateApplied(false, check.Problem ?? "There is no newer release to install.", null);
            // A sync is writing to the database; stopping halfway through one is avoidable.
            if (sync.Status().Running)
                return new UpdateApplied(false, "A sync is running. Try again when it has finished.", null);

            var zipPath = Path.Combine(work, "release.zip");
            var unpacked = Path.Combine(work, "unpacked");
            Directory.CreateDirectory(work);

            Say("downloading…");
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            using (var response = await http.GetAsync(check.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!response.IsSuccessStatusCode)
                    return new UpdateApplied(false, $"Download failed ({(int)response.StatusCode}).", null);
                await using var file = File.Create(zipPath);
                await response.Content.CopyToAsync(file, ct);
            }

            Say("unpacking…");
            PackageInstaller.Unpack(zipPath, unpacked);
            var payload = PackageInstaller.PayloadRoot(unpacked);
            var newExe = Path.Combine(payload, ExeName);
            if (!File.Exists(newExe)) return new UpdateApplied(false, $"That package has no {ExeName} in it.", null);

            Say("checking signature…");
            var notOurs = OperatingSystem.IsWindows()
                ? PackageInstaller.VerifyPublisher(newExe, ExpectedThumbprint)
                : "This server can only update itself on Windows.";
            if (notOurs is not null) return new UpdateApplied(false, notOurs, null);

            Say("installing…");
            if (PackageInstaller.Overlay(payload, InstallFolder, RunningExe) is { } problem)
                return new UpdateApplied(false, problem, null);

            logger.LogInformation("Installed v{Version}; restarting into it", check.Latest);
            return new UpdateApplied(true, null, check.Latest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The update could not be installed");
            return new UpdateApplied(false, ex.Message, null);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* untidy, not broken */ }
            _installing.Release();
        }
    }

    /// <summary>
    /// Starts the newly installed build and stops this one, a moment from now — long enough
    /// for the reply that said "installed" to reach the browser that asked.
    /// </summary>
    public void RestartSoon(string version)
    {
        // Every open staff page waits for the server to come back, then reloads itself.
        live.Publish("server.restarting", new { version });
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            try
            {
                // The same command line it was started with, so it comes back the same way.
                var args = Environment.GetCommandLineArgs().Skip(1).ToList();
                var at = args.IndexOf(AfterUpdateFlag);
                if (at >= 0) args.RemoveRange(at, Math.Min(2, args.Count - at));
                args.AddRange([AfterUpdateFlag, Environment.ProcessId.ToString()]);

                var start = new ProcessStartInfo(RunningExe) { UseShellExecute = true, WorkingDirectory = Environment.CurrentDirectory };
                foreach (var a in args) start.ArgumentList.Add(a);
                Process.Start(start);
            }
            catch (Exception ex)
            {
                // The new files are in place either way; starting the server by hand runs them.
                logger.LogError(ex, "The new build is installed but could not be started. Start the server again by hand.");
                return;
            }
            lifetime.StopApplication();
        });
    }

    /// <summary>
    /// Run first thing at start-up. A build started by an update waits here for the one it is
    /// replacing to stop, so that it finds the same port free; and the executable the update
    /// moved aside is cleared away.
    /// </summary>
    public static void BeforeStarting(string[] args)
    {
        var at = Array.IndexOf(args, AfterUpdateFlag);
        if (at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var pid))
        {
            try { using var old = Process.GetProcessById(pid); old.WaitForExit(30_000); }
            catch { /* already gone */ }
        }
        if (WhyNotHere() is null)
        {
            try { PackageInstaller.CleanUpRetired(InstallFolder); } catch { /* next start will */ }
        }
    }

    /// <summary>Asks a packaged build whether it will be able to update itself. See <see cref="SelfCheck"/>.</summary>
    public const string SelfCheckFlag = "--self-check";

    /// <summary>
    /// What a release is asked before it is published (build-release.ps1 runs it and refuses to
    /// package a build that fails): is this a build that can update itself, and is it signed by
    /// the certificate that servers already out there will insist on? A release that fails
    /// either one would be the last update its servers ever took, because the build they moved
    /// to could not take the next.
    /// </summary>
    /// <returns>The problems found; none means the updater in this build will work.</returns>
    public static IReadOnlyList<string> SelfCheck()
    {
        var problems = new List<string>();
        if (WhyNotHere() is { } why) problems.Add(why);
        else if (OperatingSystem.IsWindows() && PackageInstaller.VerifyPublisher(RunningExe, ExpectedThumbprint) is { } notOurs)
            problems.Add($"This build's own program would be refused as an update: {notOurs}");
        if (!GitHubReleases.Repo.Contains('/')) problems.Add("No release repository is set.");
        return problems;
    }

    private void Say(string stage) => live.Publish("updates.progress", new { stage });

    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection(paths.ConnectionString);
        connection.Open();
        return connection;
    }
}

/// <summary>
/// Installs a newer release without anyone asking: a few minutes after the server starts,
/// then every hour. A server left running at home is the one nobody is watching, so this is
/// on unless the GM turns it off in Settings. With it off, the GM is shown a notice at the top
/// of the hub when a release is ready and installs it with one click.
/// </summary>
public sealed class AutoUpdate(ServerUpdater updater, ILogger<AutoUpdate> logger) : BackgroundService
{
    private static readonly TimeSpan FirstCheckAfter = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (ServerUpdater.WhyNotHere() is not null) return;   // run from source: nothing to do
        try
        {
            await Task.Delay(FirstCheckAfter, stopping);
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    bool on;
                    using (var connection = updater.Open()) on = ServerUpdater.AutoInstallOn(connection);
                    if (on)
                    {
                        var check = await updater.CheckAsync(fresh: true, stopping);
                        if (check.Available && check.DownloadUrl is not null)
                        {
                            var applied = await updater.ApplyAsync(stopping);
                            if (applied.Ok) { updater.RestartSoon(applied.Version ?? ""); return; }
                            logger.LogWarning("Automatic update not installed: {Problem}", applied.Problem);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // One bad check must not end automatic updates for good.
                    logger.LogError(ex, "Automatic update check failed");
                }
                await Task.Delay(Every, stopping);
            }
        }
        catch (OperationCanceledException) { /* the server is stopping */ }
    }
}
