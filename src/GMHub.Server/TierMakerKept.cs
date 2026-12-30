using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// The Tier Maker as last read well (server_tier_maker), kept while the Off season box is
/// checked.
///
/// A sync rebuilds the pool from the Contracts sheet, which in the off season still shows the
/// season that ended, and then puts the Tier Maker over it: next season's tier, MMR and keeper
/// round, and the players only the Tier Maker lists. When the Tier Maker cannot be read (Google
/// turns reads away when too many are made in a minute), the pool would be left as last season
/// until a later sync: players in last season's tier with last season's MMR, and anyone not on
/// the Contracts sheet gone. The last good read is put back instead.
///
/// The draft page's quick read of the Contracts tab writes last season's tier over the pool's
/// too, which <see cref="PutTiersBack"/> undoes.
/// </summary>
public static class TierMakerKept
{
    /// <summary>Keeps what the Tier Maker has just put on the pool. Only after a good read: then
    /// every pool row with an effective MMR is the Tier Maker's own.</summary>
    public static void Keep(SqliteConnection connection, SqliteTransaction tx)
    {
        if (!AppliedToPool(connection, tx)) return;
        connection.Execute("DELETE FROM server_tier_maker;", transaction: tx);
        connection.Execute(
            """
            INSERT INTO server_tier_maker
                (rsc_id, player_name, tier_id, base_mmr, effective_mmr, keeper_round, count_round, read_at)
            SELECT rsc_id, player_name, tier_id, base_mmr, effective_mmr, keeper_round, count_round, @now
            FROM player_pool WHERE effective_mmr IS NOT NULL;
            """, new { now = DateTime.UtcNow.ToString("O") }, tx);
    }

    /// <summary>
    /// Puts the last good read on a pool the Tier Maker has not been put on, the way the sync
    /// would have: its tier, MMR and keeper round over each player's, and the players it alone
    /// lists added. Changes nothing when the pool already has the Tier Maker on it, or when
    /// nothing has been kept.
    /// </summary>
    /// <returns>Whether it was put back.</returns>
    public static bool PutBack(SqliteConnection connection, SqliteTransaction tx)
    {
        if (AppliedToPool(connection, tx) || ReadAt(connection, tx) is null) return false;
        connection.Execute(
            """
            INSERT INTO player_pool
                (rsc_id, player_name, tier_id, base_mmr, effective_mmr, current_mmr, keeper_round,
                 count_round, is_captain, synced_at)
            SELECT k.rsc_id, k.player_name, k.tier_id, k.base_mmr, k.effective_mmr, k.effective_mmr, k.keeper_round,
                   k.count_round, 0, COALESCE((SELECT MAX(synced_at) FROM player_pool), k.read_at)
            FROM server_tier_maker k
            WHERE true
            ON CONFLICT(rsc_id) DO UPDATE SET
                keeper_round  = excluded.keeper_round,
                count_round   = excluded.count_round,
                effective_mmr = excluded.effective_mmr,
                current_mmr   = COALESCE(excluded.effective_mmr, player_pool.current_mmr),
                tier_id       = COALESCE(excluded.tier_id, player_pool.tier_id),
                base_mmr      = COALESCE(excluded.base_mmr, player_pool.base_mmr);
            """, transaction: tx);
        return true;
    }

    /// <summary>Puts each player's tier back as the Tier Maker had it, after something has
    /// written the Contracts sheet's over it.</summary>
    public static void PutTiersBack(SqliteConnection connection, SqliteTransaction? tx = null)
        => connection.Execute(
            """
            UPDATE player_pool
            SET tier_id = (SELECT k.tier_id FROM server_tier_maker k WHERE k.rsc_id = player_pool.rsc_id)
            WHERE EXISTS (SELECT 1 FROM server_tier_maker k
                          WHERE k.rsc_id = player_pool.rsc_id AND k.tier_id IS NOT NULL
                            AND k.tier_id IS NOT player_pool.tier_id);
            """, transaction: tx);

    /// <summary>When the kept read was taken, or null when nothing is kept.</summary>
    public static DateTime? ReadAt(SqliteConnection connection, SqliteTransaction? tx = null)
        => connection.ExecuteScalar<string?>("SELECT MAX(read_at) FROM server_tier_maker;", transaction: tx) is { } at
           && DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.RoundtripKind, out var read)
            ? read.ToUniversalTime() : null;

    public static void Forget(SqliteConnection connection, SqliteTransaction? tx = null)
        => connection.Execute("DELETE FROM server_tier_maker;", transaction: tx);

    /// <summary>The Contracts sheet gives nobody an effective MMR, so any in the pool is the
    /// Tier Maker's.</summary>
    private static bool AppliedToPool(SqliteConnection connection, SqliteTransaction tx)
        => connection.ExecuteScalar<long>("SELECT COUNT(*) FROM player_pool WHERE effective_mmr IS NOT NULL;", transaction: tx) > 0;
}
