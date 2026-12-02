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

    public bool IsActive => Status == Members.Active;
    public bool IsOwner => Role == Members.Gm && IsActive;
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

        var member = connection.QuerySingleOrDefault<Member>(
            $"""
            SELECT m.discord_id AS DiscordId, m.display_name AS DisplayName, m.role AS Role, m.status AS Status
            FROM server_sessions s JOIN server_members m ON m.discord_id = s.discord_id
            WHERE s.token_hash = @hash AND s.expires_at > @now;
            """, new { hash, now = now.ToString("O") });
        if (member is null) return null;

        connection.Execute(
            "UPDATE server_sessions SET last_used_at = @now, expires_at = @expires WHERE token_hash = @hash;",
            new { hash, now = now.ToString("O"), expires = (now + SessionLifetime).ToString("O") });
        return member;
    }

    public static void EndSession(SqliteConnection connection, string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        connection.Execute("DELETE FROM server_sessions WHERE token_hash = @hash;", new { hash = Hash(token) });
    }

    private static string Hash(string token)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
