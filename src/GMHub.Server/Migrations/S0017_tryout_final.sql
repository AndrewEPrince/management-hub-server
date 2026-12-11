-- Which round of a tryout was last dealt as its last game (the always-in players with the
-- player they won most with). Kept so that once that game is played, or under way, it stays
-- the last game and another is not dealt after it — whatever round number it fell on.
CREATE TABLE server_tryout_final (
    session_id  INTEGER PRIMARY KEY,
    final_round INTEGER NOT NULL
);
