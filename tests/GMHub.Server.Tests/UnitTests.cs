using System.Text;
using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server.Tests;

public class SheetLinksTests
{
    private const string Id = "15iErDBrEPsB9AqYroMHh7oDC9Uf5hg7_BcNT9BmHwgw";

    [Theory]
    [InlineData($"https://docs.google.com/spreadsheets/d/{Id}/edit#gid=0")]
    [InlineData($"https://docs.google.com/spreadsheets/d/{Id}")]
    [InlineData($"https://drive.google.com/drive/folders/{Id}?usp=sharing")]
    [InlineData($"https://drive.google.com/drive/u/0/folders/{Id}")]
    [InlineData($"https://drive.google.com/open?id={Id}")]
    [InlineData($"  {Id}  ")]
    public void TheIdIsFoundInWhateverWasPasted(string pasted)
        => Assert.Equal(Id, SheetLinks.ParseId(pasted));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("contracts")]                          // a word, not an id
    [InlineData("https://example.com/some/page")]      // a link, but not a Google one
    [InlineData("the contracts sheet link")]
    public void SomethingThatIsNotALinkOrAnIdIsRefused(string? pasted)
        => Assert.Null(SheetLinks.ParseId(pasted));

    [Fact]
    public void SetupCannotFinishWithoutTheFourSheetsASyncNeeds()
        => Assert.Equal(
            ["sheet_contracts", "sheet_tiermaker", "sheet_sbv_folder", "sheet_draftboard"],
            SheetLinks.All.Where(s => s.Required).Select(s => s.Key));
}

