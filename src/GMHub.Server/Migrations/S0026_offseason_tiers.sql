-- Tiers the GM has given their franchise, or taken from it, for the season to come (Team
-- Builder, Off season tiers).
--
-- The hub knows a franchise's tiers by its teams, and those come from the league's Teams
-- sheet, which shows the season that ended until the new one starts. A franchise given a new
-- tier has no team in it there, so nothing can be shortlisted, tried out or scouted for it.
--
-- 'added':  the server made the team row itself (the hub's sync never deletes one, and gives
--           it the league's own name once the sheet has it).
-- 'hidden': the franchise's team in that tier is left out of every page while Off season is
--           checked. Nothing of it is deleted.
--
-- Forgotten when Off season is unchecked: the sheets are right again by then.
CREATE TABLE server_offseason_tiers (
    tier_id   INTEGER PRIMARY KEY,
    how       TEXT NOT NULL CHECK (how IN ('added', 'hidden')),
    team_name TEXT,
    set_at    TEXT NOT NULL
);
