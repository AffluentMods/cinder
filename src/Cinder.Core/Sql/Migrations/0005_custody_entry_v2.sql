-- Which formula an entry's hash was made with. Entries written before this migration used
-- version 1, which leaves the case id out; version 2 includes it, so a log cannot be moved to
-- another case unnoticed. Old entries are never rehashed: that would be rewriting the log.
ALTER TABLE custody_entries ADD COLUMN hash_version INTEGER NOT NULL DEFAULT 1;

-- The log entry that records this signature. NULL for signatures made before signing was logged.
ALTER TABLE custody_attestations ADD COLUMN log_sequence INTEGER;
