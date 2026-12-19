-- Who is on a scout's own list, and how they got there.
--
-- A scout's page no longer shows every longlist player in their tiers. It starts empty and
-- holds the players the scout added by searching, the players the GM or an AGM assigned to
-- them, and every player they have already rated or written a note on.
--
--   own      : the scout added them by search, or has worked on them
--   assigned : the GM or an AGM gave them to this scout ("Assign scout" on a longlist card)
--
-- Both can hold for one player at once, hence 'how' in the key. A player a scout has rated or
-- noted is on their list whether or not a row is here (that is read from scout_ratings), so
-- nothing rated before this file is hidden by it, and nothing here is ever needed to find a
-- scout's work. An older server ignores this table and shows scouts their whole tiers again.
--
-- Who assigned is kept by name for the page (a Discord id is never sent to a browser) and by
-- id for the record.
CREATE TABLE server_scout_players (
    entry_id    INTEGER NOT NULL,
    discord_id  TEXT    NOT NULL,
    how         TEXT    NOT NULL CHECK (how IN ('own', 'assigned')),
    by_id       TEXT,
    by_name     TEXT,
    added_at    TEXT    NOT NULL,
    PRIMARY KEY (entry_id, discord_id, how)
);

CREATE INDEX idx_scout_players_member ON server_scout_players(discord_id);

-- A row belongs to one longlist card and one member, and goes when either goes. Done by
-- triggers so that every way of removing them takes these too: the hub's own code deletes a
-- card by hand (see S0014). Taking a tier away from a scout deletes nothing here: the scout
-- stops seeing the player, as they do every player outside their tiers, and sees them again
-- if the tier is given back.
CREATE TRIGGER IF NOT EXISTS trg_scout_players_entry_gone AFTER DELETE ON longlist_entries
BEGIN
    DELETE FROM server_scout_players WHERE entry_id = OLD.entry_id;
END;

CREATE TRIGGER IF NOT EXISTS trg_scout_players_member_gone AFTER DELETE ON server_members
BEGIN
    DELETE FROM server_scout_players WHERE discord_id = OLD.discord_id;
END;
