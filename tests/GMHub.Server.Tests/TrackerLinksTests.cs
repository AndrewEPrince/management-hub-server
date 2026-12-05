using Dapper;
using GMHub.Sync;

namespace GMHub.Server.Tests;

public class TrackerLinksTests
{
    private const string Steam = "https://rocketleague.tracker.network/rocket-league/profile/steam/76561198118856452/overview";

    [Theory]
    [InlineData(Steam, "steam", "76561198118856452")]
    [InlineData("https://rocketleague.tracker.network/rocket-league/profile/epic/Pablo%20v2/overview", "epic", "Pablo v2")]
    [InlineData("https://rocketleague.tracker.network/rocket-league/profile/xbl/IEatRazzTV%20/overview", "xbl", "IEatRazzTV")]   // a stray space
    [InlineData("https://rocketleague.tracker.network/rocket-league/profile/Xbox/UnhingedPage9/overview", "xbl", "UnhingedPage9")]
    [InlineData("https://rocketleague.tracker.network/profile/ps/ItsPotato%E3%83%84", "psn", "ItsPotatoツ")]   // the older form
    [InlineData("  https://tracker.gg/rocket-league/profile/switch/Kirin/overview  ", "switch", "Kirin")]
    public void AProfileLinkGivesItsPlatformAndHandle(string link, string platform, string handle)
    {
        var profile = TrackerLinks.Profile(link);

        Assert.NotNull(profile);
        Assert.Equal(platform, profile.Platform);
        Assert.Equal(handle, profile.Handle);
        Assert.StartsWith($"https://rocketleague.tracker.network/rocket-league/profile/{platform}/", profile.Url);
    }

    [Fact]
    public void TwoSpellingsOfOneProfileComeOutTheSame()
        => Assert.Equal(
            TrackerLinks.Profile("https://rocketleague.tracker.network/profile/ps/ife%20potato")!.Url,
            TrackerLinks.Profile("https://rocketleague.tracker.network/rocket-league/profile/psn/ife potato/overview")!.Url);

    [Theory]
    [InlineData("https://rockoverviewetleague.tracker.network/rocket-league/profile/epic/qexu/overview")]   // in the real sheet
    [InlineData("https://rocketleague.tracker.network/rocket-league/leaderboards")]
    [InlineData("https://rocketleague.tracker.network/rocket-league/profile/gamecube/x/overview")]
    [InlineData("javascript:alert(1)")]
    [InlineData("")]
    public void AnythingElseIsNoProfile(string link) => Assert.Null(TrackerLinks.Profile(link));

    [Fact]
    public void TheTabsColumnsAreFoundByName()
    {
        var rows = TrackerLinks.Rows(
        [
            ["Username", "Link", "RSC ID"],
            ["ObiJuanKenoi", Steam, "RSC000001"],
            ["Nobody", "not a link", "RSC000002"],
            ["Short"],
        ]);

        var (id, profile) = Assert.Single(rows);
        Assert.Equal("RSC000001", id);
        Assert.Equal("steam", profile.Platform);
    }

    [Fact]
    public async Task ReadingTheSheetReplacesWhatWasHeld_WithoutRepeatingAProfile()
    {
        using var server = new TempServer();
        ServerDb.Upgrade(server.Paths);

        await TrackerLinks.ReadSheetAsync(new OneTab(
            ["RSC ID", "Username", "Link"],
            ["RSC000001", "Obi", Steam],
            ["RSC000001", "Obi", "https://rocketleague.tracker.network/rocket-league/profile/epic/Obijuankenoi/overview"],
            ["RSC000002", "Kes", "https://rocketleague.tracker.network/rocket-league/profile/xbl/Kes/overview"]), server.Paths.ConnectionString);
        var held = await TrackerLinks.ReadSheetAsync(new OneTab(
            ["RSC ID", "Username", "Link"],
            ["RSC000001", "Obi", Steam],
            ["RSC000001", "Obi", Steam.Replace("/overview", "")]), server.Paths.ConnectionString);

        Assert.Equal(1, held);
        using var db = server.Open();
        Assert.Equal("steam", Assert.Single(TrackerLinks.FromSheet(db, "RSC000001")).Platform);
        Assert.Empty(TrackerLinks.FromSheet(db, "RSC000002"));
        Assert.False(TrackerLinks.SheetDue(db, DateTime.UtcNow));
        Assert.True(TrackerLinks.SheetDue(db, DateTime.UtcNow + TrackerLinks.ReadEvery));
    }

    [Fact]
    public async Task AnEmptyOrReshapedSheetKeepsTheLinksAlreadyHeld()
    {
        using var server = new TempServer();
        ServerDb.Upgrade(server.Paths);
        await TrackerLinks.ReadSheetAsync(new OneTab(["RSC ID", "Username", "Link"], ["RSC000001", "Obi", Steam]), server.Paths.ConnectionString);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TrackerLinks.ReadSheetAsync(new OneTab(["Who", "Where"], ["RSC000001", Steam]), server.Paths.ConnectionString));

        using var db = server.Open();
        Assert.Single(TrackerLinks.FromSheet(db, "RSC000001"));
    }

    /// <summary>The tracker links sheet, with only the one tab that is read.</summary>
    private sealed class OneTab(params string[][] grid) : ISheetsClient
    {
        public Task<IReadOnlyList<IReadOnlyList<string>>> GetValuesAsync(string spreadsheetId, string range, CancellationToken ct = default)
        {
            Assert.Equal(TrackerLinks.SheetId, spreadsheetId);
            Assert.Equal($"'{TrackerLinks.SheetTab}'", range);
            return Task.FromResult<IReadOnlyList<IReadOnlyList<string>>>(grid);
        }

        public Task<string?> GetTitleAsync(string spreadsheetId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> GetTabNamesAsync(string spreadsheetId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>([TrackerLinks.SheetTab]);
    }
}
