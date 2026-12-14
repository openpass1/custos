-- A missing capability or heartbeat report must not keep an earlier remote permission alive.
ALTER TABLE agents
    ADD COLUMN application_version TINYINT UNSIGNED NOT NULL DEFAULT 0,
    ADD COLUMN application_checks MEDIUMTEXT NULL;
