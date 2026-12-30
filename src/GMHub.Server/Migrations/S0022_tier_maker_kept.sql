-- The Tier Maker as last read well, kept while the Off season box is checked. A sync rebuilds
-- the pool from the Contracts sheet (the season that ended) and then puts the Tier Maker over
-- it. When that second read fails, the pool would be left as last season: last season's tiers
-- and MMR, and nobody the Tier Maker alone lists. This is put back instead.
CREATE TABLE server_tier_maker (
    rsc_id        TEXT PRIMARY KEY,
    player_name   TEXT NOT NULL,
    tier_id       INTEGER,
    base_mmr      REAL,
    effective_mmr REAL,
    keeper_round  INTEGER,
    count_round   INTEGER,
    read_at       TEXT NOT NULL
);
