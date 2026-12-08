using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// How the franchise's pages look behind the panels: the backdrop the GM chose in Settings >
/// Appearance. Everyone on the team sees the same one; each person can only turn it off for
/// themselves (see <see cref="Appearance"/>).
/// </summary>
/// <param name="Kind">default, colour, preset, image, watermark or pattern.</param>
/// <param name="Colour">For "colour": the glow's colour, "#rrggbb".</param>
/// <param name="Preset">For "preset": aurora, ember, tide or kickoff.</param>
/// <param name="Dim">How much the backdrop is darkened (lightened, in the light theme), 0 to 90 percent.
/// A picture is never dimmed below <see cref="Backdrop.MinImageDim"/>, so text stays readable.</param>
/// <param name="Blur">How much a picture is softened, 0 to 20 pixels.</param>
/// <param name="Glass">Whether the panels let the backdrop show faintly through.</param>
public sealed record BackdropSettings(string Kind, string? Colour, string? Preset, int Dim, int Blur, bool Glass);

/// <summary>The franchise's backdrop: its settings (in app_settings) and its picture (see S0015_backdrop.sql).</summary>
public static class Backdrop
{
    public const string SettingsKey = "backdrop";
    public static readonly string[] Kinds = ["default", "colour", "preset", "image", "watermark", "pattern"];
    public static readonly string[] Presets = ["aurora", "ember", "tide", "kickoff"];
    public const int MinImageDim = 40;

    /// <summary>
    /// The page shrinks a picture to 2560 pixels wide before sending it, so it is well under
    /// this; only something odd comes near it.
    /// </summary>
    public const int MaxBytes = 4 * 1024 * 1024;
    public const int MaxUploadBytes = (MaxBytes + 2) / 3 * 4 + 4096;

    public static readonly BackdropSettings Default = new("default", null, null, 0, 0, false);

    private static readonly Regex Hex = new("^#[0-9a-fA-F]{6}$", RegexOptions.None, TimeSpan.FromSeconds(1));

    public static BackdropSettings Get(SqliteConnection connection)
    {
        var json = SettingsRepository.Get(connection, SettingsKey);
        if (string.IsNullOrEmpty(json)) return Default;
        try { return JsonSerializer.Deserialize<BackdropSettings>(json, Json) is { } kept && Check(kept).Problem is null ? kept : Default; }
        catch (JsonException) { return Default; }
    }

    /// <summary>The settings as they should be kept, or what is wrong with them in words for the GM.</summary>
    public static (BackdropSettings? Settings, string? Problem) Check(BackdropSettings sent)
    {
        if (!Kinds.Contains(sent.Kind)) return (null, "That is not one of the backdrops. Choose one from the list.");
        if (sent.Kind == "colour" && (sent.Colour is null || !Hex.IsMatch(sent.Colour)))
            return (null, "Choose a colour for the glow.");
        if (sent.Kind == "preset" && (sent.Preset is null || !Presets.Contains(sent.Preset)))
            return (null, "Choose one of the presets.");
        if (sent.Dim is < 0 or > 90) return (null, "Dim goes from 0 to 90 percent.");
        if (sent.Blur is < 0 or > 20) return (null, "Blur goes from 0 to 20 pixels.");
        var dim = sent.Kind == "image" ? Math.Max(sent.Dim, MinImageDim) : sent.Dim;
        return (sent with
        {
            Colour = sent.Kind == "colour" ? sent.Colour!.ToLowerInvariant() : null,
            Preset = sent.Kind == "preset" ? sent.Preset : null,
            Dim = dim,
            Blur = sent.Kind == "image" ? sent.Blur : 0,
        }, null);
    }

    public static void Set(SqliteConnection connection, BackdropSettings settings)
        => SettingsRepository.Set(connection, SettingsKey, JsonSerializer.Serialize(settings, Json));

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---- the picture ----

    public sealed class Picture
    {
        public byte[] Image { get; set; } = [];
        public string ImageType { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public string Version => new(UpdatedAt.Where(char.IsAsciiDigit).ToArray());
    }

    public static Picture? GetPicture(SqliteConnection connection)
        => connection.QuerySingleOrDefault<Picture>(
            "SELECT image AS Image, image_type AS ImageType, updated_at AS UpdatedAt FROM server_backdrop WHERE id = 1;");

    public static string? PictureVersion(SqliteConnection connection)
        => connection.QuerySingleOrDefault<string?>("SELECT updated_at FROM server_backdrop WHERE id = 1;") is { } at
            ? new string(at.Where(char.IsAsciiDigit).ToArray())
            : null;

    /// <summary>Checks a picture sent as base64: its bytes and kind, or what is wrong in words for the GM.</summary>
    public static (byte[]? Bytes, string? Type, string? Problem) CheckPicture(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return (null, null, "The picture is missing. Choose it again.");
        var room = new byte[MaxBytes + 1];
        if (!Convert.TryFromBase64String(base64, room, out var length))
            return base64.Length > (MaxBytes + 2) / 3 * 4
                ? (null, null, "That picture is larger than 4 MB. Choose a smaller picture.")
                : (null, null, "The picture did not arrive whole. Choose it again.");
        if (length > MaxBytes) return (null, null, "That picture is larger than 4 MB. Choose a smaller picture.");
        var bytes = room.AsSpan(0, length).ToArray();
        return Branding.KindOf(bytes) is { } type
            ? (bytes, type, null)
            : (null, null, "That is not a PNG, JPG or WebP picture. Save it as one of those and try again.");
    }

    public static string SetPicture(SqliteConnection connection, byte[] image, string type, Member by)
    {
        var now = DateTime.UtcNow.ToString("O");
        connection.Execute(
            """
            INSERT INTO server_backdrop (id, image, image_type, updated_at, updated_by, updated_by_name)
            VALUES (1, @image, @type, @now, @by, @byName)
            ON CONFLICT (id) DO UPDATE SET image = excluded.image, image_type = excluded.image_type,
                updated_at = excluded.updated_at, updated_by = excluded.updated_by, updated_by_name = excluded.updated_by_name;
            """, new { image, type, now, by = by.DiscordId, byName = by.DisplayName });
        return new string(now.Where(char.IsAsciiDigit).ToArray());
    }

    public static bool RemovePicture(SqliteConnection connection)
        => connection.Execute("DELETE FROM server_backdrop WHERE id = 1;") > 0;
}

/// <summary>
/// One person's own look: light or dark, and whether they see the franchise's backdrop. Kept
/// per person in server_member_prefs under "appearance", so it follows them to every device,
/// and read by the server as it writes a page, so the page opens in the right theme with no flash.
/// </summary>
public static class Appearance
{
    public const string PrefKey = "appearance";

    /// <returns>"light" or "dark".</returns>
    public static string ThemeOf(SqliteConnection connection, string? discordId)
    {
        if (discordId is null) return "dark";
        var value = connection.ExecuteScalar<string?>(
            "SELECT value FROM server_member_prefs WHERE discord_id = @id AND pref_key = @key;", new { id = discordId, key = PrefKey });
        if (value is null) return "dark";
        try
        {
            using var json = JsonDocument.Parse(value);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("theme", out var theme) && theme.ValueKind == JsonValueKind.String
                && theme.GetString() == "light" ? "light" : "dark";
        }
        catch (JsonException) { return "dark"; }
    }

    /// <summary>The opening html tag of a page, with the person's theme on it.</summary>
    public static string HtmlTag(string theme) => $"<html lang=\"en\" data-theme=\"{(theme == "light" ? "light" : "dark")}\">";
}
