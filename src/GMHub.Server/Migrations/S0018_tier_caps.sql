-- Each tier's roster cap as the Tier Maker gives it ("MMR Cap"), read on a sync while the Off
-- season box is checked. The Contracts sheet's Teams tab still has the season that ended, so
-- these are put over its caps (tier_defs.cap) until the box is unchecked. A failed read keeps
-- the last good one.
CREATE TABLE server_tier_caps (
    tier_id INTEGER PRIMARY KEY,
    cap     REAL NOT NULL,
    read_at TEXT NOT NULL
);