public class GoogleKeyTests
{
    private static (string? Email, string? Problem) Inspect(string json) => GoogleKey.Inspect(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void AServiceAccountKeyIsAccepted_AndItsEmailReported()
    {
        var (email, problem) = Inspect("""{"type":"service_account","client_email":"hub@proj.iam.gserviceaccount.com","private_key":"-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----\n"}""");
        Assert.Null(problem);
        Assert.Equal("hub@proj.iam.gserviceaccount.com", email);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"type":"authorized_user","client_email":"a@b.c","private_key":"x"}""")]   // an OAuth client, not a service account
    [InlineData("""{"type":"service_account","client_email":"a@b.c"}""")]                      // no private key
    [InlineData("""{"type":"service_account","private_key":"x"}""")]                           // no email
    public void AnythingElseIsRefusedWithAReason(string json)
    {
        var (email, problem) = Inspect(json);
        Assert.Null(email);
        Assert.False(string.IsNullOrWhiteSpace(problem));
    }

    [Fact]
    public void AnOversizedFileIsRefusedBeforeBeingParsed()
        => Assert.NotNull(GoogleKey.Inspect(new byte[GoogleKey.MaxBytes + 1]).Problem);
}

public class PendingLoginsTests
{
    [Fact]
    public void AReplyIsHonouredOnce_AndOnlyForAStateThisServerIssued()
    {
        var pending = new PendingLogins();
        var (state, challenge) = pending.Begin("http://localhost:5080/auth/discord/callback");

        Assert.False(string.IsNullOrEmpty(challenge));
        Assert.Null(pending.Complete("a-state-someone-made-up"));
        Assert.Null(pending.Complete(null));

        var found = pending.Complete(state);
        Assert.NotNull(found);
        Assert.Equal("http://localhost:5080/auth/discord/callback", found.Value.RedirectUri);

        // Replaying the same reply finds nothing.
        Assert.Null(pending.Complete(state));
    }

    [Fact]
    public void EachLoginGetsItsOwnStateAndVerifier()
    {
        var pending = new PendingLogins();
        var a = pending.Begin("http://x/cb");
        var b = pending.Begin("http://x/cb");
        Assert.NotEqual(a.State, b.State);
        Assert.NotEqual(a.Challenge, b.Challenge);
    }
}

/// <summary>A server data folder that exists for one test.</summary>
public sealed class TempServer : IDisposable
{
    public ServerPaths Paths { get; } = new(Path.Combine(Path.GetTempPath(), $"gmhub_srv_{Guid.NewGuid():N}"));

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(Paths.ConnectionString);
        connection.Open();
        return connection;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Paths.DataDir, recursive: true); } catch (IOException) { /* best effort */ }
    }
}

public class ServerDbTests
{
    [Fact]
    public void AFreshServerGetsBothSetsOfTables_AndNoBackup()
    {
        using var server = new TempServer();

        Assert.Null(ServerDb.Upgrade(server.Paths));   // nothing existed, so nothing to back up

        using var db = server.Open();
        // One of the hub's tables and one of the server's own.
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM longlist_entries;"));
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM server_members;"));
        Assert.True(ServerDb.SchemaVersion(db) >= 1);
    }

    /// <summary>A migration is known by its number alone: two with the same one would fail the
    /// upgrade on a database that has neither, and on one that has either the other never runs.
    /// Work done side by side can each add "the next one", so this catches it once merged.</summary>
    [Fact]
    public void EveryServerMigrationHasItsOwnNumber()
    {
        var numbers = typeof(ServerDb).Assembly.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.") && n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Split('.').Reverse().Skip(1).First())
            .Select(file => long.Parse(new string(file.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray())))
            .ToList();

        Assert.NotEmpty(numbers);
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
    }

    [Fact]
    public void StartingAgainWithNothingNewChangesNothing()
    {
        using var server = new TempServer();
        ServerDb.Upgrade(server.Paths);

        Assert.Null(ServerDb.Upgrade(server.Paths));
        Assert.Empty(Directory.GetFiles(server.Paths.BackupDir));
    }

    [Fact]
    public void AnUpgradeBacksUpTheDatabaseFirst_WithTheDataStillInIt()
    {
        using var server = new TempServer();
        ServerDb.Upgrade(server.Paths);
        using (var db = server.Open())
        {
            SettingsRepository.Set(db, "own_franchise_name", "The Shrine");
            // Wind the server's schema back, as if this database came from an older version.
            // Every table the server's own migrations made goes, whichever version added it.
            db.Execute("DELETE FROM server_schema;");
            var own = db.Query<string>(
                "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'server!_%' ESCAPE '!' AND name <> 'server_schema';").ToList();
            foreach (var table in own) db.Execute($"DROP TABLE {table};");
        }
        SqliteConnection.ClearAllPools();

        var backup = ServerDb.Upgrade(server.Paths);

        Assert.NotNull(backup);
        Assert.True(File.Exists(backup));
        using (var copy = new SqliteConnection($"Data Source={backup}"))
        {
            copy.Open();
            Assert.Equal("The Shrine", SettingsRepository.Get(copy, "own_franchise_name"));
        }
        using var upgraded = server.Open();
        Assert.Equal(0, upgraded.ExecuteScalar<long>("SELECT COUNT(*) FROM server_members;"));
        Assert.Equal("The Shrine", SettingsRepository.Get(upgraded, "own_franchise_name"));
    }
}

public class MembersTests : IDisposable
{
    private readonly TempServer _server = new();
    private readonly SqliteConnection _db;

    public MembersTests()
    {
        ServerDb.Upgrade(_server.Paths);
        _db = _server.Open();
    }

    public void Dispose() { _db.Dispose(); _server.Dispose(); }

    [Fact]
    public void TheFirstPersonToSignInOwnsTheServer_AndNobodyAfterThemCan()
    {
        Assert.Null(Members.Owner(_db));

        Assert.True(Members.TryClaimOwnership(_db, "111", "Andrew"));
        Assert.False(Members.TryClaimOwnership(_db, "222", "Someone else"));
        Assert.False(Members.TryClaimOwnership(_db, "111", "Andrew"));   // not twice, either

        var owner = Members.Owner(_db)!;
        Assert.Equal("111", owner.DiscordId);
        Assert.True(owner.IsOwner);
        Assert.Null(Members.Find(_db, "222"));
    }

    [Fact]
    public void TheDatabaseItselfRefusesASecondGm()
    {
        Members.TryClaimOwnership(_db, "111", "Andrew");
        Assert.Throws<SqliteException>(() => _db.Execute(
            "INSERT INTO server_members (discord_id, display_name, role, status, created_at) VALUES ('333', 'Sneaky', 'gm', 'active', 'now');"));
    }

    [Fact]
    public void ALoginFindsItsMember_AndEndsWhenLoggedOut()
    {
        Members.TryClaimOwnership(_db, "111", "Andrew");
        var token = Members.StartSession(_db, "111", "web");

        Assert.Equal("Andrew", Members.FromSession(_db, token)!.DisplayName);
        Assert.Null(Members.FromSession(_db, "not-a-real-token"));
        Assert.Null(Members.FromSession(_db, null));

        Members.EndSession(_db, token);
        Assert.Null(Members.FromSession(_db, token));
    }

    /// <summary>A copy of the database must not be enough to sign in as someone.</summary>
    [Fact]
    public void TheTokenItselfIsNeverStored()
    {
        Members.TryClaimOwnership(_db, "111", "Andrew");
        var token = Members.StartSession(_db, "111", "web");

        var stored = _db.QuerySingle<string>("SELECT token_hash FROM server_sessions;");
        Assert.NotEqual(token, stored);
        Assert.Null(Members.FromSession(_db, stored));   // the hash is not a usable token
    }

    [Fact]
    public void ALoginThatHasRunOutIsRefused()
    {
        Members.TryClaimOwnership(_db, "111", "Andrew");
        var token = Members.StartSession(_db, "111", "web");
        _db.Execute("UPDATE server_sessions SET expires_at = '2000-01-01T00:00:00.0000000Z';");

        Assert.Null(Members.FromSession(_db, token));
    }

    [Fact]
    public void UsingALoginPushesItsExpiryOut()
    {
        Members.TryClaimOwnership(_db, "111", "Andrew");
        var token = Members.StartSession(_db, "111", "web");
        var soon = DateTime.UtcNow.AddMinutes(5).ToString("O");
        _db.Execute("UPDATE server_sessions SET expires_at = @soon;", new { soon });

        Members.FromSession(_db, token);

        var expires = DateTime.Parse(_db.QuerySingle<string>("SELECT expires_at FROM server_sessions;")).ToUniversalTime();
        Assert.True(expires > DateTime.UtcNow.AddDays(100));
    }
}

public class SetupStepTests : IDisposable
{
    private readonly TempServer _server = new();
    private readonly SqliteConnection _db;

    public SetupStepTests()
    {
        ServerDb.Upgrade(_server.Paths);
        _db = _server.Open();
    }

    public void Dispose() { _db.Dispose(); _server.Dispose(); }

    private string Step() => Setup.Step(_db, _server.Paths);

    [Fact]
    public void AHomeServerIsAskedEveryQuestionInTheAgreedOrder()
    {
        Assert.Equal(Setup.StepLocation, Step());

        SettingsRepository.Set(_db, Setup.LocationKey, Setup.Home);
        Assert.Equal(Setup.StepReach, Step());

        SettingsRepository.Set(_db, Setup.ReachKey, Setup.Tunnel);
        Assert.Equal(Setup.StepSignIn, Step());

        Members.TryClaimOwnership(_db, "111", "Andrew");
        Assert.Equal(Setup.StepKey, Step());

        File.WriteAllText(_server.Paths.GoogleKeyPath, "{}");
        Assert.Equal(Setup.StepSheets, Step());

        foreach (var sheet in SheetLinks.All.Where(s => s.Required))
            SettingsRepository.Set(_db, sheet.Key, "an-id");
        Assert.Equal(Setup.StepFranchise, Step());

        SettingsRepository.Set(_db, Setup.FranchiseKey, "The Shrine");
        Assert.Equal(Setup.StepDone, Step());
        Assert.True(Setup.IsComplete(_db, _server.Paths));
    }

    [Fact]
    public void AHostedServerIsNeverAskedAboutTunnels()
    {
        SettingsRepository.Set(_db, Setup.LocationKey, Setup.Hosted);
        Assert.Equal(Setup.StepSignIn, Step());
    }

    [Fact]
    public void OptionalSheetsDoNotHoldSetupUp()
    {
        SettingsRepository.Set(_db, Setup.LocationKey, Setup.Hosted);
        Members.TryClaimOwnership(_db, "111", "Andrew");
        File.WriteAllText(_server.Paths.GoogleKeyPath, "{}");
        foreach (var sheet in SheetLinks.All.Where(s => s.Required))
            SettingsRepository.Set(_db, sheet.Key, "an-id");

        Assert.Equal(Setup.StepFranchise, Step());
    }

    [Fact]
    public void OneMissingRequiredSheetKeepsItOnTheSheetsStep()
    {
        SettingsRepository.Set(_db, Setup.LocationKey, Setup.Hosted);
        Members.TryClaimOwnership(_db, "111", "Andrew");
        File.WriteAllText(_server.Paths.GoogleKeyPath, "{}");
        foreach (var sheet in SheetLinks.All.Where(s => s.Required).Skip(1))
            SettingsRepository.Set(_db, sheet.Key, "an-id");

        Assert.Equal(Setup.StepSheets, Step());
        Assert.Equal("sheet_contracts", Assert.Single(Setup.MissingRequiredSheets(_db)).Key);
    }
}
