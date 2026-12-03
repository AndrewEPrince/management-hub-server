-- A note on a player, kept with the franchise's current rosters.
--
-- One note per player, shared by the GM and AGMs: whoever opens Current Rosters sees and can
-- change the same text. Keyed by the league's own player id, so the note follows the player
-- if they are renamed or moved to another of the franchise's teams. Scouts never see these.
CREATE TABLE server_roster_notes (
    franchise_name  TEXT NOT NULL,
    rsc_id          TEXT NOT NULL,
    note            TEXT NOT NULL,
    updated_by      TEXT NOT NULL,
    updated_at      TEXT NOT NULL,
    PRIMARY KEY (franchise_name, rsc_id)
);
