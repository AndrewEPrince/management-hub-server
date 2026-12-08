using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>The franchise's logo as it is kept. Settable properties, for Dapper (see Member).</summary>
public sealed class BrandingImages
{
    public byte[] Logo { get; set; } = [];
    public string LogoType { get; set; } = "";
    public byte[] Icon { get; set; } = [];
    public string IconType { get; set; } = "";
    public string UpdatedAt { get; set; } = "";

    /// <summary>
    /// Changes whenever a new logo is saved. It goes into the pictures' addresses, so a browser
    /// can keep a picture for as long as it likes: a new logo has an address it has never seen.
    /// </summary>
    public string Version => new(UpdatedAt.Where(char.IsAsciiDigit).ToArray());
}

/// <summary>
/// The GM's franchise logo, shown on every page (see S0012_branding.sql).
///
/// A logo is shown to everyone, before anyone signs in, on the server's own address. So the
/// server only keeps a picture it has looked inside and found to be a PNG, a JPEG or a WebP,
/// and always says it is that when sending it. Never an SVG: an SVG can carry script, which
/// would run as part of this site.
/// </summary>
public static class Branding
{
    /// <summary>The most either picture may be. The page shrinks a picture well below this
    /// before sending it, so only something odd comes near it.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>
    /// The most an upload may be in all: both pictures, written as base64 (four characters for
    /// every three bytes), and the few characters of JSON around them.
    /// </summary>
    public const int MaxUploadBytes = (MaxBytes + 2) / 3 * 4 * 2 + 4096;

    /// <summary>
    /// What kind of picture these bytes are, from the bytes themselves: "image/png",
    /// "image/jpeg" or "image/webp". Null for anything else, whatever its name or the type it
    /// was sent as.
    /// </summary>
    public static string? KindOf(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
        if (bytes.Length > png.Length && bytes.StartsWith(png)) return "image/png";
        if (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
        if (bytes.Length > 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }

    /// <summary>
    /// Checks one picture sent as base64. Returns its bytes and kind, or what is wrong, in words
    /// for the GM: <paramref name="which"/> is "logo" or "icon".
    /// </summary>
    public static (byte[]? Bytes, string? Type, string? Problem) Check(string? base64, string which)
    {
        if (string.IsNullOrEmpty(base64)) return (null, null, $"The {which} picture is missing. Choose the picture again.");
        // Decoded into a buffer of the most it may be, so an oversized one is turned away
        // without ever being held whole.
        var room = new byte[MaxBytes + 1];
        if (!Convert.TryFromBase64String(base64, room, out var length))
            return base64.Length > (MaxBytes + 2) / 3 * 4
                ? (null, null, $"The {which} picture is larger than 2 MB. Choose a smaller picture.")
                : (null, null, $"The {which} picture did not arrive whole. Choose the picture again.");
        if (length > MaxBytes) return (null, null, $"The {which} picture is larger than 2 MB. Choose a smaller picture.");
        var bytes = room.AsSpan(0, length).ToArray();
        return KindOf(bytes) is { } type
            ? (bytes, type, null)
            : (null, null, "That is not a PNG, JPG or WebP picture. Save the logo in one of those and try again.");
    }

    public static BrandingImages? Get(SqliteConnection connection)
        => connection.QuerySingleOrDefault<BrandingImages>(
            """
            SELECT logo AS Logo, logo_type AS LogoType, icon AS Icon, icon_type AS IconType, updated_at AS UpdatedAt
            FROM server_branding WHERE id = 1;
            """);

    /// <summary>Only whether there is a logo, and its version: what every page asks for, without the pictures.</summary>
    public static string? Version(SqliteConnection connection)
        => connection.QuerySingleOrDefault<string?>("SELECT updated_at FROM server_branding WHERE id = 1;") is { } at
            ? new string(at.Where(char.IsAsciiDigit).ToArray())
            : null;

    public static string Set(SqliteConnection connection, byte[] logo, string logoType, byte[] icon, string iconType, Member by)
    {
        var now = DateTime.UtcNow.ToString("O");
        connection.Execute(
            """
            INSERT INTO server_branding (id, logo, logo_type, icon, icon_type, updated_at, updated_by, updated_by_name)
            VALUES (1, @logo, @logoType, @icon, @iconType, @now, @by, @byName)
            ON CONFLICT (id) DO UPDATE SET logo = excluded.logo, logo_type = excluded.logo_type, icon = excluded.icon,
                icon_type = excluded.icon_type, updated_at = excluded.updated_at, updated_by = excluded.updated_by,
                updated_by_name = excluded.updated_by_name;
            """, new { logo, logoType, icon, iconType, now, by = by.DiscordId, byName = by.DisplayName });
        return new string(now.Where(char.IsAsciiDigit).ToArray());
    }

    /// <returns>False when there was no logo to remove.</returns>
    public static bool Remove(SqliteConnection connection)
        => connection.Execute("DELETE FROM server_branding WHERE id = 1;") > 0;

    /// <summary>
    /// What a page's head says when a link to it is posted somewhere like Discord: the
    /// franchise's name, and its icon when there is one and an address the icon can be fetched
    /// from by someone else's computer. Every value is escaped for HTML here.
    /// </summary>
    public static string PreviewTags(string title, string description, string? publicAddress, string? version)
    {
        static string E(string s) => System.Net.WebUtility.HtmlEncode(s);
        var head = new StringBuilder()
            .Append("<meta property=\"og:site_name\" content=\"GM Hub\">")
            .Append("<meta property=\"og:type\" content=\"website\">")
            .Append($"<meta property=\"og:title\" content=\"{E(title)}\">")
            .Append($"<meta property=\"og:description\" content=\"{E(description)}\">")
            .Append("<meta name=\"theme-color\" content=\"#07090b\">");
        if (version is not null)
        {
            head.Append($"<link rel=\"icon\" href=\"/branding/icon?v={version}\">");
            if (publicAddress is not null)
                head.Append($"<meta property=\"og:image\" content=\"{E($"{publicAddress}/branding/icon?v={version}")}\">")
                    .Append("<meta property=\"og:image:width\" content=\"256\"><meta property=\"og:image:height\" content=\"256\">")
                    .Append("<meta name=\"twitter:card\" content=\"summary\">");
        }
        return head.ToString();
    }
}
