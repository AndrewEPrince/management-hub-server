using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>Where the server reads what a release said about itself. A seam, so tests never ask GitHub.</summary>
public interface IReleaseNotes
{
    /// <summary>The release body for a version, "" for a release with none, or null when it could not be read.</summary>
    Task<string?> NotesForAsync(string version, CancellationToken ct = default);
}

/// <summary>The body of this server's own release on GitHub, found by its tag.</summary>
public sealed class GitHubReleaseNotes : IReleaseNotes
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GMHub", "1.0"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    public async Task<string?> NotesForAsync(string version, CancellationToken ct = default)
    {
        try
        {
            using var response = await Http.GetAsync(
                $"https://api.github.com/repos/{GitHubReleases.Repo}/releases/tags/v{version}", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return json.RootElement.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        }
        catch (Exception)
        {
            return null;   // offline, or GitHub is slow: asked again next time
        }
    }
}

/// <summary>
/// The "What's new" card a GM or AGM sees the first time they open the server after it has
/// moved to a new release. Which release each person last saw is kept per person, so it is
/// shown once to each of them, on whichever device they open first; "Got it" puts it away.
/// </summary>
public static class WhatsNew
{
    /// <summary>The per-person preference holding the version last put away: {"version":"0.0.9"}.</summary>
    public const string PrefKey = "whatsnew";

    /// <summary>The release notes are asked of GitHub once per release, then kept here.</summary>
    public static string CacheKey(string version) => $"release_notes_v{version}";

    /// <summary>
    /// The part of a release's notes worth a card: the "New since" and "Fixed" sections. The
    /// rest (how to update, how to run it, the signing thumbprint) is for someone installing by
    /// hand, not for a manager who has just opened the page.
    /// </summary>
    public static string Trim(string body)
    {
        var kept = new StringBuilder();
        var keeping = false;
        var sawHeading = false;
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith('#'))
            {
                sawHeading = true;
                var heading = line.TrimStart('#').Trim();
                keeping = heading.StartsWith("New", StringComparison.OrdinalIgnoreCase)
                    || heading.StartsWith("Fixed", StringComparison.OrdinalIgnoreCase)
                    || heading.StartsWith("Changed", StringComparison.OrdinalIgnoreCase);
                if (keeping) kept.Append("### ").Append(heading).Append('\n');
                continue;
            }
            if (keeping) kept.Append(line).Append('\n');
        }
        // Notes written without headings are shown as they are, minus the standing footer.
        if (!sawHeading)
            return string.Join('\n', body.Replace("\r\n", "\n").Split('\n')
                .Where(l => !l.StartsWith("Built against", StringComparison.OrdinalIgnoreCase))).Trim();
        return kept.ToString().Trim();
    }

    /// <summary>The trimmed notes for a version, from the cache or (once) from the feed; null when neither has them.</summary>
    public static async Task<string?> NotesAsync(SqliteConnection connection, IReleaseNotes feed, string version, CancellationToken ct = default)
    {
        var cached = connection.ExecuteScalar<string?>("SELECT value FROM app_settings WHERE key = @key;", new { key = CacheKey(version) });
        if (cached is not null) return cached;
        var body = await feed.NotesForAsync(version, ct);
        if (body is null) return null;
        var trimmed = Trim(body);
        connection.Execute(
            "INSERT INTO app_settings (key, value) VALUES (@key, @value) ON CONFLICT (key) DO UPDATE SET value = excluded.value;",
            new { key = CacheKey(version), value = trimmed });
        return trimmed;
    }

    /// <summary>The version this person last put away, or null when they have never seen the card.</summary>
    public static string? SeenVersion(SqliteConnection connection, string discordId)
    {
        var value = connection.ExecuteScalar<string?>(
            "SELECT value FROM server_member_prefs WHERE discord_id = @id AND pref_key = @key;", new { id = discordId, key = PrefKey });
        if (value is null) return null;
        try
        {
            using var json = JsonDocument.Parse(value);
            return json.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    public static void MarkSeen(SqliteConnection connection, string discordId, string version)
    {
        connection.Execute(
            """
            INSERT INTO server_member_prefs (discord_id, pref_key, value, updated_at) VALUES (@id, @key, @value, @now)
            ON CONFLICT (discord_id, pref_key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
            """,
            new { id = discordId, key = PrefKey, value = JsonSerializer.Serialize(new { version }), now = DateTime.UtcNow.ToString("O") });
    }
}
