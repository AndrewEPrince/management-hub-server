using System.Text;
using System.Text.RegularExpressions;

namespace GMHub.Server.Tests;

/// <summary>
/// The server's web address, and the relay every Discord sign-in off the GM's own computer
/// goes by. Scout links and sign-ins are only as right as these.
/// </summary>
public sealed class AddressAndRelayTests
{
    [Theory]
    [InlineData("shrine.example.com", "https://shrine.example.com")]
    [InlineData("  https://shrine.example.com/  ", "https://shrine.example.com")]
    [InlineData("https://shrine.example.com:8443", "https://shrine.example.com:8443")]
    [InlineData("http://localhost:5080", "http://localhost:5080")]
    public void AWebAddressIsKeptInOneForm(string typed, string kept)
    {
        var (address, problem) = ServerAddress.Read(typed);
        Assert.Null(problem);
        Assert.Equal(kept, address);
    }

    [Theory]
    [InlineData("http://shrine.example.com")]              // not secure, and not this computer
    [InlineData("https://shrine.example.com/team")]        // something after the address
    [InlineData("https://someone:secret@shrine.example.com")]
    [InlineData("ftp://shrine.example.com")]
    [InlineData("not an address")]
    public void AWebAddressThatWouldNotWork_IsRefusedWithAReason(string typed)
    {
        var (address, problem) = ServerAddress.Read(typed);
        Assert.Null(address);
        Assert.False(string.IsNullOrWhiteSpace(problem));
    }

    [Fact]
    public void NothingTyped_MeansNoAddressYet_NotAMistake()
    {
        var (address, problem) = ServerAddress.Read("   ");
        Assert.Null(address);
        Assert.Null(problem);
    }

    [Fact]
    public void OnlyAServerOnItsOwnComputerSignsInWithoutTheRelay()
    {
        Assert.Equal("http://localhost:5080/auth/discord/callback", Discord.RedirectFor("http", "localhost:5080"));
        Assert.Equal(Discord.Relay, Discord.RedirectFor("https", "shrine.example.com"));
        Assert.Equal(Discord.Relay, Discord.RedirectFor("http", "localhost:5081"));
    }

    [Fact]
    public void ALoginByTheRelay_CarriesTheServerToComeBackTo_InsideItsState()
    {
        var pending = new PendingLogins();
        var (state, _) = pending.Begin(Discord.Relay, null, "https://shrine.example.com");

        // The relay reads the part after the dot.
        Assert.Equal("https://shrine.example.com", Unpack(state));

        // Changing where it goes changes the state, and a state this server did not issue is nothing.
        Assert.Null(pending.Complete(state[..state.IndexOf('.')] + ".aHR0cHM6Ly9ldmlsLmV4YW1wbGU"));
        Assert.NotNull(pending.Complete(state));
    }

    [Fact]
    public void TheWayOutByTheRelay_CarriesOnlyTheLoginsTwoValues()
    {
        var pending = new PendingLogins();
        var (state, challenge) = pending.Begin(Discord.Relay, null, "https://shrine.example.com");

        var url = new Uri(Discord.RelayStartUrl(state, challenge));
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);

        Assert.Equal(Discord.Relay, url.GetLeftPart(UriPartial.Path));
        Assert.Equal(new[] { "start", "state", "code_challenge" }, query.AllKeys);
        Assert.Equal("1", query["start"]);
        Assert.Equal(state, query["state"]);
        Assert.Equal(challenge, query["code_challenge"]);
        // The shapes the relay page accepts on the way out. Anything else it refuses.
        Assert.Matches("^[A-Za-z0-9_.-]{1,1024}$", state);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", challenge);
    }

    // The relay page is published by hand and cannot be changed by a server release, so what
    // it has in common with the server is checked here, where a slip would be caught.
    [Fact]
    public void TheRelayPage_BuildsTheSameDiscordLinkTheServerWould_AndStillPassesRepliesBack()
    {
        var page = File.ReadAllText(RelayPage());

        Assert.Contains($"const CLIENT_ID = \"{Discord.ClientId}\";", page);
        Assert.Contains($"const REDIRECT = \"{Discord.Relay}\";", page);
        Assert.Contains("const AUTHORIZE = \"https://discord.com/oauth2/authorize\";", page);
        Assert.Contains("prompt: \"consent\"", page);
        Assert.Contains("scope: \"identify\"", page);
        Assert.Contains("code_challenge_method: \"S256\"", page);
        // What every released server depends on: the callback path, and the four values by name.
        Assert.Contains("`${server.origin}/auth/discord/callback?${pass}`", page);
        Assert.Contains("[\"code\", \"state\", \"error\", \"error_description\"]", page);
        // It loads nothing from anywhere, and tells nobody where a person came from.
        Assert.Contains("<meta name=\"referrer\" content=\"no-referrer\">", page);
        Assert.DoesNotContain("src=", page);
        Assert.DoesNotContain("<link rel=\"stylesheet\"", page);
    }

    // A server gets onto the list of ones a browser is not asked about only when the person
    // presses Continue on the question. Were a login passed on without the question to add it
    // too, any page could put itself there by beginning a login nobody asked for.
    [Fact]
    public void TheRelayPage_RemembersAServerOnlyWhenThePersonPressesContinue()
    {
        var page = File.ReadAllText(RelayPage());

        // Written in one place, and that place is the Continue button.
        Assert.Single(Regex.Matches(page, @"\bremember\(\)"));
        Assert.Contains("yes.addEventListener(\"click\", () => { remember(); go(); });", page);
        Assert.Contains("const go = () => leave(`${server.origin}/auth/discord/callback?${pass}`);", page);
        // A visit that carries no answer from Discord is not a login coming back.
        Assert.Contains("const begun = reply && notes.some(", page);
    }

    // A release is refused while the page that is live is not the one in the commit: a server
    // out ahead of its relay could sign nobody in.
    [Fact]
    public void ThePublishScript_RefusesAServerWhoseRelayPageIsNotLive()
    {
        var script = File.ReadAllText(Path.Combine(Path.GetDirectoryName(RelayPage())!, "..", "..", "publish-release.ps1"));

        Assert.Contains($"$relayUrl = '{Discord.Relay}'", script);
        Assert.Contains("REFUSING TO PUBLISH: the Discord relay page", script);
        Assert.True(script.IndexOf("REFUSING TO PUBLISH", StringComparison.Ordinal)
            < script.IndexOf("gh release create", StringComparison.Ordinal));
    }

    private static string RelayPage()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var page = Path.Combine(folder.FullName, "relay", "discord", "index.html");
            if (File.Exists(page)) return page;
        }
        throw new FileNotFoundException("relay/discord/index.html was not found above the tests.");
    }

    /// <summary>The address packed into a state, read the way the relay page reads it.</summary>
    public static string Unpack(string state)
    {
        var packed = state[(state.IndexOf('.') + 1)..].Replace('-', '+').Replace('_', '/');
        packed = packed.PadRight(packed.Length + (4 - packed.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(packed));
    }
}
