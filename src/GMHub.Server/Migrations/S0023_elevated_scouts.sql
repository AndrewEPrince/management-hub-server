-- The elevated scout: a scout the GM lets into the hub itself, for the tiers they are given.
--
-- Kept as a mark on a scout rather than as a role of its own. The role column's CHECK cannot
-- be changed without rebuilding the table (and the index and trigger that hang off it), and a
-- mark has a better failure: any code that reads the role column and knows nothing of this
-- one sees a plain scout, who is let into nothing. The mark counts only while the GM has the
-- role switched on in Settings (see Elevated); switched off, every one of them is a scout
-- again, and switched back on they are as they were.
ALTER TABLE server_members ADD COLUMN elevated INTEGER NOT NULL DEFAULT 0;
