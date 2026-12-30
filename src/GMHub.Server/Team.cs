using System.Security.Cryptography;
using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>A member as the Team page lists them.</summary>
public sealed class TeamMember
{
    public string DiscordId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = "";
    public string Status { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string? LastSeen { get; set; }
}

public sealed class Invite
{
    public string Code { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
}

public sealed class TierChoice
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>
/// The Team page's rules: scout links, accepting people, roles, and which tiers a scout covers.
///
/// Everything here takes the action as already permitted. Who may do what is decided once, at
/// the endpoint, from the caller's role.
/// </summary>
public static class Team
{
    /// <summary>How long an unused scout link lasts before the server deletes it.
    /// A placeholder: the GM has not settled the number yet.</summary>
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromHours(48);

    // No 0/O, 1/I/L: a code read out or retyped should not have look-alikes in it.
    private const string CodeAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    // ---- scout links ----

    /// <summary>Makes a new single-use link code and remembers it.</summary>
    public static Invite CreateInvite(SqliteConnection connection, string createdBy)
    {
        PurgeExpiredInvites(connection);
        var chars = new char[8];
        for (var i = 0; i < chars.Length; i++) chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        var invite = new Invite
        {
            Code = $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}",
            CreatedAt = DateTime.UtcNow.ToString("O"),
            ExpiresAt = (DateTime.UtcNow + InviteLifetime).ToString("O"),
        };
        connection.Execute(
            "INSERT INTO server_invites (code, created_by, created_at, expires_at) VALUES (@Code, @createdBy, @CreatedAt, @ExpiresAt);",
            new { invite.Code, createdBy, invite.CreatedAt, invite.ExpiresAt });
        return invite;
    }

    public static IReadOnlyList<Invite> Invites(SqliteConnection connection)
    {
        PurgeExpiredInvites(connection);
        return connection.Query<Invite>(
            "SELECT code AS Code, created_at AS CreatedAt, expires_at AS ExpiresAt FROM server_invites ORDER BY created_at DESC;").ToList();
    }

    public static bool InviteIsGood(SqliteConnection connection, string? code)
        => !string.IsNullOrWhiteSpace(code) && connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM server_invites WHERE code = @code AND expires_at > @now;",
            new { code = Normalise(code), now = DateTime.UtcNow.ToString("O") }) > 0;

    public static bool DeleteInvite(SqliteConnection connection, string code)
        => connection.Execute("DELETE FROM server_invites WHERE code = @code;", new { code = Normalise(code) }) > 0;

