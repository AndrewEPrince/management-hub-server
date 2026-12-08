-- The picture behind every page, when the GM has uploaded one (Settings > Appearance).
--
-- Which kind of backdrop the franchise uses (the default glow, a colour, a preset, this
-- picture, the logo as a watermark, or a pattern) and how it is dimmed are kept in app_settings
-- under "backdrop", as JSON. Only the picture is here: like the logo, it is kept in the
-- database rather than as a file, so the server's database backups hold it too. One row at
-- most: there is one franchise.
--
-- image_type is the kind the server found in the bytes themselves (PNG, JPEG or WebP), never
-- what the browser said it was.
CREATE TABLE server_backdrop (
    id               INTEGER PRIMARY KEY CHECK (id = 1),
    image            BLOB    NOT NULL,
    image_type       TEXT    NOT NULL,
    updated_at       TEXT    NOT NULL,
    updated_by       TEXT    NOT NULL,
    updated_by_name  TEXT
);
