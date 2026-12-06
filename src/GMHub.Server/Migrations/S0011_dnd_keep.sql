-- The DND list, kept whole.
--
-- 1. A player added on the DND list itself may already have a longlist card that says Draft or
--    Sign, with Priority. Marking them DND changes the card, so what it said is kept here and
--    put back when they are taken off (or the add is undone).
ALTER TABLE server_dnd ADD COLUMN prev_designation TEXT;
ALTER TABLE server_dnd ADD COLUMN prev_priority INTEGER;

-- 2. Players marked DND before the list existed (on a longlist card, or at a tryout) go on it
--    now, so they leave the longlist and scouts lose them, as for anyone marked since. There
--    was no reason asked for then, so the list says so; it can be changed on the list.
INSERT OR IGNORE INTO server_dnd (franchise_name, player_key, rsc_id, player_name, reason, added_from,
                                  created_by, created_at)
SELECT le.franchise_name,
       COALESCE(NULLIF(trim(le.rsc_id), ''), 'name:' || lower(trim(le.player_name))),
       NULLIF(trim(le.rsc_id), ''), trim(le.player_name),
       'Marked DND before the list kept reasons.', 'longlist',
       '', le.created_at
FROM longlist_entries le
WHERE le.designation = 'dnd'
  AND NOT EXISTS (SELECT 1 FROM server_dnd d
                  WHERE d.franchise_name = le.franchise_name
                    AND (d.rsc_id = le.rsc_id
                         OR ((d.rsc_id IS NULL OR le.rsc_id IS NULL) AND lower(d.player_name) = lower(trim(le.player_name)))))
ORDER BY le.entry_id;

INSERT OR IGNORE INTO server_dnd (franchise_name, player_key, rsc_id, player_name, reason, added_from, from_detail,
                                  created_by, created_at)
SELECT ts.franchise_name,
       COALESCE(NULLIF(trim(tp.rsc_id), ''), 'name:' || lower(trim(tp.player_name))),
       NULLIF(trim(tp.rsc_id), ''), trim(tp.player_name),
       'Marked DND at a tryout before the list kept reasons.', 'tryout', ts.name,
       '', ts.created_at
FROM tryout_participants tp
JOIN tryout_sessions ts ON ts.session_id = tp.session_id
WHERE tp.verdict = 'dnd'
  AND NOT EXISTS (SELECT 1 FROM server_dnd d
                  WHERE d.franchise_name = ts.franchise_name
                    AND (d.rsc_id = tp.rsc_id
                         OR ((d.rsc_id IS NULL OR tp.rsc_id IS NULL) AND lower(d.player_name) = lower(trim(tp.player_name)))))
ORDER BY ts.session_id, tp.seat;
