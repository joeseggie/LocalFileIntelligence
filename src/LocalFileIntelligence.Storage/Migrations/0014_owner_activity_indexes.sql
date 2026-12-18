CREATE INDEX scan_runs_activity_candidates ON scan_runs(id) WHERE status IN ('incomplete', 'failed');
CREATE INDEX jobs_activity_candidates ON index_jobs(id) WHERE status = 'failed';
