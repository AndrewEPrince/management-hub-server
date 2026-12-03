using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>The notes the GM and AGMs keep on their own players, on the Current Rosters screen.</summary>
public static class RosterNotes
{
    public const int MaxLength = 4000;

    /// <summary>Every note for the franchise, by player id.</summary>
    public static IReadOnlyDictionary<string, string> All(SqliteConnection connection, string franchise)
        => connection.Query<(string RscId, string Note)>(
                "SELECT rsc_id, note FROM server_roster_notes WHERE franchise_name = @franchise COLLATE NOCASE;",
                new { franchise })
            .ToDictionary(r => r.RscId, r => r.Note);

    /// <summary>Sets a player's note. An empty note removes it, so a cleared box leaves nothing behind.</summary>
    public static void Set(SqliteConnection connection, string franchise, string rscId, string? note, string by)
    {
        note = (note ?? "").Trim();
        if (note.Length == 0)
        {
            connection.Execute(
                "DELETE FROM server_roster_notes WHERE franchise_name = @franchise COLLATE NOCASE AND rsc_id = @rscId;",
                new { franchise, rscId });
            return;
        }
        connection.Execute(
            """
            INSERT INTO server_roster_notes (franchise_name, rsc_id, note, updated_by, updated_at)
            VALUES (@franchise, @rscId, @note, @by, @now)
            ON CONFLICT (franchise_name, rsc_id) DO UPDATE
                SET note = excluded.note, updated_by = excluded.updated_by, updated_at = excluded.updated_at;
            """, new { franchise, rscId, note, by, now = DateTime.UtcNow.ToString("O") });
    }
}
