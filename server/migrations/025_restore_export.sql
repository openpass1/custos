-- Optional local pickup directory. An omitted or withdrawn grant fails closed on every heartbeat.
ALTER TABLE agents ADD COLUMN restore_export CHAR(64) CHARACTER SET ascii NULL;
ALTER TABLE commands ADD COLUMN restore_export_epoch INT UNSIGNED NULL,
                     ADD COLUMN restore_export_permitted_at DATETIME NULL;
