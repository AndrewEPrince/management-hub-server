-- The schedule of a season that has ended, kept as it was (see OffSeason.KeepFixtures).
--
-- The hub saves the schedule sheet under the season the Contracts sheet names. In the off
-- season that is still the season that ended, so once the GM points Settings at next season's
-- schedule, its match days are saved under the old season's name, over the old season's own.
-- The Season screen shows a season's schedule from here when it is kept, so the season that
-- ended still shows its own.
--
-- Copied once per season, when the off season begins, and never changed or emptied after:
-- a season that has ended keeps its schedule.
CREATE TABLE server_season_fixtures (
    season        TEXT    NOT NULL,
    tier          TEXT    NOT NULL,
    tier_num      INTEGER,
    conference    TEXT,
    match_day     TEXT    NOT NULL,
    match_day_num INTEGER,
    is_preseason  INTEGER NOT NULL DEFAULT 0,
    played_on     TEXT,
    team          TEXT    NOT NULL,
    opponent      TEXT    NOT NULL,
    kept_at       TEXT    NOT NULL
);
CREATE INDEX ix_server_season_fixtures ON server_season_fixtures (season, team);

-- A server already in the off season keeps its season's schedule now, before a sync can save
-- next season's over it. (The same copy as OffSeason.KeepFixtures.)
INSERT INTO server_season_fixtures
    (season, tier, tier_num, conference, match_day, match_day_num, is_preseason, played_on, team, opponent, kept_at)
SELECT f.season, f.tier, f.tier_num, f.conference, f.match_day, f.match_day_num, f.is_preseason, f.played_on,
       f.team, f.opponent, strftime('%Y-%m-%dT%H:%M:%SZ', 'now')
FROM season_fixtures f
WHERE f.season = (SELECT season FROM server_offseason_baseline LIMIT 1)
  AND NOT EXISTS (SELECT 1 FROM season_fixtures g
                  WHERE g.season = f.season
                    AND g.played_on > substr((SELECT MIN(taken_at) FROM server_offseason_baseline), 1, 10));
