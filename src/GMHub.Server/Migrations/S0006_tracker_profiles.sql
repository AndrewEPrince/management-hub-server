-- Every Tracker Network profile the league knows for a player, read from RSC's tracker links
-- sheet. A player can have several: one per platform they have played on, and sometimes more
-- than one on the same platform.
--
-- League-wide, not the franchise's: the same for every GM, and replaced as a whole each time
-- the sheet is read. The links a GM or AGM pastes in themselves stay in server_tracker_links.
CREATE TABLE server_tracker_profiles (
    rsc_id    TEXT NOT NULL,
    platform  TEXT NOT NULL,                 -- steam, epic, psn, xbl or switch
    handle    TEXT NOT NULL COLLATE NOCASE,  -- the id on that platform, as Tracker Network shows it
    url       TEXT NOT NULL,
    PRIMARY KEY (rsc_id, platform, handle)
);
