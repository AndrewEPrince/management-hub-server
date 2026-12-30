using System.Text.RegularExpressions;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>One of the league sheets the server reads.</summary>
/// <param name="Key">The setting it is stored under — the same key the desktop hub uses, so
/// the hub's sync code finds it without translation.</param>
/// <param name="IsFolder">A Drive folder of season sheets rather than a single spreadsheet.</param>
/// <param name="Required">Whether setup can finish without it.</param>
/// <param name="Default">The sheet used while the setting has never been set, or null for none.
/// Blanking the setting turns it off.</param>
public sealed record SheetLink(string Key, string Label, string Hint, bool IsFolder, bool Required, string? Default = null)
{
    /// <summary>What it is set to, or its default when it has never been set.</summary>
    public string? Value(SqliteConnection connection)
        => SettingsRepository.Get(connection, Key) ?? Default;
}

/// <summary>
/// The sheets a GM is asked for during setup, and turning what they paste into an id.
/// </summary>
public static partial class SheetLinks
{
    /// <summary>
    /// In the order the wizard asks. The four required ones are what a sync cannot run without:
    /// who is signed where, the tiering, the season stats, and the draft picks. The rest add
    /// something when present and are simply skipped when not.
    /// </summary>
    public static readonly IReadOnlyList<SheetLink> All =
    [
        new("sheet_contracts", "Contracts", "Franchises, teams and contracts — who is signed where", false, true),
        new("sheet_tiermaker", "Tier Maker", "Keeper rounds, MMR and the teams in each tier", false, true),
        new("sheet_sbv_folder", "SBV Folder", "The Drive Folder of SBV sheets — one stats sheet per season", true, true),
        new("sheet_draftboard", "Draft Board", "This season's draft picks", false, true),
        new("sheet_schedule", "Season schedule", "Every match day's fixtures and dates", false, false),
        new("sheet_rpv_folder", "RPV Folder", "The Drive Folder of RPV sheets — demos and accolades", true, false),
        new("sheet_members", "Master Member Sheet", "RSC ID to Discord ID, so messages can ping players", false, false),
        new("sheet_futures", "Future Draft Picks Sheet", "Next season's future-pick trades", false, false),
        new(RosterStatus.SheetKey, "Active Roster Status", "Each player's roster status. Read only while Off season is checked", false, false,
            RosterStatus.LeagueSheet),
        new(RollingTiers.SheetKey, "Rolling Tier List", "The tier each player is heading for, for elevated scouts. Read only while Off season is checked", false, false,
            RollingTiers.LeagueSheet),
    ];

    public static SheetLink? Find(string key) => All.FirstOrDefault(s => s.Key == key);

    /// <summary>
    /// The id inside whatever was pasted: a full Sheets or Drive link, or the bare id.
    /// Null when it is neither, so a typo is reported instead of being sent to Google.
    /// </summary>
    public static string? ParseId(string? pasted)
    {
        var text = (pasted ?? "").Trim();
        if (text.Length == 0) return null;

        // docs.google.com/spreadsheets/d/<id>/edit…   drive.google.com/drive/folders/<id>
        // drive.google.com/open?id=<id>
        var inLink = LinkId().Match(text);
        if (inLink.Success) return inLink.Groups[1].Value;

        // Anything else that still looks like a link is one we do not understand.
        if (text.Contains('/') || text.Contains(' ')) return null;

        return BareId().IsMatch(text) ? text : null;
    }

    [GeneratedRegex(@"(?:/d/|/folders/|[?&]id=)([A-Za-z0-9_-]{20,})")]
    private static partial Regex LinkId();

    // Google ids are long and use only these characters; the floor keeps a stray word out.
    [GeneratedRegex(@"^[A-Za-z0-9_-]{20,}$")]
    private static partial Regex BareId();
}
