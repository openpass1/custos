-- Neither existing Helper grants nor the ability to check a folder imply access to local database services.
ALTER TABLE workspace_access ADD COLUMN manage_database TINYINT(1) NOT NULL DEFAULT 0,
                           ADD COLUMN run_database TINYINT(1) NOT NULL DEFAULT 0;

-- Browser-only relationship. Never forwarded to the agent, used to reopen a rejected plan safely.
ALTER TABLE commands ADD COLUMN workspace_parent CHAR(36) CHARACTER SET ascii NULL;
