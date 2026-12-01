-- An alias belongs to a destination location, so moving a task does not relabel old runs.
CREATE TABLE storage_aliases (
    location_key CHAR(64) CHARACTER SET ascii PRIMARY KEY,
    group_name VARCHAR(120) NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE INDEX ix_runs_finish ON runs (finished_at);
