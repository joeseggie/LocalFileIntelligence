CREATE INDEX scan_runs_running ON scan_runs(root_id) WHERE status = 'running';
