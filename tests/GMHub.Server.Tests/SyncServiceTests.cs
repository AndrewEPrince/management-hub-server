using GMHub.Sync;
using Microsoft.Extensions.Logging.Abstractions;

namespace GMHub.Server.Tests;

public class SyncServiceTests : IDisposable
{
    private readonly TempServer _server = new();

    public SyncServiceTests() => ServerDb.Upgrade(_server.Paths);

    public void Dispose() => _server.Dispose();

    /// <summary>Holds each sync at its start until let go, and counts them. Every one then
    /// fails at once, for want of a key — which is all a sync needs to do here.</summary>
    private sealed class HeldGoogle : IGoogleAccess
    {
        public readonly SemaphoreSlim Started = new(0);
        public readonly ManualResetEventSlim Go = new(false);
        public int Runs;

        public (ISheetsClient Sheets, IFolderClient Folders) Open(string keyPath)
        {
            Interlocked.Increment(ref Runs);
            Started.Release();
            Go.Wait(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("no key");
        }
    }

    /// <summary>Changing the Off season box mid-sync must not be lost: the sync under way read
    /// the box before it changed, so another follows it — one, however often it is asked.</summary>
    [Fact]
    public async Task StartingAfreshMidSync_RunsOneMoreSyncOnceTheCurrentOneEnds()
    {
        var google = new HeldGoogle();
        var sync = new SyncService(_server.Paths, google, new LiveUpdates(), NullLogger<SyncService>.Instance);

        Assert.True(sync.Start("first"));
        Assert.True(await google.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        sync.StartAfresh("box changed");
        sync.StartAfresh("box changed again");
        google.Go.Set();

        Assert.True(await google.Started.WaitAsync(TimeSpan.FromSeconds(10)));   // the second sync
        for (var i = 0; i < 100 && sync.Status().Running; i++) await Task.Delay(50);
        await Task.Delay(300);   // time for a third, were one wrongly queued
        Assert.False(sync.Status().Running);
        Assert.Equal(2, google.Runs);
    }

    [Fact]
    public async Task StartingAfreshWithNothingRunning_StartsASyncStraightAway()
    {
        var google = new HeldGoogle();
        google.Go.Set();
        var sync = new SyncService(_server.Paths, google, new LiveUpdates(), NullLogger<SyncService>.Instance);

        sync.StartAfresh("box changed");

        Assert.True(await google.Started.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
