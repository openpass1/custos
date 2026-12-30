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

-- A rollback restores the tasks snapshot, but runs can contain reports received since that snapshot.
-- Only update tasks. A multi-table UPDATE would also make the old updater back up the run history.
-- Keep the old boundaries before changing any IDs. For a pruned error followed by an abort, only
-- the upper bound (the old abort's start) is known, just as in Tasks::latestRun.
UPDATE tasks t SET
    last_run_finished_at = (SELECT finished_at FROM runs r WHERE r.id = t.last_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id),
    last_result_finished_at = (SELECT finished_at FROM runs r WHERE r.id = t.last_result_run_id
        AND r.agent_id = t.agent_id AND r.task_id = t.id),
    last_result_at = CASE
        WHEN t.last_result_run_id IS NULL THEN NULL
        WHEN t.last_result IN ('success', 'warning') THEN COALESCE(t.last_success_at, t.last_run_at)
        ELSE t.last_run_at END,
    last_success_run_id = CASE WHEN t.last_result IN ('success', 'warning') THEN t.last_result_run_id END,
    last_success_status = CASE WHEN t.last_result IN ('success', 'warning') THEN t.last_result END;

-- Match Reports::LATEST_SQL. If the old row is gone, an equal start alone cannot replace it.
-- Older schemas stored only the time of a success preceding a failure. Resolve that time as well.
-- After a restore the optimizer may still lack current statistics. Use the task index from 001
-- so each lookup sorts this task's reports instead of scanning the fleet for every task.
UPDATE tasks t SET
    last_run_id = COALESCE((
        SELECT r.id FROM runs r FORCE INDEX (ix_runs_task)
        WHERE r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL
            AND (t.last_run_id IS NULL OR t.last_run_finished_at IS NOT NULL OR r.started_at > t.last_run_at)
        ORDER BY r.started_at DESC, r.finished_at DESC, r.received_at DESC,
            CASE r.status WHEN 'error' THEN 3 WHEN 'warning' THEN 2 WHEN 'aborted' THEN 1 ELSE 0 END DESC, r.id DESC LIMIT 1
    ), t.last_run_id),
    last_result_run_id = COALESCE((
        SELECT r.id FROM runs r FORCE INDEX (ix_runs_task)
        WHERE r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL
            AND r.status <> 'aborted'
            AND (t.last_result_run_id IS NULL OR t.last_result_finished_at IS NOT NULL OR r.started_at > t.last_result_at)
        ORDER BY r.started_at DESC, r.finished_at DESC, r.received_at DESC,
            CASE r.status WHEN 'error' THEN 3 WHEN 'warning' THEN 2 ELSE 0 END DESC, r.id DESC LIMIT 1
    ), t.last_result_run_id),
    last_success_run_id = COALESCE((
        -- Without an ID, preserve an old anomaly at the same start unless the history
        -- still contains the anomalous copy and lets us compare finish times.
        SELECT CASE WHEN t.last_success_run_id IS NULL AND r.started_at = t.last_success_at
            AND t.anomaly = 1 AND r.anomaly IS NULL AND NOT EXISTS (
                SELECT 1 FROM runs h FORCE INDEX (ix_runs_task)
                WHERE h.agent_id = r.agent_id AND h.task_id = r.task_id
                    AND h.started_at = r.started_at AND h.finished_at IS NOT NULL
                    AND h.status IN ('success', 'warning') AND h.anomaly IS NOT NULL
            ) THEN NULL ELSE r.id END
        FROM runs r FORCE INDEX (ix_runs_task)
        WHERE r.agent_id = t.agent_id AND r.task_id = t.id AND r.finished_at IS NOT NULL
            AND r.status IN ('success', 'warning')
            AND (t.last_success_at IS NULL OR r.started_at > t.last_success_at
                OR (r.started_at = t.last_success_at AND (t.last_success_run_id IS NULL OR t.last_result_finished_at IS NOT NULL)))
        ORDER BY r.started_at DESC, r.finished_at DESC, r.received_at DESC, (r.status = 'warning') DESC, r.id DESC LIMIT 1
    ), t.last_success_run_id);

-- Each run ID is a primary key. Require a finished row belonging to this task before using its
-- values, including nullable sizes. Leave pruned summaries and their anomaly flags intact.
UPDATE tasks t SET
    last_run_at = (SELECT started_at FROM runs r WHERE r.id = t.last_run_id),
    last_run_status = (SELECT status FROM runs r WHERE r.id = t.last_run_id),
    last_run_finished_at = (SELECT finished_at FROM runs r WHERE r.id = t.last_run_id),
    last_run_received_at = (SELECT received_at FROM runs r WHERE r.id = t.last_run_id),
    last_bytes_written = (SELECT bytes_written FROM runs r WHERE r.id = t.last_run_id)
WHERE EXISTS (SELECT 1 FROM runs r WHERE r.id = t.last_run_id AND r.agent_id = t.agent_id
    AND r.task_id = t.id AND r.finished_at IS NOT NULL);

-- If the last attempt superseded a retained abort, its known finish also settles the result
-- even when an older, pruned error had only the abort's start as an upper bound.
UPDATE tasks SET last_result_run_id = last_run_id
WHERE last_run_finished_at IS NOT NULL AND last_run_status <> 'aborted';

UPDATE tasks t SET
    last_result = (SELECT status FROM runs r WHERE r.id = t.last_result_run_id),
    last_result_at = (SELECT started_at FROM runs r WHERE r.id = t.last_result_run_id),
    last_result_finished_at = (SELECT finished_at FROM runs r WHERE r.id = t.last_result_run_id),
    last_result_received_at = (SELECT received_at FROM runs r WHERE r.id = t.last_result_run_id)
WHERE EXISTS (SELECT 1 FROM runs r WHERE r.id = t.last_result_run_id AND r.agent_id = t.agent_id
    AND r.task_id = t.id AND r.finished_at IS NOT NULL);

UPDATE tasks t SET
    last_success_status = (SELECT status FROM runs r WHERE r.id = t.last_success_run_id),
    last_success_at = (SELECT started_at FROM runs r WHERE r.id = t.last_success_run_id),
    last_success_finished_at = (SELECT finished_at FROM runs r WHERE r.id = t.last_success_run_id),
    last_success_received_at = (SELECT received_at FROM runs r WHERE r.id = t.last_success_run_id),
    anomaly = (SELECT r.anomaly IS NOT NULL FROM runs r WHERE r.id = t.last_success_run_id)
WHERE EXISTS (SELECT 1 FROM runs r WHERE r.id = t.last_success_run_id AND r.agent_id = t.agent_id
    AND r.task_id = t.id AND r.finished_at IS NOT NULL);
