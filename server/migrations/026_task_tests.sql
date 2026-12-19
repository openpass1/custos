-- NULL is an older or restricted executor. [] is an explicit offer to check saved tasks.
ALTER TABLE agents ADD COLUMN task_tests MEDIUMTEXT NULL;
