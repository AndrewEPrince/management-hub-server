using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>Settable properties, not a positional record: SQLite hands values back in its own
/// types and Dapper cannot bind those to a constructor.</summary>
public sealed class Member
{
    public string DiscordId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = "";
    public string Status { get; set; } = "";

    /// <summary>Set only on a member read from a login: what that login asked to be shown as.</summary>
    public string? ViewAs { get; set; }

    /// <summary>The role this person really holds. <see cref="Role"/> is what every check in
    /// the server reads, and for a GM using "View as" it is the lower role being looked at —
    /// so the GM is held to exactly the limits a real AGM or scout is, by the same code, with
    /// nothing to remember at each check. Only the switch itself reads this.</summary>
    public string RealRole { get; set; } = "";

    public bool IsActive => Status == Members.Active;
    public bool IsOwner => Role == Members.Gm && IsActive;
    public bool IsRealOwner => RealRole == Members.Gm && IsActive;
    public bool IsViewingAs => RealRole != Role;
}

/// <summary>Who may use the server, and the logins they hold.</summary>
public static class Members
{
    public const string Gm = "gm", Agm = "agm", Scout = "scout";
    public const string Pending = "pending", Active = "active";

    /// <summary>How long a login lasts without being used. It is pushed out on every use, so
    /// someone who opens the page now and then never has to log in again.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(180);

    private const string Columns =
        "discord_id AS DiscordId, display_name AS DisplayName, role AS Role, status AS Status";

    public static Member? Owner(SqliteConnection connection)
        => connection.QuerySingleOrDefault<Member>(
            $"SELECT {Columns} FROM server_members WHERE role = 'gm';");

    public static Member? Find(SqliteConnection connection, string discordId)
        => connection.QuerySingleOrDefault<Member>(
            $"SELECT {Columns} FROM server_members WHERE discord_id = @discordId;", new { discordId });

    /// <summary>
    /// Makes this person the owner, if the server does not have one. There is no setup code:
    /// whoever completes sign-in first on a fresh server owns it.
    /// </summary>
    /// <returns>False when the server already has an owner — including when two people race
    /// to be first, where the unique index on the GM role turns the second insert away.</returns>
    public static bool TryClaimOwnership(SqliteConnection connection, string discordId, string displayName)
    {
        var now = DateTime.UtcNow.ToString("O");
        return connection.Execute(
            """
            INSERT INTO server_members (discord_id, display_name, role, status, created_at, accepted_at)
            SELECT @discordId, @displayName, 'gm', 'active', @now, @now
            WHERE NOT EXISTS (SELECT 1 FROM server_members WHERE role = 'gm')
            ON CONFLICT DO NOTHING;
            """, new { discordId, displayName, now }) > 0;
    }

    /// <summary>Keeps the name shown for a member in step with their Discord name.</summary>
    public static void Rename(SqliteConnection connection, string discordId, string displayName)
        => connection.Execute(
            "UPDATE server_members SET display_name = @displayName WHERE discord_id = @discordId;",
            new { discordId, displayName });

    // ---- logins ----

    /// <summary>Starts a login and returns its token. The token is shown to the caller once
    /// and never stored; only its hash is kept.</summary>
    public static string StartSession(SqliteConnection connection, string discordId, string client)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var now = DateTime.UtcNow;
        connection.Execute(
            """
            INSERT INTO server_sessions (token_hash, discord_id, client, created_at, last_used_at, expires_at)
            VALUES (@hash, @discordId, @client, @now, @now, @expires);
            """,
            new { hash = Hash(token), discordId, client, now = now.ToString("O"), expires = (now + SessionLifetime).ToString("O") });
        return token;
    }

    /// <summary>The member a token belongs to, or null if it is unknown or has run out. A
    /// good token has its expiry pushed out.</summary>
    public static Member? FromSession(SqliteConnection connection, string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = Hash(token);
        var now = DateTime.UtcNow;

        var member = ReadSession(connection, hash, now);
        if (member is null) return null;

        connection.Execute(
            "UPDATE server_sessions SET last_used_at = @now, expires_at = @expires WHERE token_hash = @hash;",
            new { hash, now = now.ToString("O"), expires = (now + SessionLifetime).ToString("O") });
        return member;
    }

    /// <summary>
    /// Whether a login is, right now, the GM's or an active AGM's by the role it is acting in: a
    /// GM using "View as" to look as a scout is a scout here. Only reads; the login's expiry is
    /// not pushed out, so an open page that merely listens does not keep a login alive.
    /// </summary>
    public static bool IsStaffSession(SqliteConnection connection, string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        return ReadSession(connection, Hash(token), DateTime.UtcNow) is { IsActive: true, Role: Gm or Agm };
    }

    private static Member? ReadSession(SqliteConnection connection, string hash, DateTime now)
    {
        var member = connection.QuerySingleOrDefault<Member>(
            $"""
            SELECT m.discord_id AS DiscordId, m.display_name AS DisplayName, m.role AS Role, m.status AS Status,
                   s.view_as AS ViewAs
            FROM server_sessions s JOIN server_members m ON m.discord_id = s.discord_id
            WHERE s.token_hash = @hash AND s.expires_at > @now;
            """, new { hash, now = now.ToString("O") });
        if (member is null) return null;

        // "View as" is honoured for the GM alone and can only step down. Anything else in the
        // column — left over from a role change, or put there by hand — is ignored.
        member.RealRole = member.Role;
        if (member.IsOwner && member.ViewAs is Agm or Scout) member.Role = member.ViewAs;
        else member.ViewAs = null;
        return member;
    }

    /// <summary>Sets or clears "View as" on one login. The caller checks it is the GM's.</summary>
    public static void SetViewAs(SqliteConnection connection, string? token, string? role)
    {
        if (string.IsNullOrEmpty(token)) return;
        connection.Execute(
            "UPDATE server_sessions SET view_as = @role WHERE token_hash = @hash;",
            new { role = role is Agm or Scout ? role : null, hash = Hash(token) });
    }

    public static void EndSession(SqliteConnection connection, string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        connection.Execute("DELETE FROM server_sessions WHERE token_hash = @hash;", new { hash = Hash(token) });
    }

    private static string Hash(string token)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
