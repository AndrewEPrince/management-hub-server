-- Every signed player's contract as the Contracts sheet showed it when the off season began
-- (see OffSeason.cs): the season that had just ended.
--
-- It is what makes the off season safe to apply again and again. The pool is rebuilt from the
-- sheet on every sync, and the league's sheet changes during the off season (signings, the
-- draft), so a player is only counted down while their row still matches this one: a contract
-- signed since is left as the sheet has it. It is also how the GM still sees who was on their
-- roster with an expiring contract (contract_length 1 here) after the off season has made them
-- free agents.
--
-- Every franchise's, so changing which franchise the server plans for needs no new sync.
-- Taken once, on the first good sync after the Off season box is checked; emptied when it is
-- unchecked.
CREATE TABLE server_offseason_baseline (
    rsc_id          TEXT PRIMARY KEY,
    season          TEXT NOT NULL,     -- the season the sheet described: the one that ended
    franchise_name  TEXT NOT NULL,
    team_name       TEXT,
    contract_status TEXT,              -- Rostered, Inactive Reserve, AGM IR
    contract_length INTEGER NOT NULL,
    is_captain      INTEGER NOT NULL DEFAULT 0,
    player_name     TEXT NOT NULL,
    tier_id         INTEGER,
    mmr             REAL,              -- their MMR then, for anyone later left out of the pool
    taken_at        TEXT NOT NULL
);
