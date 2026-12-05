using GMHub.App;
using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// The answer to the hub's "season.schedule": one team's season — its schedule, its results and
/// its squad. The hub's own answer, with two differences, so the Season screen shows the season
/// it is asked for:
/// <list type="bullet">
/// <item>In the off season the pool looks like next season (see <see cref="OffSeason"/>), and
/// the hub reads the current season's squads from the pool. So the season that just ended
/// shows its squads as they were (<see cref="OffSeason.SquadThen"/>). Current Rosters asks for
/// the squads as they are now (<c>now</c>), and gets the pool's.</item>
/// <item>The schedule is the chosen season's own. A season that has ended keeps the one it had
/// (<see cref="OffSeason.KeepFixtures"/>): in the off season the hub saves next season's
/// schedule under the old season's name. Otherwise it is the chosen season's when the server
/// holds it, where the hub always gives the newest it holds. A season with no schedule held
/// still gets the newest, as in the hub: during preseason, who a team plays next.</item>
/// </list>
/// </summary>
public static class SeasonSchedule
{
    public sealed record Answer(
        IReadOnlyList<StandingsRepository.ScheduleView> Matches,
        string? FixtureSeason,
        IReadOnlyList<FixtureRow> Fixtures,
        IReadOnlyList<StandingsRepository.TeamPlayerRow> Players,
        string Today);

    public static Answer For(SqliteConnection connection, string season, string tier, string team, bool now)
    {
        // A season that has ended keeps its own schedule, whatever has been saved under its name
        // since (see OffSeason.KeepFixtures).
        string? fixtureSeason = season;
        var fixtures = OffSeason.KeptFixtures(connection, season, team);
        if (fixtures is null)
        {
            var held = SeasonFixtureRepository.Seasons(connection);
            fixtureSeason = held.FirstOrDefault(s => string.Equals(s, season, StringComparison.OrdinalIgnoreCase))
                ?? held.FirstOrDefault();
            fixtures = fixtureSeason is null ? [] : SeasonFixtureRepository.ForTeam(connection, fixtureSeason, team);
        }

        var players = (now ? null : OffSeason.SquadThen(connection, season, team))
            ?? StandingsRepository.TeamPlayers(connection, season, team, AppConfig.SeasonOn(connection));

        return new Answer(
            StandingsRepository.Schedule(connection, season, tier, team),
            fixtureSeason,
            fixtures,
            players,
            DateTime.Now.ToString("yyyy-MM-dd"));
    }
}
