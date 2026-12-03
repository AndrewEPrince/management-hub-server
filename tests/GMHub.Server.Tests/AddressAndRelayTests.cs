using System.Text;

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

    /// <summary>The address packed into a state, read the way the relay page reads it.</summary>
    public static string Unpack(string state)
    {
        var packed = state[(state.IndexOf('.') + 1)..].Replace('-', '+').Replace('_', '/');
        packed = packed.PadRight(packed.Length + (4 - packed.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(packed));
    }
}
