-- Who is left out of a tryout for now, and who is always in it (Tryouts, on each player's card).
--
-- Kept beside the hub's own tryout tables rather than in them: the desktop hub's tables stay
-- as the hub made them. A player with no row here is in the tryout and not always in it.
--
-- Left out is not removed: the player stays on the session with their notes and record, and
-- the games they played keep them. They are just not dealt into the games still to come until
-- they are brought back.
CREATE TABLE server_tryout_seats (
    session_id  INTEGER NOT NULL,
    seat        INTEGER NOT NULL,
    left_out    INTEGER NOT NULL DEFAULT 0,
    always_in   INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (session_id, seat)
);
