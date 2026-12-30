-- Tryout games whose lineup was set by hand (Tryouts, Edit on a game), and that lineup.
--
-- A game here is kept as it stands: the server deals the games still to come around it and
-- never deals it again, the way it never changes a game with a score. Changing a game that has
-- no score yet puts every game of its round that has none here, so the round is kept whole (as
-- a round with a score in it is) and nobody moved to the bench is dealt into the lobby beside
-- it. "Deal again" takes a round's games off this list, which hands them back to the server.
--
-- The lineup is kept here too because the hub's own "add a player" and "remove" deal every
-- round after the last score again, the hub's way, before the server deals: the server puts
-- these back first (see Tryouts.PutBack).
--
-- Beside the hub's own tryout tables rather than in them, like server_tryout_seats.
CREATE TABLE server_tryout_fixed (
    session_id      INTEGER NOT NULL,
    rotation_number INTEGER NOT NULL,
    lobby           INTEGER NOT NULL,
    blue_seats      TEXT NOT NULL,
    orange_seats    TEXT NOT NULL,
    PRIMARY KEY (session_id, rotation_number, lobby)
);
