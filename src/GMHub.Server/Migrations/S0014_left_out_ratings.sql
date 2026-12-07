-- Scout ratings the GM or an AGM has left out of a longlist player's scores.
--
-- A left-out rating stops counting: it leaves the player's averages (as typed and adjusted),
-- the Roster Planner's scouting scores, and the measure of that scout's habits. It stays on
-- the player, with the scout's name, numbers and note, so everyone on management can see the
-- scout rated them. The scout is never told: their own row in scout_ratings is not touched,
-- which is why the mark lives here, beside it, and not in it.
--
-- One row per left-out (entry, scout). The five numbers are a snapshot taken when it was left
-- out, so the page can say when the scout has changed them since. Who left it out is kept by
-- name for the page (a Discord id is never sent to a browser) and by id for the record.
CREATE TABLE server_left_out_ratings (
    entry_id          INTEGER NOT NULL,
    scout             TEXT    NOT NULL,
    possession        INTEGER,
    def_rotations     INTEGER,
    off_rotations     INTEGER,
    personality       INTEGER,
    decision_making   INTEGER,
    reason            TEXT,
    left_out_by       TEXT    NOT NULL,
    left_out_by_name  TEXT,
    left_out_at       TEXT    NOT NULL,
    PRIMARY KEY (entry_id, scout)
);

-- A mark belongs to one longlist card and one scout's rating on it. When either goes, the
-- mark goes with it, so a player put back on the longlist, or rated again from scratch, starts
-- counted. Done by triggers so that every way of removing them (the hub's own code included,
-- which deletes by hand) takes the mark too. They sit on the hub's tables, not this file's, so
-- they are made only if they are not there already.
CREATE TRIGGER IF NOT EXISTS trg_left_out_entry_gone AFTER DELETE ON longlist_entries
BEGIN
    DELETE FROM server_left_out_ratings WHERE entry_id = OLD.entry_id;
END;

CREATE TRIGGER IF NOT EXISTS trg_left_out_rating_gone AFTER DELETE ON scout_ratings
BEGIN
    DELETE FROM server_left_out_ratings WHERE entry_id = OLD.entry_id AND scout = OLD.scout;
END;

-- A rating handed to another scout key (the hub's "claim what you rated before signing in")
-- is no longer the rating that was left out.
CREATE TRIGGER IF NOT EXISTS trg_left_out_rating_moved AFTER UPDATE OF entry_id, scout ON scout_ratings
WHEN OLD.entry_id <> NEW.entry_id OR OLD.scout <> NEW.scout
BEGIN
    DELETE FROM server_left_out_ratings WHERE entry_id = OLD.entry_id AND scout = OLD.scout;
END;
