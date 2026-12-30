-- Retain the ordering fields for three current facts: last report, last non-abort, last success.
-- An abort is a reported run, but cannot resolve an earlier incident.
ALTER TABLE tasks
    ADD COLUMN last_bytes_written BIGINT UNSIGNED NULL,
    ADD COLUMN last_run_finished_at DATETIME NULL,
    ADD COLUMN last_run_received_at DATETIME NULL,
    ADD COLUMN last_result_at DATETIME NULL,
    ADD COLUMN last_result_finished_at DATETIME NULL,
    ADD COLUMN last_result_received_at DATETIME NULL,
    ADD COLUMN last_success_run_id CHAR(36) CHARACTER SET ascii NULL,
    ADD COLUMN last_success_status VARCHAR(16) NULL,
    ADD COLUMN last_success_finished_at DATETIME NULL,
    ADD COLUMN last_success_received_at DATETIME NULL;

-- Read runs by primary key. A multi-table UPDATE would force the updater to back up all run logs.
UPDATE tasks t SET
    last_bytes_written = (SELECT bytes_written FROM runs r WHERE r.id = t.last_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL),
    last_run_finished_at = (SELECT finished_at FROM runs r WHERE r.id = t.last_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id),
    last_run_received_at = (SELECT received_at FROM runs r WHERE r.id = t.last_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL),
    last_result_at = COALESCE((SELECT started_at FROM runs r WHERE r.id = t.last_result_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL), CASE
        WHEN t.last_result_run_id = t.last_run_id THEN t.last_run_at
        WHEN t.last_result IN ('success', 'warning') THEN t.last_success_at END),
    last_result_finished_at = (SELECT finished_at FROM runs r WHERE r.id = t.last_result_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id),
    last_result_received_at = (SELECT received_at FROM runs r WHERE r.id = t.last_result_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL)
WHERE t.last_run_id IS NOT NULL;

-- Resolve an existing success with the same ordering as Reports::LATEST_SQL.
UPDATE tasks t SET last_success_run_id = COALESCE((
    SELECT r.id FROM runs r WHERE r.agent_id = t.agent_id AND r.task_id = t.id
        AND r.started_at = t.last_success_at AND r.finished_at IS NOT NULL AND r.status IN ('success', 'warning')
    ORDER BY r.finished_at DESC, r.received_at DESC, (r.status = 'warning') DESC, r.id DESC LIMIT 1
), CASE WHEN t.last_result IN ('success', 'warning') THEN t.last_result_run_id END)
WHERE t.last_success_at IS NOT NULL;

UPDATE tasks t SET
    last_success_finished_at = (SELECT finished_at FROM runs r WHERE r.id = t.last_success_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id),
    last_success_received_at = (SELECT received_at FROM runs r WHERE r.id = t.last_success_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL),
    last_success_status = COALESCE((SELECT status FROM runs r WHERE r.id = t.last_success_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL),
        CASE WHEN t.last_success_run_id = t.last_result_run_id THEN t.last_result END)
WHERE t.last_success_run_id IS NOT NULL;
