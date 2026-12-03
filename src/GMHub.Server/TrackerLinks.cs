using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>The Tracker Network profile links the GM and AGMs have saved for players.</summary>
public static class TrackerLinks
{
    /// <summary>The only sites a saved link may point at. Exact hosts: a suffix test would
    /// admit "tracker.gg.evil.test".</summary>
    private static readonly string[] Hosts = ["rocketleague.tracker.network", "tracker.gg", "www.tracker.gg"];

    /// <summary>
    /// A pasted link, tidied, or null if it is not a Tracker Network link. This is what is
    /// later put into a page as something to click, so nothing else is let through: https
    /// only, and only those hosts.
    /// </summary>
    public static string? Clean(string? pasted)
    {
        var text = (pasted ?? "").Trim();
        if (text.Length is 0 or > 400) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!Hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;
        return uri.AbsoluteUri;
    }

    public static IReadOnlyDictionary<string, string> All(SqliteConnection connection, string franchise)
        => connection.Query<(string RscId, string Url)>(
                "SELECT rsc_id, url FROM server_tracker_links WHERE franchise_name = @franchise COLLATE NOCASE;", new { franchise })
            .ToDictionary(r => r.RscId, r => r.Url);

    /// <summary>Saves a player's link, or with null removes it.</summary>
    public static void Set(SqliteConnection connection, string franchise, string rscId, string? url, string by)
    {
        if (url is null)
        {
            connection.Execute(
                "DELETE FROM server_tracker_links WHERE franchise_name = @franchise COLLATE NOCASE AND rsc_id = @rscId;", new { franchise, rscId });
            return;
        }
        connection.Execute(
            """
            INSERT INTO server_tracker_links (franchise_name, rsc_id, url, updated_by, updated_at)
            VALUES (@franchise, @rscId, @url, @by, @now)
            ON CONFLICT (franchise_name, rsc_id) DO UPDATE
                SET url = excluded.url, updated_by = excluded.updated_by, updated_at = excluded.updated_at;
            """, new { franchise, rscId, url, by, now = DateTime.UtcNow.ToString("O") });
    }
}
