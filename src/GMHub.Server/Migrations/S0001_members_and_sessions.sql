-- Who may use this server, and the logins they currently hold.
--
-- These are the server's own tables. They sit in the same database as the league and
-- planning tables the hub's migrations create, but are versioned separately (see ServerDb)
-- so the hub and the server can each move their own schema forward without colliding.

-- One row per person, keyed by Discord user id — the one thing about a Discord account that
-- never changes. The name is kept only to show in the Team section.
--
-- role:   gm | agm | scout. Exactly one gm: the owner, who ran the setup wizard.
-- status: pending (asked to join, sees nothing) | active.
CREATE TABLE server_members (
    discord_id    TEXT PRIMARY KEY,
    display_name  TEXT NOT NULL,
    role          TEXT NOT NULL CHECK (role IN ('gm', 'agm', 'scout')),
    status        TEXT NOT NULL CHECK (status IN ('pending', 'active')),
    created_at    TEXT NOT NULL,
    accepted_at   TEXT
);

-- A second GM can never be created, whatever code path tries. This is also what makes
-- "whoever runs the wizard first is the owner" safe against two people racing it: the
-- second insert fails.
CREATE UNIQUE INDEX idx_server_one_gm ON server_members(role) WHERE role = 'gm';

-- A login held by a browser or a desktop hub. Only a hash of the token is stored: the token
-- is as good as a password for as long as it lasts, so a copy of this table must not be
-- enough to sign in as anyone.
CREATE TABLE server_sessions (
    token_hash    TEXT PRIMARY KEY,
    discord_id    TEXT NOT NULL,
    client        TEXT NOT NULL,          -- web | hub
    created_at    TEXT NOT NULL,
    last_used_at  TEXT NOT NULL,
    expires_at    TEXT NOT NULL
);

CREATE INDEX idx_server_sessions_member ON server_sessions(discord_id);
