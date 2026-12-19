-- The scouting criteria: what scouts rate a longlist player on, chosen by the GM (Settings >
-- Scouting). Until now there were always five, fixed in the hub's code and stored as five
-- columns of its scout_ratings table.
--
-- The original five stay exactly where they are: their ratings are still the hub's columns,
-- and hub_column says which column each one is. Nothing that was rated is moved or rewritten
-- by this file. A criterion the GM adds has no column to live in, so its ratings go in
-- server_scout_scores, one row per scout per player per criterion.
--
-- A criterion the GM removes is only put aside (archived_at set): it leaves every page and
-- every number, and its ratings stay, so it can be brought back whole. Its key is never used
-- again, by it or by anything else.
CREATE TABLE server_scout_criteria (
    key              TEXT PRIMARY KEY,   -- the five hub keys, or 'c_' and eight hex digits
    label            TEXT    NOT NULL,
    short            TEXT    NOT NULL,
    position         INTEGER NOT NULL,
    hub_column       TEXT,               -- the scout_ratings column of an original; else NULL
    archived_at      TEXT,
    archived_by_name TEXT,
    created_at       TEXT    NOT NULL,
    updated_at       TEXT
);

INSERT INTO server_scout_criteria (key, label, short, position, hub_column, created_at) VALUES
    ('possession',     'Possession',          'POS', 0, 'possession',      datetime('now')),
    ('defRotations',   'Defensive rotations', 'DEF', 1, 'def_rotations',   datetime('now')),
    ('offRotations',   'Offensive rotations', 'OFF', 2, 'off_rotations',   datetime('now')),
    ('personality',    'Personality',         'PER', 3, 'personality',     datetime('now')),
    ('decisionMaking', 'Decision making',     'DEC', 4, 'decision_making', datetime('now'));

-- Ratings in the criteria the GM added. A scout who has one always has a scout_ratings row
-- for that player too (the server makes it), so there is still one sheet per scout per player
-- and everything hung on that sheet (its note, when it was rated, leaving it out) still works.
CREATE TABLE server_scout_scores (
    entry_id    INTEGER NOT NULL,
    scout       TEXT    NOT NULL,
    criterion   TEXT    NOT NULL,
    value       INTEGER NOT NULL CHECK (value BETWEEN 1 AND 10),
    updated_at  TEXT    NOT NULL,
    PRIMARY KEY (entry_id, scout, criterion)
);

CREATE INDEX idx_scout_scores_criterion ON server_scout_scores(criterion);

-- These ratings belong to a scout's sheet on a longlist card and go when either goes, the
-- same way the left-out marks do (see S0014), so that every way of removing them takes these
-- too: the hub's own code deletes by hand.
CREATE TRIGGER IF NOT EXISTS trg_scout_scores_rating_gone AFTER DELETE ON scout_ratings
BEGIN
    DELETE FROM server_scout_scores WHERE entry_id = OLD.entry_id AND scout = OLD.scout;
END;

CREATE TRIGGER IF NOT EXISTS trg_scout_scores_entry_gone AFTER DELETE ON longlist_entries
BEGIN
    DELETE FROM server_scout_scores WHERE entry_id = OLD.entry_id;
END;

-- A sheet handed to another scout key (the hub's "claim what you rated before signing in")
-- takes its added ratings with it.
CREATE TRIGGER IF NOT EXISTS trg_scout_scores_rating_moved AFTER UPDATE OF entry_id, scout ON scout_ratings
WHEN OLD.entry_id <> NEW.entry_id OR OLD.scout <> NEW.scout
BEGIN
    UPDATE OR IGNORE server_scout_scores SET entry_id = NEW.entry_id, scout = NEW.scout
    WHERE entry_id = OLD.entry_id AND scout = OLD.scout;
END;

-- A left-out rating's numbers as they were, by criterion key: {"possession": 7, "c_1a2b3c4d": 4}.
-- The five columns beside it are still written, so an older server still reads the mark; a
-- mark made before this file has no snapshot here and is read from those columns.
ALTER TABLE server_left_out_ratings ADD COLUMN snapshot TEXT;

-- The one thing here that cannot be undone is "Delete for good" on a removed criterion. What
-- it deleted is written down first: the criterion and every rating it held, as JSON
-- ([{"entryId": 1, "scout": "…", "value": 7}]). No page reads this; it is there so the
-- ratings can be put back by hand if a delete turns out to have been a mistake.
CREATE TABLE server_scout_criteria_trash (
    trash_id        INTEGER PRIMARY KEY AUTOINCREMENT,
    key             TEXT NOT NULL,
    label           TEXT NOT NULL,
    short           TEXT NOT NULL,
    hub_column      TEXT,
    deleted_at      TEXT NOT NULL,
    deleted_by_name TEXT,
    ratings_json    TEXT NOT NULL
);
