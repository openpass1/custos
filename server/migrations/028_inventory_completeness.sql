-- A.8 manifest evidence is independent of the byte check. Older inventories have no completeness claim.
ALTER TABLE storage_sets
    ADD COLUMN incomplete TINYINT(1) NULL,
    ADD KEY ix_storage_sets_incomplete (incomplete, agent_id, task_id, destination_id, set_time);
