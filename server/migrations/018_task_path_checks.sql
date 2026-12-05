-- NULL means the agent does not report path checks. An empty list means no task has a current result.
ALTER TABLE agents ADD COLUMN task_path_checks MEDIUMTEXT NULL;
