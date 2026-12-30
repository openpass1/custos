-- Keep a negative A.5 result only while the same set remains in inventory.
-- A.8 verification and manifest completeness are independent observations.
ALTER TABLE storage_sets
    ADD COLUMN report_failed TINYINT(1) NULL,
    ADD KEY ix_storage_sets_report_failed (report_failed, agent_id, task_id, destination_id, set_time);
