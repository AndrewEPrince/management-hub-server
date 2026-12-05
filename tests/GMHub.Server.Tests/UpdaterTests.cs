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

    [Fact]
    public void WithNothingMovedAside_NothingHappens()
    {
        File.WriteAllText(Path.Combine(_folder, ServerUpdater.ExeName), "running build");

        ServerUpdater.ClearRetired(_folder);

        Assert.Single(Directory.GetFiles(_folder));
    }
}
