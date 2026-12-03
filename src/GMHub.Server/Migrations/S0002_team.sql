-- The Team page: scout links, which tiers each scout covers, and the GM's "View as" switch.

-- A scout link the GM has handed out and nobody has used yet. Using it deletes the row, and
-- so does running out, so a link works once and only for a while. The code is kept as it is,
-- not hashed: the GM's Invites tab lists the unused links so one can be copied again or
-- deleted, and a code alone lets nobody in — whoever uses it still waits for the GM to
-- accept them.
CREATE TABLE server_invites (
    code        TEXT PRIMARY KEY,
    created_by  TEXT NOT NULL,
    created_at  TEXT NOT NULL,
    expires_at  TEXT NOT NULL
);

-- The tiers a scout covers. A scout sees, and can add, only players in these. Rows are kept
-- when a scout is made an AGM, so changing them back gives them the same tiers again.
CREATE TABLE server_scout_tiers (
    discord_id  TEXT NOT NULL,
    tier_id     INTEGER NOT NULL,
    PRIMARY KEY (discord_id, tier_id)
);

-- "View as": the GM looking at the server as an AGM or a scout would. It belongs to one
-- login, so it is cleared by logging out and never follows the GM to another browser.
-- Null, 'agm' or 'scout'. It is only ever honoured for the GM, and only ever lowers what
-- that login may do.
ALTER TABLE server_sessions ADD COLUMN view_as TEXT;
