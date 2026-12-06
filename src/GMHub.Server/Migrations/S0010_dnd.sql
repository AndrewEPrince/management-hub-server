-- The DND list: players the franchise will not draft, each with the reason why.
--
-- Marking someone DND (on the longlist, at a tryout, or on the DND list itself) puts them
-- here. While they are here they are left off the longlist (their card, and every scout's
-- ratings on it, are kept, so taking them off brings it all back) and scouts cannot find,
-- add or rate them: to a scout they are a player outside their tiers.
--
-- A player is matched by RSC ID, or by name for someone typed in by hand; player_key holds
-- whichever it is, so the same player is never on the list twice. Taking someone off marks
-- the row, so the page's Undo can put them back.
CREATE TABLE server_dnd (
    dnd_id           INTEGER PRIMARY KEY AUTOINCREMENT,
    franchise_name   TEXT    NOT NULL COLLATE NOCASE,
    player_key       TEXT    NOT NULL,
    rsc_id           TEXT,
    player_name      TEXT    NOT NULL,
    reason           TEXT    NOT NULL,
    added_from       TEXT    NOT NULL,   -- longlist | tryout | dnd
    from_detail      TEXT,               -- the tryout session's name, for one marked at a tryout
    created_by       TEXT    NOT NULL,
    created_by_name  TEXT,
    created_at       TEXT    NOT NULL,
    updated_by       TEXT,
    updated_by_name  TEXT,
    updated_at       TEXT,
    removed_at       TEXT
);
CREATE UNIQUE INDEX ix_server_dnd_player ON server_dnd (franchise_name, player_key);
