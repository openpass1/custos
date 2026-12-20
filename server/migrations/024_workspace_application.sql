-- Existing file, Helper and database grants never imply authority to inspect or accept an application plan.
ALTER TABLE workspace_access ADD COLUMN manage_application TINYINT(1) NOT NULL DEFAULT 0;
