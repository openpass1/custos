CREATE TABLE problem_views (
    user_id INT UNSIGNED NOT NULL,
    problem_id BIGINT UNSIGNED NOT NULL,
    occurrences INT UNSIGNED NOT NULL,
    PRIMARY KEY (user_id, problem_id),
    FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE,
    FOREIGN KEY (problem_id) REFERENCES problems (id) ON DELETE CASCADE
) ENGINE=InnoDB;
