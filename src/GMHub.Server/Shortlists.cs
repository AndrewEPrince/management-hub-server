using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// Taking a player off a shortlist, the server's way.
///
/// The hub closes the gap with one <c>UPDATE … SET rank = rank - 1</c>. SQLite checks the
/// "one player per rank" index row by row and walks the rows in the order they were added, not
/// by rank, so once anyone has been dragged up the list the shift lands a player on a rank
/// still held by the next one, and the removal fails ("UNIQUE constraint failed:
/// shortlist_entries.rank"). Here the players below move up one at a time, from the top: each
/// lands on the rank the one before it has just left.
/// </summary>
public static class Shortlists
{
    public static void Remove(SqliteConnection connection, long entryId)
    {
        using var tx = connection.BeginTransaction();
        var row = connection.QuerySingleOrDefault<(string FranchiseName, long TierId, long Rank)>(
            "SELECT franchise_name, tier_id, rank FROM shortlist_entries WHERE entry_id = @entryId;",
            new { entryId }, tx);
        if (row.FranchiseName is null) return;

        connection.Execute("DELETE FROM shortlist_entries WHERE entry_id = @entryId;", new { entryId }, tx);

        var below = connection.Query<(long EntryId, long Rank)>(
            """
            SELECT entry_id, rank FROM shortlist_entries
            WHERE franchise_name = @fn AND tier_id = @tid AND rank > @rank
            ORDER BY rank;
            """,
            new { fn = row.FranchiseName, tid = row.TierId, rank = row.Rank }, tx).ToList();
        foreach (var (id, rank) in below)
            connection.Execute("UPDATE shortlist_entries SET rank = @rank WHERE entry_id = @id;",
                new { rank = rank - 1, id }, tx);

        tx.Commit();
    }
}
