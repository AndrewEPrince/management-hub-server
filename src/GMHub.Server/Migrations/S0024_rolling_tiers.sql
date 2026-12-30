-- The league's Rolling Tier List, as last read (see RollingTiers.cs): the tier each player is
-- heading for next season, by RSC ID. While the Off season box is checked it is the ONLY thing
-- that says which tier a player is in for an elevated scout (see Elevated.PlayerTier): a player
-- who is not here has no tier for them, and while nothing is here nobody has.
--
-- Only the tier is kept. The sheet has MMR columns too; they are never read into anything.
-- Read on a sync while the box is checked, replaced only by a good read, and emptied when the
-- box is unchecked or the GM blanks the sheet.
CREATE TABLE server_rolling_tiers (
    rsc_id  TEXT PRIMARY KEY COLLATE NOCASE,
    tier_id INTEGER NOT NULL,
    read_at TEXT NOT NULL       -- UTC, when the server read it
);
