-- The league's Active Roster Status sheet, as last read (see RosterStatus.cs): each player's
-- roster status during the off season, while the Contracts sheet still shows the season that
-- ended. Read only while the Off season box is checked, and emptied when it is unchecked.
--
-- Kept rather than read straight into the pool, so the off season can be put back without the
-- network (after the draft page's quick read), and so a failed read keeps the last good one.
CREATE TABLE server_roster_status (
    rsc_id      TEXT PRIMARY KEY COLLATE NOCASE,
    player_name TEXT NOT NULL,
    status      TEXT NOT NULL       -- in the hub's own spelling where it has one (see RosterStatus.Map)
);

-- When the rows above were read, and what the sheet itself said about them. One row at most.
CREATE TABLE server_roster_status_read (
    id           INTEGER PRIMARY KEY CHECK (id = 1),
    read_at      TEXT NOT NULL,     -- UTC, when the server read it
    last_updated TEXT,              -- the sheet's own "Last Updated:" note, as written
    season       TEXT,              -- the sheet's own "Season:" note, as written
    players      INTEGER NOT NULL
);
