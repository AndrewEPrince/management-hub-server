-- How one person likes a screen laid out: which columns the Players spreadsheet shows and in
-- what order, and the presets they have saved. One row per person per kind of preference.
--
-- These belong to the person, not the franchise: dragging a column on your own screen must
-- not rearrange anybody else's. The value is the page's own JSON, kept as text; the server
-- checks only that it is JSON of a sensible size and hands it back unchanged.
CREATE TABLE server_member_prefs (
    discord_id  TEXT NOT NULL,
    pref_key    TEXT NOT NULL,
    value       TEXT NOT NULL,
    updated_at  TEXT NOT NULL,
    PRIMARY KEY (discord_id, pref_key)
);
