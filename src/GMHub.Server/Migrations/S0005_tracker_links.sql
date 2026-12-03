-- A player's Tracker Network profile link, kept by the franchise.
--
-- The league's sheets do not carry these, so the GM and AGMs paste one in for a player they
-- care about and it is there for all of them from then on. One link per player. Keyed by the
-- league's own player id, like the roster notes. Scouts never see or set them.
CREATE TABLE server_tracker_links (
    franchise_name  TEXT NOT NULL,
    rsc_id          TEXT NOT NULL,
    url             TEXT NOT NULL,
    updated_by      TEXT NOT NULL,
    updated_at      TEXT NOT NULL,
    PRIMARY KEY (franchise_name, rsc_id)
);
