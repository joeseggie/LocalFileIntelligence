CREATE UNIQUE INDEX jobs_root_id ON index_jobs(root_id, id);

CREATE TABLE path_recheck_jobs (
    job_id INTEGER PRIMARY KEY,
    root_id INTEGER NOT NULL,
    path_key TEXT NOT NULL CHECK (length(path_key) BETWEEN 1 AND 32767),
    successor INTEGER NOT NULL DEFAULT 0 CHECK (successor IN (0, 1)),
    automatic INTEGER NOT NULL DEFAULT 0 CHECK (automatic IN (0, 1)),
    pacing_only INTEGER NOT NULL DEFAULT 0 CHECK (pacing_only IN (0, 1)),
    cooldown_seconds INTEGER NOT NULL DEFAULT 0 CHECK (cooldown_seconds BETWEEN 0 AND 300),
    UNIQUE (root_id, path_key),
    FOREIGN KEY (root_id, job_id) REFERENCES index_jobs(root_id, id) ON DELETE CASCADE,
    CHECK (pacing_only = 0 OR (cooldown_seconds > 0 AND successor = 0))
) STRICT;

CREATE TRIGGER path_recheck_requires_queued_job
BEFORE INSERT ON path_recheck_jobs
WHEN NOT EXISTS (
    SELECT 1 FROM index_jobs
    WHERE id = NEW.job_id AND root_id = NEW.root_id AND status = 'queued'
      AND job_type = 'reconcile' AND file_id IS NULL AND expected_file_revision IS NULL
)
BEGIN
    SELECT RAISE(ABORT, 'Invalid path recheck job');
END;

CREATE TRIGGER path_recheck_retire_payload
AFTER UPDATE OF status ON index_jobs
WHEN NEW.status IN ('completed', 'failed', 'cancelled')
BEGIN
    DELETE FROM path_recheck_jobs WHERE job_id = NEW.id;
END;
