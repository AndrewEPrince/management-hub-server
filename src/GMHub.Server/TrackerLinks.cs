using Dapper;
using GMHub.Data.Repositories;
using GMHub.Sync;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>One Tracker Network profile: which platform it is on, the player's id there, and
/// the address to open.</summary>
public sealed record TrackerProfile(string Platform, string Handle, string Url);

/// <summary>
/// Tracker Network profile links for players. Two sources: RSC's tracker links sheet, read by
/// the sync and the same for every GM, and the links the GM and AGMs paste in themselves.
/// </summary>
public static class TrackerLinks
{
    /// <summary>RSC's tracker links sheet. It never moves, so it is not one of the sheets a GM
    /// is asked for.</summary>
    public const string SheetId = "1WVQEfU1DuFMm4s4XUXKI6mdU7k54c8OmdHvjLlDTWX0";

    /// <summary>The tab with one row per link: RSC ID, player name, link.</summary>
    public const string SheetTab = "Link List";

    /// <summary>When the sheet was last read. It changes slowly, so once a day is plenty — a
    /// sync every few minutes need not read sixteen thousand rows each time.</summary>
    public const string ReadAtKey = "tracker_sheet_read_utc";

    public static readonly TimeSpan ReadEvery = TimeSpan.FromHours(24);

    /// <summary>The only sites a saved link may point at. Exact hosts: a suffix test would
    /// admit "tracker.gg.evil.test".</summary>
    private static readonly string[] Hosts = ["rocketleague.tracker.network", "tracker.gg", "www.tracker.gg"];

    /// <summary>The platform names Tracker Network uses now, from the older or looser spellings
    /// found in links.</summary>
    private static readonly Dictionary<string, string> Platforms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["steam"] = "steam", ["epic"] = "epic",
        ["psn"] = "psn", ["ps"] = "psn", ["ps4"] = "psn", ["ps5"] = "psn",
        ["xbl"] = "xbl", ["xbox"] = "xbl",
        ["switch"] = "switch",
    };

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

    /// <summary>
    /// The platform and player id in a Tracker Network link, with the link rebuilt in the one
    /// form the site uses today. Null for anything that is not a profile link.
    /// </summary>
    /// <remarks>Links come as <c>/rocket-league/profile/steam/7656…/overview</c>, the older
    /// <c>/profile/ps/name</c>, with spaces escaped or not, and with stray spaces at the end.
    /// Two spellings of the same profile come out the same, so a player is not listed twice.</remarks>
    public static TrackerProfile? Profile(string? link)
    {
        var cleaned = Clean(link);
        if (cleaned is null) return null;

        var parts = new Uri(cleaned).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.FindIndex(parts, p => p.Equals("profile", StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at + 2 >= parts.Length) return null;
        if (!Platforms.TryGetValue(parts[at + 1], out var platform)) return null;

        var handle = Uri.UnescapeDataString(parts[at + 2]).Trim();
        if (handle.Length is 0 or > 100) return null;

        var url = $"https://rocketleague.tracker.network/rocket-league/profile/{platform}/{Uri.EscapeDataString(handle)}/overview";
        return new TrackerProfile(platform, handle, url);
    }

    // ---- the GM's and AGMs' own links ----

    public static string? Saved(SqliteConnection connection, string franchise, string rscId)
        => connection.ExecuteScalar<string?>(
            "SELECT url FROM server_tracker_links WHERE franchise_name = @franchise COLLATE NOCASE AND rsc_id = @rscId;",
            new { franchise, rscId });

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

    // ---- RSC's sheet ----

    /// <summary>Every profile the sheet has for a player, in the order the sheet lists them.</summary>
    public static IReadOnlyList<TrackerProfile> FromSheet(SqliteConnection connection, string rscId)
        => connection.Query<TrackerProfile>(
                "SELECT platform, handle, url FROM server_tracker_profiles WHERE rsc_id = @rscId COLLATE NOCASE ORDER BY rowid;", new { rscId })
            .ToList();

    /// <summary>Whether the sheet is due to be read again.</summary>
    public static bool SheetDue(SqliteConnection connection, DateTime nowUtc)
    {
        var last = SettingsRepository.Get(connection, ReadAtKey);
        return last is null
            || !DateTime.TryParse(last, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            || nowUtc - at.ToUniversalTime() >= ReadEvery;
    }

    /// <summary>Reads the sheet and replaces what was held from it.</summary>
    /// <returns>How many profiles are now held.</returns>
    public static async Task<int> ReadSheetAsync(ISheetsClient sheets, string connectionString, CancellationToken ct = default)
    {
        var grid = await sheets.GetValuesAsync(SheetId, $"'{SheetTab}'", ct);
        var rows = Rows(grid);

        // A sheet that came back empty or reshaped is not a reason to forget every link.
        if (rows.Count == 0) throw new InvalidOperationException($"The '{SheetTab}' tab had no tracker links in it.");

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using (var tx = connection.BeginTransaction())
        {
            connection.Execute("DELETE FROM server_tracker_profiles;", transaction: tx);
            connection.Execute(
                "INSERT OR IGNORE INTO server_tracker_profiles (rsc_id, platform, handle, url) VALUES (@RscId, @Platform, @Handle, @Url);",
                rows.Select(r => new { r.RscId, r.Profile.Platform, r.Profile.Handle, r.Profile.Url }), tx);
            tx.Commit();
        }
        SettingsRepository.Set(connection, ReadAtKey, DateTime.UtcNow.ToString("O"));
        return connection.ExecuteScalar<int>("SELECT COUNT(*) FROM server_tracker_profiles;");
    }

    /// <summary>The usable rows of the tab: columns found by their header names rather than by
    /// position, skipping any link that is not a Tracker Network profile.</summary>
    public static IReadOnlyList<(string RscId, TrackerProfile Profile)> Rows(IReadOnlyList<IReadOnlyList<string>> grid)
    {
        if (grid.Count == 0) return [];
        var header = grid[0].Select(h => h.Replace(" ", "")).ToList();
        int Column(params string[] names) => header.FindIndex(h => names.Contains(h, StringComparer.OrdinalIgnoreCase));
        var idAt = Column("RSCID");
        var linkAt = Column("Link", "TrackerLink");
        if (idAt < 0 || linkAt < 0) return [];

        var found = new List<(string, TrackerProfile)>();
        foreach (var row in grid.Skip(1))
        {
            var id = idAt < row.Count ? row[idAt].Trim() : "";
            var profile = linkAt < row.Count ? Profile(row[linkAt]) : null;
            if (id.Length > 0 && profile is not null) found.Add((id, profile));
        }
        return found;
    }
}