    /// <summary>
    /// Uses a scout link: the person becomes a member waiting for the GM, and the link is gone.
    ///
    /// The delete is what claims the link. Two people opening the same link at the same moment
    /// both try it, and only one delete removes a row — so only one of them joins.
    /// </summary>
    /// <returns>False when the link is unknown, used or has run out.</returns>
    public static bool Join(SqliteConnection connection, string? code, string discordId, string displayName)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var now = DateTime.UtcNow.ToString("O");
        using var tx = connection.BeginTransaction();
        var claimed = connection.Execute(
            "DELETE FROM server_invites WHERE code = @code AND expires_at > @now;",
            new { code = Normalise(code), now }, tx) > 0;
        if (claimed)
        {
            connection.Execute(
                """
                INSERT INTO server_members (discord_id, display_name, role, status, created_at)
                VALUES (@discordId, @displayName, 'scout', 'pending', @now)
                ON CONFLICT (discord_id) DO NOTHING;
                """, new { discordId, displayName, now }, tx);
        }
        tx.Commit();
        return claimed;
    }

    private static void PurgeExpiredInvites(SqliteConnection connection)
        => connection.Execute("DELETE FROM server_invites WHERE expires_at <= @now;", new { now = DateTime.UtcNow.ToString("O") });

    private static string Normalise(string code) => code.Trim().ToUpperInvariant();

    // ---- members ----

    /// <summary>Everyone, with when each was last seen. GM first, then AGMs, then elevated
    /// scouts, then scouts; inside a role, in the order they joined, so changing one person's
    /// role moves only them.</summary>
    public static IReadOnlyList<TeamMember> Everyone(SqliteConnection connection)
        => connection.Query<TeamMember>(
            $"""
            SELECT DiscordId, DisplayName, Role, Status, CreatedAt, LastSeen
            FROM (SELECT m.discord_id AS DiscordId, m.display_name AS DisplayName, {Members.RoleSql("m.")} AS Role,
                         m.status AS Status, m.created_at AS CreatedAt, m.accepted_at AS AcceptedAt,
                         (SELECT MAX(s.last_used_at) FROM server_sessions s WHERE s.discord_id = m.discord_id) AS LastSeen
                  FROM server_members m)
            ORDER BY CASE Role WHEN 'gm' THEN 0 WHEN 'agm' THEN 1 WHEN '{Members.Elevated}' THEN 2 ELSE 3 END,
                     COALESCE(AcceptedAt, CreatedAt), DiscordId;
            """).ToList();

    /// <summary>Lets a waiting person in. They join as a scout with no tiers.</summary>
    public static bool Accept(SqliteConnection connection, string discordId)
        => connection.Execute(
            "UPDATE server_members SET status = 'active', accepted_at = @now WHERE discord_id = @discordId AND status = 'pending';",
            new { discordId, now = DateTime.UtcNow.ToString("O") }) > 0;

    /// <summary>Turns a waiting person away, or removes a member. Their logins end at once.
    /// The GM can never be removed this way.</summary>
    public static bool Remove(SqliteConnection connection, string discordId)
    {
        using var tx = connection.BeginTransaction();
        var removed = connection.Execute(
            "DELETE FROM server_members WHERE discord_id = @discordId AND role <> 'gm';", new { discordId }, tx) > 0;
        if (removed)
        {
            connection.Execute("DELETE FROM server_sessions WHERE discord_id = @discordId;", new { discordId }, tx);
            connection.Execute("DELETE FROM server_scout_tiers WHERE discord_id = @discordId;", new { discordId }, tx);
        }
        tx.Commit();
        return removed;
    }

    /// <summary>
    /// Makes an active member an AGM, a scout or an elevated scout. Never touches the GM, and
    /// never makes one. Their tiers are left alone whichever it is.
    ///
    /// An elevated scout is stored as a scout with a mark (see <see cref="Members.RoleSql"/>),
    /// and can be made only while the GM has the role switched on. Nobody assigns players to
    /// one: they work the longlist in the hub, not a list on the scouts' page. So the players
    /// they had been assigned are taken back as they are made one, rather than left as
    /// assignments to someone "Assign scout" no longer lists.
    /// </summary>
    public static bool SetRole(SqliteConnection connection, string discordId, string role)
    {
        var elevated = role == Members.Elevated;
        if (!(role is Members.Agm or Members.Scout || (elevated && Elevated.IsOn(connection)))) return false;

        using var tx = connection.BeginTransaction();
        var changed = connection.Execute(
            "UPDATE server_members SET role = @stored, elevated = @mark WHERE discord_id = @discordId AND role <> 'gm' AND status = 'active';",
            new { discordId, stored = elevated ? Members.Scout : role, mark = elevated ? 1 : 0 }, tx) > 0;
        if (changed && elevated)
            connection.Execute(
                "DELETE FROM server_scout_players WHERE discord_id = @discordId AND how = 'assigned';", new { discordId }, tx);
        tx.Commit();
        return changed;
    }

    // ---- tiers ----

    /// <summary>The tiers the GM's own franchise has a team in, highest first. These are the
    /// only tiers a scout can be given.</summary>
    public static IReadOnlyList<TierChoice> FranchiseTiers(SqliteConnection connection)
    {
        var franchise = SettingsRepository.Get(connection, Setup.FranchiseKey);
        if (string.IsNullOrWhiteSpace(franchise)) return [];
        // A tier the GM has taken from the franchise for the season to come (see OffSeasonTiers).
        var hidden = OffSeasonTiers.Hidden(connection);

        var fromTeams = connection.Query<TierChoice>(
            """
            SELECT t.tier_id AS Id, t.name AS Name
            FROM teams tm
            JOIN franchises f ON f.franchise_id = tm.franchise_id
            JOIN tiers t ON t.tier_id = tm.tier_id
            WHERE f.franchise_name = @franchise COLLATE NOCASE
            ORDER BY t.rank_order;
            """, new { franchise }).Where(t => !hidden.Contains(t.Id)).ToList();
        if (fromTeams.Count > 0) return fromTeams;

        // Before the team list has been read, the franchise's own players still say which
        // tiers it plays in.
        return connection.Query<TierChoice>(
            """
            SELECT DISTINCT t.tier_id AS Id, t.name AS Name
            FROM player_pool p JOIN tiers t ON t.tier_id = p.tier_id
            WHERE p.franchise_name = @franchise COLLATE NOCASE
            ORDER BY t.rank_order;
            """, new { franchise }).Where(t => !hidden.Contains(t.Id)).ToList();
    }

    /// <summary>Tier ids per member, for everyone who has any.</summary>
    public static ILookup<string, long> AssignedTiers(SqliteConnection connection)
        => connection.Query<(string DiscordId, long TierId)>(
                "SELECT discord_id, tier_id FROM server_scout_tiers;")
            .ToLookup(r => r.DiscordId, r => r.TierId);

    /// <summary>The tiers one scout covers, by name, highest first. Only tiers the franchise
    /// still has a team in count: one it has dropped is not shown to the scout.</summary>
    public static IReadOnlyList<TierChoice> TiersFor(SqliteConnection connection, string discordId)
    {
        var assigned = connection.Query<long>(
            "SELECT tier_id FROM server_scout_tiers WHERE discord_id = @discordId;", new { discordId }).ToHashSet();
        return FranchiseTiers(connection).Where(t => assigned.Contains(t.Id)).ToList();
    }

    /// <summary>Turns one tier on or off for a member. Only one of the franchise's own tiers
    /// can be turned on.</summary>
    public static bool SetTier(SqliteConnection connection, string discordId, long tierId, bool on)
    {
        if (!on)
        {
            connection.Execute(
                "DELETE FROM server_scout_tiers WHERE discord_id = @discordId AND tier_id = @tierId;", new { discordId, tierId });
            return true;
        }
        if (FranchiseTiers(connection).All(t => t.Id != tierId)) return false;
        connection.Execute(
            "INSERT INTO server_scout_tiers (discord_id, tier_id) VALUES (@discordId, @tierId) ON CONFLICT DO NOTHING;",
            new { discordId, tierId });
        return true;
    }
}
