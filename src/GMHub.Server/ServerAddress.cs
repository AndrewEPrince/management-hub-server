namespace GMHub.Server;

/// <summary>
/// The web address the team reaches this server at, as the GM gives it.
///
/// It is what scout links are built from and where a Discord sign-in is sent back to, so it
/// is kept in one exact form — scheme and host, nothing after — however it was typed.
/// </summary>
public static class ServerAddress
{
    /// <summary>
    /// Tidies what was typed into an address, or says what is wrong with it. Nothing typed is
    /// not a mistake: it means "no address yet", and comes back as neither.
    /// </summary>
    public static (string? Address, string? Problem) Read(string? typed)
    {
        var text = (typed ?? "").Trim();
        if (text.Length == 0) return (null, null);
        if (!text.Contains("://")) text = $"https://{text}";

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return (null, "That is not a web address. It looks like yourname.example.com");
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath.Trim('/').Length > 0)
            return (null, "Give just the address, with nothing after it: yourname.example.com");
        // Browsers only keep a sign-in over a secure connection, except to the computer they are on.
        if (uri.Scheme == Uri.UriSchemeHttp && !IsThisComputer(uri.Host))
            return (null, "Your team's browsers need a secure address: it has to start with https://");

        return (uri.GetLeftPart(UriPartial.Authority), null);
    }

    /// <summary>Whether an address only means anything on the computer the server runs on.</summary>
    public static bool IsThisComputer(string hostOrAddress)
    {
        var host = Uri.TryCreate(hostOrAddress, UriKind.Absolute, out var uri) ? uri.Host : hostOrAddress.Split(':')[0];
        return host is "localhost" or "127.0.0.1" or "[::1]" or "::1";
    }
}
