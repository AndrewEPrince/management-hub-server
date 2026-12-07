-- The franchise's logo, as the GM uploaded it in Settings.
--
-- Two pictures: the whole logo, shown beside the franchise's name at the top of the pages, and
-- a square part of it the GM chose, used as the site's icon (the browser tab, bookmarks, a
-- phone's home screen, a Discord link preview). Kept in the database rather than as files, so
-- the server's database backups hold them too. One row at most: there is one franchise.
--
-- content types are the ones the server found in the bytes themselves (PNG, JPEG or WebP),
-- never what the browser said they were.
CREATE TABLE server_branding (
    id               INTEGER PRIMARY KEY CHECK (id = 1),
    logo             BLOB    NOT NULL,
    logo_type        TEXT    NOT NULL,
    icon             BLOB    NOT NULL,
    icon_type        TEXT    NOT NULL,
    updated_at       TEXT    NOT NULL,
    updated_by       TEXT    NOT NULL,
    updated_by_name  TEXT
);
