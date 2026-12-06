using System.Diagnostics;
using GMHub.Sync;

namespace GMHub.Server.Tests;

/// <summary>
/// The program an update moves aside (GMHub.Server.exe.old). The next update moves the running
/// program there, so whatever is there has to be cleared first — even when a server from
/// before is still running from it, which is what stopped servers updating to v0.0.5.
/// </summary>
public sealed class UpdaterTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"gmhub_upd_{Guid.NewGuid():N}");
    private string Retired => Path.Combine(_folder, ServerUpdater.ExeName + PackageInstaller.RetiredSuffix);

    public UpdaterTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* best effort */ }
    }

    [Fact]
    public void AProgramMovedAsideAndNoLongerRunning_IsDeleted()
    {
        File.WriteAllText(Retired, "old build");

        ServerUpdater.ClearRetired(_folder);

        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void AProgramMovedAsideThatIsStillRunning_IsRenamedOutOfTheWay_AndClearedOnceItStops()
    {
        if (!OperatingSystem.IsWindows()) return;

        // A real running program in the place of the old build: Windows will not delete it.
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Retired);
        using var running = Process.Start(new ProcessStartInfo(Retired, "-n 30 127.0.0.1")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            Assert.ThrowsAny<UnauthorizedAccessException>(() => File.Delete(Retired));

            ServerUpdater.ClearRetired(_folder);

            // The name the update needs is free, and what was there still ends in ".old".
            Assert.False(File.Exists(Retired));
            var moved = Assert.Single(Directory.GetFiles(_folder));
            Assert.EndsWith(PackageInstaller.RetiredSuffix, moved);

            // So the install itself goes through: the running build moved aside, the new one in.
            var exe = Path.Combine(_folder, ServerUpdater.ExeName);
            File.WriteAllText(exe, "running build");
            var package = Path.Combine(_folder, "package");
            Directory.CreateDirectory(package);
            File.WriteAllText(Path.Combine(package, ServerUpdater.ExeName), "new build");
            Assert.Null(PackageInstaller.Overlay(package, _folder, exe));
            Assert.Equal("new build", File.ReadAllText(exe));
            Assert.Equal("running build", File.ReadAllText(Retired));
            Directory.Delete(package, recursive: true);
            File.Delete(exe);
            File.Delete(Retired);
        }
        finally
        {
            // A server from this folder that has not stopped is recognised as one, so a new
            // build may end it; one anywhere else never is.
            Assert.True(ServerUpdater.RunsFrom(running, _folder));
            Assert.False(ServerUpdater.RunsFrom(running, Path.GetTempPath()));
            running.Kill();
            running.WaitForExit();
        }

        // The next start clears it.
        PackageInstaller.CleanUpRetired(_folder);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    // The folder of releases the release checks update from, in place of GitHub.
    [Fact]
    public async Task AReleaseFolder_OffersANewerBuild_ToDownloadOverTheWeb()
    {
        File.WriteAllText(Path.Combine(_folder, "release.json"), """{ "version": "0.0.7.1", "url": "http://localhost:5123/dl/next.zip" }""");

        var check = await new LocalReleaseFeed(_folder).LatestAsync("0.0.7");

        Assert.True(check.Available);
        Assert.Equal("0.0.7.1", check.Latest);
        Assert.Equal("http://localhost:5123/dl/next.zip", check.DownloadUrl);
        Assert.Equal("next.zip", check.AssetName);
        Assert.Null(check.Problem);
    }

    [Theory]
    [InlineData("0.0.7")]
    [InlineData("0.0.6.9")]
    public async Task AReleaseFolder_DoesNotOfferTheSameOrAnOlderBuild(string offered)
    {
        File.WriteAllText(Path.Combine(_folder, "release.json"), $$"""{ "version": "{{offered}}", "url": "http://localhost:5123/next.zip" }""");

        Assert.False((await new LocalReleaseFeed(_folder).LatestAsync("0.0.7")).Available);
    }

    // Downloaded over the web, as from GitHub, so the checks run the code servers run: never
    // straight from a file.
    [Fact]
    public async Task AReleaseFolderNamingAFile_OffersNothing()
    {
        File.WriteAllText(Path.Combine(_folder, "release.json"), """{ "version": "0.0.7.1", "url": "file:///C:/next.zip" }""");

        var check = await new LocalReleaseFeed(_folder).LatestAsync("0.0.7");

        Assert.False(check.Available);
        Assert.Null(check.DownloadUrl);
    }

    [Fact]
    public async Task AReleaseFolderThatCannotBeRead_OffersNothing_AndSaysWhy()
    {
        var check = await new LocalReleaseFeed(_folder).LatestAsync("0.0.7");

        Assert.False(check.Available);
        Assert.Contains(_folder, check.Problem);
    }

    [Fact]
    public void WithNothingMovedAside_NothingHappens()
    {
        File.WriteAllText(Path.Combine(_folder, ServerUpdater.ExeName), "running build");

        ServerUpdater.ClearRetired(_folder);

        Assert.Single(Directory.GetFiles(_folder));
    }
}
