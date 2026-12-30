-- Unlike agent_id the namespace must NOT follow an ON UPDATE CASCADE during re-registration.
-- An older link may already have moved. Templates verifies task_id before trusting the backfill.
-- Keep the submitted base and the outcome after command retention. NULL means unconfirmed.
ALTER TABLE template_links
    ADD COLUMN id_namespace CHAR(36) CHARACTER SET ascii NULL,
    ADD COLUMN base_revision INT UNSIGNED NULL,
    ADD COLUMN command_done TINYINT(1) NULL;

UPDATE template_links SET id_namespace = agent_id;
