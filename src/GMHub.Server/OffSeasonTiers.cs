using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// The franchise's tiers for the season to come, as the GM sets them on the Team Builder while
/// Off season is checked. The league's Teams sheet still shows the season that ended, so a
/// franchise given a new tier has no team in it and a tier it has lost still shows.
///
/// A tier given is a team row of the server's making: every page of the hub goes by the teams
/// table, so from then on the tier is there to shortlist, try out and scout for, like any
/// other. A tier taken away is hidden, not deleted (its team has last season's results hanging
/// off it): it is left out of the server's own lists (<see cref="Team.FranchiseTiers"/>) and
/// out of the hub's replies (<see cref="Hide"/>). Both are forgotten when Off season is
/// unchecked, when the sheets say which tiers the franchise has.
/// </summary>
public static class OffSeasonTiers
{
    public const int LongestName = 40;

    public sealed class TierState
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public bool On { get; set; }
        public string? TeamName { get; set; }
        public string? How { get; set; }
    }

    private static long? FranchiseId(SqliteConnection connection, SqliteTransaction? tx = null)
        => SettingsRepository.Get(connection, Setup.FranchiseKey) is { Length: > 0 } franchise
            ? connection.QuerySingleOrDefault<long?>(
                "SELECT franchise_id FROM franchises WHERE franchise_name = @franchise COLLATE NOCASE;", new { franchise }, tx)
            : null;

    /// <summary>The tiers left out of the franchise's pages. None unless Off season is checked.</summary>
    public static IReadOnlySet<long> Hidden(SqliteConnection connection)
        => OffSeason.IsOn(connection)
            ? connection.Query<long>("SELECT tier_id FROM server_offseason_tiers WHERE how = 'hidden';").ToHashSet()
            : new HashSet<long>();

    /// <summary>Every tier of the league, and whether the franchise has it as things stand.</summary>
    public static object State(SqliteConnection connection, bool mayChange = false)
    {
        var offSeason = OffSeason.IsOn(connection);
        var franchise = FranchiseId(connection);
        var tiers = connection.Query<TierState>(
            """
            SELECT t.tier_id AS Id, t.name AS Name,
                   CASE WHEN tm.team_id IS NOT NULL AND TRIM(COALESCE(tm.name, '')) <> '' AND COALESCE(o.how, '') <> 'hidden' THEN 1 ELSE 0 END AS "On",
                   tm.name AS TeamName, o.how AS How
            FROM tiers t
            LEFT JOIN teams tm ON tm.tier_id = t.tier_id AND tm.franchise_id = @franchise
            LEFT JOIN server_offseason_tiers o ON o.tier_id = t.tier_id AND @offSeason
            ORDER BY t.rank_order;
            """, new { franchise, offSeason }).ToList();
        return new { offSeason, mayChange, franchise = SettingsRepository.Get(connection, Setup.FranchiseKey), tiers };
    }

    /// <summary>Gives the franchise a tier or takes one away.</summary>
    /// <returns>Why it could not be done, or null.</returns>
    public static string? Set(SqliteConnection connection, long tierId, bool on, string? teamName)
    {
        if (!OffSeason.IsOn(connection))
            return "Tiers are changed here only while Off season is checked. In season they come from the league's sheets.";
        using var tx = connection.BeginTransaction();
        if (FranchiseId(connection, tx) is not { } franchise) return "Pick your franchise in Settings first.";
        if (connection.ExecuteScalar<long>("SELECT COUNT(*) FROM tiers WHERE tier_id = @tierId;", new { tierId }, tx) == 0)
            return "That is not one of the league's tiers.";

        var team = connection.QuerySingleOrDefault<(long? Id, string? Name)>(
            "SELECT team_id, name FROM teams WHERE franchise_id = @franchise AND tier_id = @tierId;", new { franchise, tierId }, tx);
        var how = connection.QuerySingleOrDefault<string?>(
            "SELECT how FROM server_offseason_tiers WHERE tier_id = @tierId;", new { tierId }, tx);
        var real = team.Id is not null && !string.IsNullOrWhiteSpace(team.Name);
        var now = DateTime.UtcNow.ToString("O");

        if (on)
        {
            if (real)
            {
                // Its team is there already: only a hiding to undo.
                if (how == "hidden") connection.Execute("DELETE FROM server_offseason_tiers WHERE tier_id = @tierId;", new { tierId }, tx);
            }
            else
            {
                var name = (teamName ?? "").Trim();
                if (name.Length == 0) return "Give the team its name.";
                if (name.Length > LongestName) return $"A team's name is {LongestName} characters at most.";
                connection.Execute(
                    """
                    INSERT INTO teams (franchise_id, tier_id, name) VALUES (@franchise, @tierId, @name)
                    ON CONFLICT(franchise_id, tier_id) DO UPDATE SET name = excluded.name;
                    """, new { franchise, tierId, name }, tx);
                connection.Execute(
                    """
                    INSERT INTO server_offseason_tiers (tier_id, how, team_name, set_at) VALUES (@tierId, 'added', @name, @now)
                    ON CONFLICT(tier_id) DO UPDATE SET how = 'added', team_name = excluded.team_name, set_at = excluded.set_at;
                    """, new { tierId, name, now }, tx);
            }
        }
        else if (team.Id is { } teamId)
        {
            // A team the server made, with nothing yet hanging off it, goes as it came.
            // Anything else is the league's, or has been written to since: hidden.
            if (how == "added" && !InUse(connection, tx, teamId))
            {
                connection.Execute("DELETE FROM teams WHERE team_id = @teamId;", new { teamId }, tx);
                connection.Execute("DELETE FROM server_offseason_tiers WHERE tier_id = @tierId;", new { tierId }, tx);
            }
            else
                connection.Execute(
                    """
                    INSERT INTO server_offseason_tiers (tier_id, how, team_name, set_at) VALUES (@tierId, 'hidden', NULL, @now)
                    ON CONFLICT(tier_id) DO UPDATE SET how = 'hidden', set_at = excluded.set_at;
                    """, new { tierId, now }, tx);
        }
        tx.Commit();
        return null;
    }

    /// <summary>Whether any row of any table points at the team: every table that names
    /// teams as a foreign key is asked, so one added later is not missed.</summary>
    private static bool InUse(SqliteConnection connection, SqliteTransaction tx, long teamId)
    {
        var tables = connection.Query<string>("SELECT name FROM sqlite_master WHERE type = 'table' AND name <> 'teams';", transaction: tx).ToList();
        foreach (var table in tables)
        {
            var quoted = "\"" + table.Replace("\"", "\"\"") + "\"";
            foreach (var key in connection.Query($"PRAGMA foreign_key_list({quoted});", transaction: tx))
            {
                if (!string.Equals((string)key.table, "teams", StringComparison.OrdinalIgnoreCase)) continue;
                var column = "\"" + ((string)key.from).Replace("\"", "\"\"") + "\"";
                if (connection.ExecuteScalar<long>($"SELECT COUNT(*) FROM {quoted} WHERE {column} = @teamId;", new { teamId }, tx) > 0) return true;
            }
        }
        return false;
    }

    /// <summary>Out of the off season. What was hidden shows again; a team the server made
    /// stays if anything has been written to it (the league's sheet has it by now), and goes
    /// if nothing has.</summary>
    public static void Forget(SqliteConnection connection, SqliteTransaction tx)
    {
        if (FranchiseId(connection, tx) is { } franchise)
            foreach (var tierId in connection.Query<long>("SELECT tier_id FROM server_offseason_tiers WHERE how = 'added';", transaction: tx).ToList())
            {
                var teamId = connection.QuerySingleOrDefault<long?>(
                    "SELECT team_id FROM teams WHERE franchise_id = @franchise AND tier_id = @tierId;", new { franchise, tierId }, tx);
                if (teamId is { } id && !InUse(connection, tx, id))
                    connection.Execute("DELETE FROM teams WHERE team_id = @id;", new { id }, tx);
            }
        connection.Execute("DELETE FROM server_offseason_tiers;", transaction: tx);
    }

    /// <summary>
    /// One of the hub's replies without the hidden tiers: every reply that lists the
    /// franchise's tiers does it as "tiers" (Tryouts, Draft, Trade Board) or "view.tiers" (the
    /// Team Builder and Current Rosters), each with its "tierId". The reply is handed back
    /// untouched when nothing is hidden, which is nearly always.
    /// </summary>
    public static object? Hide(SqliteConnection connection, object? result, JsonSerializerOptions json)
    {
        var hidden = Hidden(connection);
        if (hidden.Count == 0 || result is null) return result;
        if (JsonSerializer.SerializeToNode(result, json) is not JsonObject reply) return result;

        var changed = false;
        foreach (var list in new[] { reply["tiers"], (reply["view"] as JsonObject)?["tiers"] })
        {
            if (list is not JsonArray tiers) continue;
            var kept = tiers.Where(t => !(t is JsonObject o && o["tierId"] is JsonValue v && v.TryGetValue<long>(out var id) && hidden.Contains(id))).ToList();
            if (kept.Count == tiers.Count) continue;
            tiers.Clear();
            foreach (var tier in kept) tiers.Add(tier);
            changed = true;
        }
        return changed ? reply : result;
    }
}
