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

    /// <summary>
    /// An elevated scout (see <see cref="Server.Elevated"/>). Never stored as a role: the
    /// member's row says 'scout' with its elevated mark set, and is read as this only through
    /// <see cref="RoleSql"/>, while the GM has the role switched on.
    /// </summary>
    public const string Elevated = "elevated";

    /// <summary>
    /// The role a member row stands for, as SQL: 'elevated' for a scout marked elevated while
    /// the role is switched on in Settings, and otherwise the role column as it is. Every read
    /// of a member's role goes through this, so there is one place that decides who is an
    /// elevated scout, and switching the role off makes each of them a scout in every check at
    /// once. A read that forgets to use it sees a scout, who is let into nothing.
    /// </summary>
    /// <param name="alias">The alias server_members has in the query, with its dot ("m."), or nothing.</param>
    public static string RoleSql(string alias = "")
        => $"CASE WHEN {alias}role = 'scout' AND {alias}elevated = 1"
            + $" AND (SELECT value FROM app_settings WHERE key = '{Server.Elevated.EnabledKey}') = 'true'"
            + $" THEN '{Elevated}' ELSE {alias}role END";

    /// <summary>How long a login lasts without being used. It is pushed out on every use, so
    /// someone who opens the page now and then never has to log in again.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(180);

    /// <summary>
    /// Whether this person is the GM or an active AGM, by the role they are acting in. This is
    /// the test for everything that is "for the GM and AGMs": it names who is let in, so a
    /// role added later (an elevated scout was the first) is turned away until something is
    /// opened for it by name, rather than let in for not being a scout.
    /// </summary>
    public static bool IsStaff([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Member? member) => member is { IsActive: true, Role: Gm or Agm };

    private static readonly string Columns =
        // RealRole too: a member read by id is nobody's "View as", and one left without it
        // would look like one (see Member.IsViewingAs).
        $"discord_id AS DiscordId, display_name AS DisplayName, {RoleSql()} AS Role, {RoleSql()} AS RealRole, status AS Status";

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
        return IsStaff(ReadSession(connection, Hash(token), DateTime.UtcNow));
    }

    /// <summary>
    /// Who a login is, right now, for the hub's own live events (see <see cref="LiveUpdates"/>):
    /// the GM or an active AGM, an elevated scout, or nobody who hears any. By the role it is
    /// acting in, like <see cref="IsStaffSession"/>, and only reads.
    /// </summary>
    public static LiveAudience AudienceOfSession(SqliteConnection connection, string? token)
    {
        if (string.IsNullOrEmpty(token)) return LiveAudience.None;
        var member = ReadSession(connection, Hash(token), DateTime.UtcNow);
        return IsStaff(member) ? LiveAudience.Staff
            : Server.Elevated.Is(member) ? LiveAudience.Elevated
            : LiveAudience.None;
    }

    private static Member? ReadSession(SqliteConnection connection, string hash, DateTime now)
    {
        var member = connection.QuerySingleOrDefault<Member>(
            $"""
            SELECT m.discord_id AS DiscordId, m.display_name AS DisplayName, {RoleSql("m.")} AS Role, m.status AS Status,
                   s.view_as AS ViewAs
            FROM server_sessions s JOIN server_members m ON m.discord_id = s.discord_id
            WHERE s.token_hash = @hash AND s.expires_at > @now;
            """, new { hash, now = now.ToString("O") });
        if (member is null) return null;

        // "View as" is honoured for the GM alone and can only step down. Anything else in the
        // column — left over from a role change, or put there by hand — is ignored. So is
        // "elevated" once that role has been switched off: the GM is the GM again.
        member.RealRole = member.Role;
        if (member.IsOwner && MayViewAs(connection, member.ViewAs)) member.Role = member.ViewAs!;
        else member.ViewAs = null;
        return member;
    }

    /// <summary>The roles the GM can look as: an AGM, a scout, and an elevated scout while
    /// that role is switched on.</summary>
    public static bool MayViewAs(SqliteConnection connection, string? role)
        => role is Agm or Scout || (role == Elevated && Server.Elevated.IsOn(connection));

    /// <summary>Sets or clears "View as" on one login. The caller checks it is the GM's.</summary>
    public static void SetViewAs(SqliteConnection connection, string? token, string? role)
    {
        if (string.IsNullOrEmpty(token)) return;
        connection.Execute(
            "UPDATE server_sessions SET view_as = @role WHERE token_hash = @hash;",
            new { role = MayViewAs(connection, role) ? role : null, hash = Hash(token) });
    }

    public static void EndSession(SqliteConnection connection, string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        connection.Execute("DELETE FROM server_sessions WHERE token_hash = @hash;", new { hash = Hash(token) });
    }

    private static string Hash(string token)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
