-- Existing site administrators do not inherit the new operations. Anchor the owner once, during migration.
ALTER TABLE users ADD COLUMN workspace_owner TINYINT(1) NOT NULL DEFAULT 0,
                  ADD COLUMN auth_epoch INT UNSIGNED NOT NULL DEFAULT 0;
UPDATE users SET workspace_owner = 1 WHERE id = 1 AND disabled = 0;

ALTER TABLE agents ADD COLUMN workspace TEXT NULL,
                   ADD COLUMN workspace_managed TINYINT(1) NOT NULL DEFAULT 0,
                   ADD COLUMN workspace_revoked TINYINT(1) NOT NULL DEFAULT 0;
CREATE TABLE workspace_access (
    agent_id CHAR(36) CHARACTER SET ascii NOT NULL,
    user_id INT UNSIGNED NOT NULL,
    browse TINYINT(1) NOT NULL DEFAULT 0,
    check_store TINYINT(1) NOT NULL DEFAULT 0,
    helper TINYINT(1) NOT NULL DEFAULT 0,
    run_helper TINYINT(1) NOT NULL DEFAULT 0,
    lease CHAR(32) CHARACTER SET ascii NOT NULL,
    revision CHAR(64) CHARACTER SET ascii NOT NULL,
    PRIMARY KEY (agent_id, user_id),
    FOREIGN KEY (agent_id) REFERENCES agents(id) ON UPDATE CASCADE ON DELETE CASCADE,
    FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

ALTER TABLE commands ADD COLUMN workspace_request CHAR(64) CHARACTER SET ascii NULL UNIQUE,
                     ADD COLUMN workspace_revision CHAR(64) CHARACTER SET ascii NULL,
                     ADD COLUMN workspace_digest CHAR(64) CHARACTER SET ascii NULL;
