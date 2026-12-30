-- Only the counters and timestamps needed for the current task summary survive history cleanup.
-- Keep both orders: an abort is a reported run, but cannot resolve an earlier incident.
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

UPDATE tasks t
    LEFT JOIN runs r ON r.id = t.last_run_id AND r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL
    LEFT JOIN runs s ON s.id = t.last_result_run_id AND s.agent_id = t.agent_id AND s.task_id = t.id AND s.finished_at IS NOT NULL
    SET t.last_bytes_written = r.bytes_written, t.last_run_finished_at = r.finished_at, t.last_run_received_at = r.received_at,
        t.last_result_at = COALESCE(s.started_at, CASE
            WHEN t.last_result_run_id = t.last_run_id THEN t.last_run_at
            WHEN t.last_result IN ('success', 'warning') THEN t.last_success_at END),
        t.last_result_finished_at = s.finished_at, t.last_result_received_at = s.received_at
    WHERE t.last_run_id IS NOT NULL;

-- Resolve an existing success with the same ordering as Reports::LATEST_SQL.
UPDATE tasks t SET last_success_run_id = COALESCE((
    SELECT r.id FROM runs r WHERE r.agent_id = t.agent_id AND r.task_id = t.id
        AND r.started_at = t.last_success_at AND r.finished_at IS NOT NULL AND r.status IN ('success', 'warning')
    ORDER BY r.finished_at DESC, r.received_at DESC, (r.status = 'warning') DESC, r.id DESC LIMIT 1
), CASE WHEN t.last_result IN ('success', 'warning') THEN t.last_result_run_id END)
WHERE t.last_success_at IS NOT NULL;

UPDATE tasks t
    LEFT JOIN runs r ON r.id = t.last_success_run_id AND r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL
    SET t.last_success_finished_at = r.finished_at, t.last_success_received_at = r.received_at,
        t.last_success_status = COALESCE(r.status, CASE WHEN t.last_success_run_id = t.last_result_run_id THEN t.last_result END)
    WHERE t.last_success_run_id IS NOT NULL;
