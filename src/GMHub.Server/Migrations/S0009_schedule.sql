-- The Scheduler: the franchise's scrims, tryouts, combines and anything else the GM and AGMs
-- put on the calendar. Match days are not kept here; they come from the season's schedule.
--
-- Times are Eastern wall-clock times ("HH:mm"), the same for everyone, and days are Eastern
-- calendar days ("YYYY-MM-DD"). A start with no end is a scrim; no start is all day.
--
-- An entry may run over several days (first_day to last_day), on every day or only on the
-- weekdays listed ("1234" is Monday to Thursday). A tryout made in Tryouts is linked to its
-- session by tryout_session_id; its name is read from the session, so a rename shows here.
-- Deleting marks the entry, so the page's Undo can bring it back.
CREATE TABLE server_schedule_events (
    event_id          INTEGER PRIMARY KEY AUTOINCREMENT,
    franchise_name    TEXT    NOT NULL COLLATE NOCASE,
    kind              TEXT    NOT NULL,
    title             TEXT,
    team              TEXT,
    opponent          TEXT,
    audience          TEXT    NOT NULL DEFAULT 'all',
    tiers             TEXT,
    first_day         TEXT    NOT NULL,
    last_day          TEXT    NOT NULL,
    weekdays          TEXT,
    start_time        TEXT,
    end_time          TEXT,
    notes             TEXT,
    tryout_session_id INTEGER,
    created_by        TEXT    NOT NULL,
    created_by_name   TEXT,
    created_at        TEXT    NOT NULL,
    updated_by        TEXT,
    updated_by_name   TEXT,
    updated_at        TEXT,
    deleted_at        TEXT
);
CREATE INDEX ix_server_schedule_days ON server_schedule_events (franchise_name, first_day, last_day);
CREATE UNIQUE INDEX ix_server_schedule_tryout ON server_schedule_events (tryout_session_id)
    WHERE tryout_session_id IS NOT NULL;
