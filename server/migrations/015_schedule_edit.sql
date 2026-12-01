ALTER TABLE agents ADD COLUMN schedule_edit TINYINT(1) NOT NULL DEFAULT 0;

ALTER TABLE commands ADD COLUMN schedule_after CHAR(36) NULL, ADD INDEX commands_schedule_after (schedule_after);
