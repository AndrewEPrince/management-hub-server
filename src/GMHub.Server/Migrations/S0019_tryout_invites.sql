-- Who is invited to the next tryout (Tryouts, "Invite to next" on a player's card).
--
-- Kept beside the hub's own tryout tables rather than in them. A player is matched as on the
-- DND list: by RSC ID, or by name for someone typed in by hand; player_key holds whichever it
-- is, so nobody is invited twice.
--
-- The row goes when the player is added to a tryout session, when the invite is taken back,
-- or when they are taken off the longlist. Nothing of it is ever sent to a scout.
CREATE TABLE server_tryout_invites (
    franchise_name   TEXT    NOT NULL COLLATE NOCASE,
    player_key       TEXT    NOT NULL,   -- rsc_id, or 'name:<lowercased name>'
    rsc_id           TEXT,
    player_name      TEXT    NOT NULL,
    from_session_id  INTEGER,            -- the session whose card was pressed
    invited_by       TEXT    NOT NULL,
    invited_by_name  TEXT,
    invited_at       TEXT    NOT NULL,
    PRIMARY KEY (franchise_name, player_key)
);
