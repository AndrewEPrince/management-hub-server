using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GMHub.Server;

public sealed record DiscordUser(string Id, string Name);

/// <summary>Discord, as far as the server needs it. An interface so sign-in can be tested
/// without a browser or a network.</summary>
public interface IDiscord
{
    /// <summary>Trades the code Discord sent back for the identity of whoever logged in.
    /// Null when Discord refuses it.</summary>
    Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct);
}

/// <summary>
/// "Log in with Discord" for the server's web page.
///
/// The server only wants to learn WHO someone is, once. It asks for the <c>identify</c> scope
/// alone, reads the id and name, and revokes the access token straight away — nothing that
/// could act as that person is ever stored. Staying logged in is the server's own session.
///
/// There is no client secret. PKCE proves the reply belongs to the login this server started:
/// Discord accepts a code exchange with no secret from any application as long as it carries
/// the S256 verifier. That also means the verifier never leaves this server, so nothing
/// passing through a browser (or a relay page in front of it) is enough to finish a login.
/// </summary>
public sealed class Discord(HttpClient http) : IDiscord
{
    /// <summary>The GM Hub Discord application. A client id is public by design — it is in
    /// the address bar of every login — and grants nothing without a person approving.</summary>
    public const string ClientId = "1577624993041350697";

    /// <summary>
    /// The relay: the one address registered with Discord for every GM's server.
    ///
    /// Discord only sends a login back to an address its application lists, and no list could
    /// hold every GM's own domain. So every server asks Discord to send people here instead: a
    /// single static page (relay/discord/index.html in this repository, published with GitHub
    /// Pages) that reads which server the login started on and passes the browser back to it.
    ///
    /// The relay cannot finish anyone's login. What passes through it is a one-time code that
    /// is useless without the verifier, and the verifier never leaves the server that began.
    /// </summary>
    public const string Relay = "https://andreweprince.github.io/management-hub-server/discord/";

    /// <summary>The one address Discord lists directly: a server reached on its own computer
    /// at the default port, which therefore signs in with nothing in between.</summary>
    public const string DirectHost = "localhost:5080";

    /// <summary>Where Discord should send a login that began at this address.</summary>
    public static string RedirectFor(string scheme, string host)
        => string.Equals(host, DirectHost, StringComparison.OrdinalIgnoreCase)
            ? $"{scheme}://{host}/auth/discord/callback"
            : Relay;

    public static string AuthorizeUrl(string redirectUri, string state, string challenge)
        => "https://discord.com/oauth2/authorize"
           + $"?client_id={ClientId}&response_type=code&scope=identify&prompt=consent"
           + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}"
           + $"&state={Uri.EscapeDataString(state)}&code_challenge={challenge}&code_challenge_method=S256";

    /// <summary>
    /// The way out to Discord for a login that comes back by the relay: through the relay too.
    ///
    /// The relay builds the Discord link itself from these two values. Passing through on the
    /// way out is what lets it see, from the browser, that the login really began on this
    /// server's own page - and so pass the reply back without stopping to ask the person where
    /// they meant to go. A link someone made by hand never passes through, and is still asked.
    /// </summary>
    public static string RelayStartUrl(string state, string challenge)
        => $"{Relay}?start=1&state={Uri.EscapeDataString(state)}&code_challenge={Uri.EscapeDataString(challenge)}";

    public async Task<DiscordUser?> RedeemAsync(string code, string redirectUri, string verifier, CancellationToken ct)
    {
        using var tokenResponse = await http.PostAsync("https://discord.com/api/oauth2/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = verifier,
            }), ct);
        if (!tokenResponse.IsSuccessStatusCode) return null;

        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct));
        var token = tokenJson.RootElement.GetProperty("access_token").GetString()!;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/api/users/@me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var userResponse = await http.SendAsync(request, ct);
            if (!userResponse.IsSuccessStatusCode) return null;

            using var userJson = JsonDocument.Parse(await userResponse.Content.ReadAsStringAsync(ct));
            var user = userJson.RootElement;
            // The display name people see in Discord, falling back to the account name.
            var name = user.TryGetProperty("global_name", out var g) && g.ValueKind == JsonValueKind.String
                ? g.GetString()! : user.GetProperty("username").GetString()!;
            return new DiscordUser(user.GetProperty("id").GetString()!, name);
        }
        finally
        {
            // The token has done its one job. Revoked rather than left valid for a week.
            try
            {
                using var _ = await http.PostAsync("https://discord.com/api/oauth2/token/revoke",
                    new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["client_id"] = ClientId, ["token"] = token,
                    }), ct);
            }
            catch (HttpRequestException) { /* it expires by itself; not worth failing a login over */ }
        }
    }
}

/// <summary>
/// Logins that have been sent to Discord and not come back yet.
///
/// Each one is a random <c>state</c> the browser carries to Discord and back, paired with the
/// PKCE verifier that stays here. A reply is honoured once, only for a state this server
/// issued, and only for ten minutes — so a callback somebody else constructed, or an old one
/// replayed, finds nothing to match.
/// </summary>
public sealed class PendingLogins
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (string Verifier, string RedirectUri, string? Invite, DateTime Made)> _pending = new();

    /// <param name="returnTo">The server address the relay should pass the reply back to, when
    /// the login goes by the relay. It rides in the state, after a dot, where the relay reads
    /// it; the whole state is still what must come back, so it cannot be swapped on the way.</param>
    /// <returns>The state to send, and the challenge derived from the verifier kept here.</returns>
    public (string State, string Challenge) Begin(string redirectUri, string? invite = null, string? returnTo = null)
    {
        foreach (var old in _pending.Where(p => DateTime.UtcNow - p.Value.Made > Lifetime).ToList())
            _pending.TryRemove(old.Key, out _);

        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        if (!string.IsNullOrEmpty(returnTo)) state += "." + Base64Url(Encoding.UTF8.GetBytes(returnTo));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        _pending[state] = (verifier, redirectUri, invite, DateTime.UtcNow);
        return (state, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    /// <summary>Takes a pending login back out. It cannot be used twice.</summary>
    public (string Verifier, string RedirectUri, string? Invite)? Complete(string? state)
    {
        if (string.IsNullOrEmpty(state) || !_pending.TryRemove(state, out var found)) return null;
        return DateTime.UtcNow - found.Made > Lifetime ? null : (found.Verifier, found.RedirectUri, found.Invite);
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
