-- Each machine and the shared bulk scope have their own bounded, transactionally updated list.
CREATE TABLE schedule_change_history (
    scope_id VARCHAR(36) CHARACTER SET ascii PRIMARY KEY,
    batches MEDIUMTEXT NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
